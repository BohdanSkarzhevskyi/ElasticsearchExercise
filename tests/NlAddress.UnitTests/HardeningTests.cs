using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elastic.Clients.Elasticsearch;
using Elastic.Transport.Extensions;
using Microsoft.AspNetCore.Http;
using NlAddress.Core.Search;
using NlAddress.DbMigrator;
using NlAddress.Functions;
using NlAddress.Infrastructure.Elasticsearch;
using NlAddress.Infrastructure.Sql;
using NlAddress.Infrastructure.Storage;

namespace NlAddress.UnitTests;

public class HardeningTests
{
    [Fact]
    public void Offset_is_computed_without_int_overflow()
    {
        var query = new AddressSearchQuery { Page = int.MaxValue, PageSize = 100 };
        Assert.True(query.From > AddressSearchQuery.MaxResultWindow);
    }

    [Fact]
    public void Long_text_is_capped_to_a_bounded_number_of_tokens()
    {
        var text = string.Join(' ', Enumerable.Range(0, 50).Select(i => $"t{i}"));
        Assert.Equal(ElasticAddressSearchService.MaxTokens, ElasticAddressSearchService.LimitTokens(text).Split(' ').Length);
    }

    [Fact]
    public void Search_request_carries_a_server_side_timeout()
    {
        var client = new ElasticsearchClient(new ElasticsearchClientSettings(new Uri("http://localhost:9200")));
        var request = ElasticAddressSearchService.BuildSearchRequest("addresses", new AddressSearchQuery { Text = "x" }, TimeSpan.FromSeconds(2));

        var dsl = JsonNode.Parse(client.RequestResponseSerializer.SerializeToString(request))!;

        Assert.Equal("2000ms", dsl["timeout"]!.GetValue<string>());
    }

    [Fact]
    public void Grouping_sets_rows_become_total_and_top_n_facets()
    {
        SqlAddressSearchService.FacetRow Row(int id, long count, string? p = null, string? m = null, string? c = null) =>
            new() { GroupingId = id, Count = count, Province = p, Municipality = m, City = c };

        var (total, facets) = SqlAddressSearchService.ToFacets(
        [
            Row(7, 10),
            Row(3, 6, p: "Utrecht"), Row(3, 4, p: "Noord-Holland"),
            Row(5, 6, m: "Utrecht"), Row(5, 4, m: "Amsterdam"),
            .. Enumerable.Range(0, 25).Select(i => Row(6, i + 1, c: $"City{i:00}")),
        ]);

        Assert.Equal(10, total);
        Assert.Equal(["Utrecht", "Noord-Holland"], facets["province"].Select(b => b.Value));
        Assert.Equal(new FacetBucket("Amsterdam", 4), facets["municipality"][1]);
        Assert.Equal(20, facets["city"].Count);
        Assert.Equal("City24", facets["city"][0].Value);
    }

    [Theory]
    [InlineData("id-nladdr-dev", true)]
    [InlineData("id-nladdr-dev-func", true)]
    [InlineData("x]; DROP USER [y", false)]
    [InlineData("", false)]
    public void Identity_names_substituted_into_sql_are_restricted(string name, bool expected) =>
        Assert.Equal(expected, DatabaseMigrator.IsSafeIdentityName(name));

    [Fact]
    public void Queue_messages_without_trace_context_still_deserialize()
    {
        // Messages enqueued by the previous version have no traceParent.
        var message = JsonSerializer.Deserialize<ImportRequestMessage>("""{"postcodeArea":"3511"}""", JsonSerializerOptions.Web)!;
        Assert.Equal("3511", message.PostcodeArea);
        Assert.Null(message.TraceParent);

        var roundTrip = JsonSerializer.Deserialize<ImportRequestMessage>(
            JsonSerializer.Serialize(new ImportRequestMessage("1012", "00-abc-def-01"), JsonSerializerOptions.Web), JsonSerializerOptions.Web)!;
        Assert.Equal("00-abc-def-01", roundTrip.TraceParent);
    }

    [Theory]
    [InlineData("", null, null)]
    [InlineData("   ", null, null)]
    [InlineData("""{"postcodeAreas":["3511","1012"]}""", "3511,1012", null)]
    [InlineData("not json", null, "Body must be JSON")]
    public async Task TriggerImport_body_parsing(string body, string? expectedAreas, string? expectedError)
    {
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));

        var (areas, error) = await ImportFunctions.ReadRequestAsync(context.Request, CancellationToken.None);

        Assert.Equal(expectedAreas, areas is null ? null : string.Join(',', areas));
        if (expectedError is null) Assert.Null(error);
        else Assert.Contains(expectedError, error);
    }

    [Fact]
    public void Timeouts_are_transient_sql_failures_but_other_errors_are_not()
    {
        Assert.True(SqlConnectionFactory.IsTransient(new TimeoutException()));
        Assert.False(SqlConnectionFactory.IsTransient(new InvalidOperationException()));
        Assert.Contains(40613, SqlConnectionFactory.TransientErrors); // database unavailable (failover)
        Assert.Contains(1205, SqlConnectionFactory.TransientErrors);  // deadlock victim
    }
}
