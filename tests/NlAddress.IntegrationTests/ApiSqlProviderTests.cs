using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using NlAddress.Core.Storage;
using NlAddress.Tests;

namespace NlAddress.IntegrationTests;

/// <summary>The API as it runs in Azure: no Elasticsearch, search served by Azure SQL.</summary>
[Collection(InfrastructureCollection.Name)]
public sealed class ApiSqlProviderTests(InfrastructureFixture fixture) : IAsyncLifetime
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseEnvironment("Testing")
            .UseSetting("ConnectionStrings:Sql", fixture.SqlConnectionString)
            .UseSetting("Search:Provider", "Sql")
            .UseSetting("Admin:ApiKey", "test-admin-key"));
        _http = _factory.CreateClient();

        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IAddressRepository>().UpsertAsync(TestData.Sample);
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Info_reports_the_sql_provider()
    {
        var info = await _http.GetFromJsonAsync<JsonElement>("/api/info");
        Assert.Equal("AzureSql", info.GetProperty("searchProvider").GetString());
        Assert.False(info.GetProperty("elasticsearchEnabled").GetBoolean());
    }

    [Fact]
    public async Task Search_and_nearby_work_on_sql()
    {
        var search = await _http.GetFromJsonAsync<JsonElement>("/api/addresses/search?q=oudegracht");
        Assert.True(search.GetProperty("total").GetInt64() >= 1);
        Assert.Equal("AzureSql", search.GetProperty("provider").GetString());
        Assert.True(search.GetProperty("facets").GetProperty("province").GetArrayLength() > 0);

        var nearby = await _http.GetFromJsonAsync<JsonElement>("/api/addresses/nearby?lat=52.0907&lon=5.1214&radius=300");
        Assert.True(nearby.GetProperty("hits").GetArrayLength() > 0);
    }

    [Fact]
    public async Task Readiness_only_checks_sql()
    {
        var health = await _http.GetFromJsonAsync<JsonElement>("/health/ready");
        Assert.Equal("Healthy", health.GetProperty("status").GetString());
        Assert.False(health.GetProperty("checks").TryGetProperty("elasticsearch", out _));
    }

    [Fact]
    public async Task Readiness_fails_fast_when_sql_is_unreachable()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseEnvironment("Testing")
            .UseSetting("ConnectionStrings:Sql", "Server=10.255.255.1,1433;Database=x;User Id=a;Password=b;TrustServerCertificate=True;Connect Timeout=60"));
        var http = factory.CreateClient();

        var sw = Stopwatch.StartNew();
        var response = await http.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), $"Readiness took {sw.Elapsed}");
    }
}
