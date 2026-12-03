using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using NlAddress.Core.Search;
using NlAddress.Core.Storage;
using NlAddress.Infrastructure.Elasticsearch;
using NlAddress.Tests;

namespace NlAddress.IntegrationTests;

[Collection(InfrastructureCollection.Name)]
public sealed class ApiTests(InfrastructureFixture fixture) : IAsyncLifetime
{
    private const string AdminKey = "test-admin-key";
    private readonly ElasticsearchOptions _es = fixture.ElasticOptions();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseEnvironment("Testing")
            .UseSetting("ConnectionStrings:Sql", fixture.SqlConnectionString)
            .UseSetting("Elasticsearch:Uri", _es.Uri)
            .UseSetting("Elasticsearch:Username", _es.Username)
            .UseSetting("Elasticsearch:Password", _es.Password)
            .UseSetting("Elasticsearch:DisableCertificateValidation", "true")
            .UseSetting("Elasticsearch:IndexAlias", _es.IndexAlias)
            .UseSetting("Admin:ApiKey", AdminKey)
            .UseSetting("App:Environment", "test"));
        _http = _factory.CreateClient();

        using var scope = _factory.Services.CreateScope();
        var indexer = scope.ServiceProvider.GetRequiredService<IAddressIndexer>();
        await scope.ServiceProvider.GetRequiredService<IAddressRepository>().UpsertAsync(TestData.Sample);
        await indexer.EnsureIndexAsync();
        await indexer.IndexAsync(TestData.Sample);
        await scope.ServiceProvider.GetRequiredService<Elastic.Clients.Elasticsearch.ElasticsearchClient>().Indices.RefreshAsync(_es.IndexAlias);
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Info_reports_environment_provider_and_feature_flags()
    {
        var info = await _http.GetFromJsonAsync<JsonElement>("/api/info");

        Assert.Equal("test", info.GetProperty("environment").GetString());
        Assert.Equal("Elasticsearch", info.GetProperty("searchProvider").GetString());
        Assert.True(info.GetProperty("features").GetProperty("NearbySearch").GetBoolean());
    }

    [Fact]
    public async Task Search_endpoint_returns_hits_and_facets()
    {
        var result = await _http.GetFromJsonAsync<JsonElement>("/api/addresses/search?q=oudegracht");

        Assert.Equal(1, result.GetProperty("total").GetInt64());
        Assert.Equal("Oudegracht", result.GetProperty("hits")[0].GetProperty("address").GetProperty("street").GetString());
        Assert.True(result.GetProperty("facets").GetProperty("province").GetArrayLength() > 0);
    }

    [Fact]
    public async Task Search_validates_input()
    {
        var response = await _http.GetAsync("/api/addresses/search?pageSize=1000");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Address_details_come_from_sql()
    {
        var address = await _http.GetFromJsonAsync<JsonElement>($"/api/addresses/{TestData.Sample[0].Id}");
        Assert.Equal("3e Buurkerksteeg", address.GetProperty("street").GetString());

        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/api/addresses/0000000000000000")).StatusCode);
    }

    [Fact]
    public async Task Admin_endpoints_require_the_api_key()
    {
        var anonymous = await _http.PostAsync("/api/admin/reindex", null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/admin/reindex");
        request.Headers.Add("X-Admin-Key", AdminKey);
        var authorized = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, authorized.StatusCode);

        // The rebuild runs in the background; poll its status.
        JsonElement status = default;
        for (var i = 0; i < 60; i++)
        {
            using var poll = new HttpRequestMessage(HttpMethod.Get, "/api/admin/reindex");
            poll.Headers.Add("X-Admin-Key", AdminKey);
            status = await (await _http.SendAsync(poll)).Content.ReadFromJsonAsync<JsonElement>();
            if (status.GetProperty("state").GetString() != "Running") break;
            await Task.Delay(500);
        }
        Assert.Equal("Succeeded", status.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Stats_do_not_expose_import_errors_or_storage_paths()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IAddressRepository>();
            var id = await repo.StartImportRunAsync("3511");
            await repo.CompleteImportRunAsync(id, new ImportRun { PostcodeArea = "3511", Status = "Failed", Error = "secret-host.internal refused", RawBlobPath = "raw/x" });
        }

        var body = await _http.GetStringAsync("/api/stats");

        Assert.DoesNotContain("secret-host.internal", body);
        Assert.DoesNotContain("rawBlobPath", body);
        Assert.Contains("recentImports", body);
    }

    [Fact]
    public async Task Readiness_checks_sql_and_elasticsearch()
    {
        var health = await _http.GetFromJsonAsync<JsonElement>("/health/ready");

        Assert.Equal("Healthy", health.GetProperty("status").GetString());
        Assert.Equal("Healthy", health.GetProperty("checks").GetProperty("elasticsearch").GetString());
        Assert.Equal("Healthy", health.GetProperty("checks").GetProperty("sql").GetString());
        Assert.False(health.TryGetProperty("durationMs", out _));
    }
}
