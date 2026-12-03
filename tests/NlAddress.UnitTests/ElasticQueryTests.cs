using System.Text.Json.Nodes;
using Elastic.Clients.Elasticsearch;
using Elastic.Transport.Extensions;
using NlAddress.Core.Search;
using NlAddress.Infrastructure.Elasticsearch;

namespace NlAddress.UnitTests;

/// <summary>Asserts on the generated Query DSL without needing a cluster.</summary>
public class ElasticQueryTests
{
    private static readonly ElasticsearchClient Client = new(new ElasticsearchClientSettings(new Uri("http://localhost:9200")));

    private static JsonNode Dsl(AddressSearchQuery query)
    {
        var request = ElasticAddressSearchService.BuildSearchRequest("addresses", query);
        return JsonNode.Parse(Client.RequestResponseSerializer.SerializeToString(request))!;
    }

    /// <summary>The client serializes single-clause arrays as a bare object; both are valid DSL.</summary>
    private static IReadOnlyList<JsonNode> Clauses(JsonNode? node) => node switch
    {
        JsonArray a => a.Select(x => x!).ToList(),
        null => [],
        _ => [node],
    };

    [Fact]
    public void Free_text_uses_fuzzy_bool_prefix_multi_match()
    {
        var dsl = Dsl(new AddressSearchQuery { Text = "lange elisabeth" });

        var mm = Clauses(dsl["query"]!["bool"]!["must"])[0]["multi_match"]!;
        Assert.Equal("bool_prefix", mm["type"]!.GetValue<string>());
        Assert.Equal("and", mm["operator"]!.GetValue<string>());
        Assert.Equal("AUTO:3,6", mm["fuzziness"]!.GetValue<string>());
        Assert.Contains("displayName._2gram", mm["fields"]!.AsArray().Select(f => f!.GetValue<string>()));
    }

    [Fact]
    public void Suggest_highlight_uses_one_escaped_wildcard_per_token()
    {
        var query = ElasticAddressSearchService.BuildSuggestHighlightQuery(" keizersg, 12* ");
        var dsl = JsonNode.Parse(Client.RequestResponseSerializer.SerializeToString(query))!;

        var wildcards = Clauses(dsl["bool"]!["should"]).Select(c => c["wildcard"]!["displayName"]!).ToList();
        Assert.Equal(["keizersg*", @"12\**"], wildcards.Select(w => w["value"]!.GetValue<string>()));
        Assert.All(wildcards, w => Assert.True(w["case_insensitive"]!.GetValue<bool>()));
    }

    [Theory]
    [InlineData("3511", "3511")]
    [InlineData("3511 K", "3511k")]
    [InlineData("3511KZ", "3511kz")]
    public void Postcode_like_input_becomes_a_prefix_filter(string text, string expectedPrefix)
    {
        var dsl = Dsl(new AddressSearchQuery { Text = text });

        var prefix = Clauses(dsl["query"]!["bool"]!["filter"])[0]["prefix"]!["postalCode"]!;
        Assert.Equal(expectedPrefix, (prefix["value"] ?? prefix).GetValue<string>());
        Assert.NotNull(Clauses(dsl["query"]!["bool"]!["must"])[0]["match_all"]);
    }

    [Fact]
    public void House_number_in_text_adds_a_boosting_should_clause()
    {
        var dsl = Dsl(new AddressSearchQuery { Text = "damrak 70" });

        var term = Clauses(dsl["query"]!["bool"]!["should"])[0]["term"]!["houseNumber"]!;
        Assert.Equal(70, term["value"]!.GetValue<int>());
    }

    [Fact]
    public void Facet_filters_and_aggregations_are_applied()
    {
        var dsl = Dsl(new AddressSearchQuery { Text = "gracht", Province = "Noord-Holland", Municipality = "Amsterdam", PostalCode = "1016 gv" });

        var filters = Clauses(dsl["query"]!["bool"]!["filter"]).Select(f => f.ToJsonString()).ToList();
        Assert.Contains(filters, f => f.Contains("\"province\"") && f.Contains("Noord-Holland"));
        Assert.Contains(filters, f => f.Contains("municipality.keyword"));
        Assert.Contains(filters, f => f.Contains("1016gv"));

        var aggs = dsl["aggregations"]!.AsObject();
        Assert.Equal(["province", "municipality", "city"], aggs.Select(a => a.Key));
    }

    [Fact]
    public void Paging_is_clamped_to_the_result_window()
    {
        var dsl = Dsl(new AddressSearchQuery { Page = 10_000, PageSize = 500 });

        Assert.Equal(AddressSearchQuery.MaxPageSize, dsl["size"]!.GetValue<int>());
        Assert.Equal(AddressSearchQuery.MaxResultWindow - AddressSearchQuery.MaxPageSize, dsl["from"]!.GetValue<int>());
    }

    [Fact]
    public void Index_definition_is_strict_and_uses_custom_analysis()
    {
        var index = IndexDefinition.Load();

        Assert.Equal("strict", index["mappings"]!["dynamic"]!.GetValue<string>());
        Assert.Equal("geo_point", index["mappings"]!["properties"]!["location"]!["type"]!.GetValue<string>());
        Assert.Equal("search_as_you_type", index["mappings"]!["properties"]!["displayName"]!["type"]!.GetValue<string>());
        Assert.Equal("postcode_normalizer", index["mappings"]!["properties"]!["postalCode"]!["normalizer"]!.GetValue<string>());
        Assert.NotNull(index["settings"]!["analysis"]!["filter"]!["dutch_street_synonyms"]);
    }
}
