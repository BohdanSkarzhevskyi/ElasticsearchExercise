using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace NlAddress.UnitTests;

/// <summary>
/// Boots the real API in memory without SQL or Elasticsearch: every request here is answered by middleware or
/// validation before any dependency is touched (the connection string is syntactically valid but unused).
/// </summary>
public sealed class ApiHardeningTests : IDisposable
{
    private const string UnusedSql = "Server=127.0.0.1,1;Database=none;User Id=x;Password=y;TrustServerCertificate=True;Connect Timeout=1";
    private readonly List<IDisposable> _disposables = [];

    private HttpClient Client(params (string Key, string Value)[] settings)
    {
        var factory = new WebApplicationFactory<NlAddress.Api.AppInfoOptions>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.UseSetting("ConnectionStrings:Sql", UnusedSql);
            b.UseSetting("Admin:ApiKey", "unit-test-admin-key");
            foreach (var (key, value) in settings) b.UseSetting(key, value);
        });
        _disposables.Add(factory);
        return factory.CreateClient();
    }

    public void Dispose()
    {
        foreach (var d in _disposables) d.Dispose();
    }

    [Fact]
    public async Task Responses_carry_security_headers()
    {
        var response = await Client().GetAsync("/health/live");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("frame-ancestors 'none'", csp);
        Assert.Contains("https://*.tile.openstreetmap.org", csp);
    }

    [Fact]
    public async Task OpenApi_document_is_not_published_outside_development()
    {
        var response = await Client().GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/addresses/search?page=2147483647&pageSize=100")] // used to overflow into a negative offset
    [InlineData("/api/addresses/search?pageSize=0")]
    [InlineData("/api/addresses/nearby?lat=NaN&lon=5.1")]
    [InlineData("/api/addresses/nearby?lat=52.1&lon=Infinity")]
    [InlineData("/api/addresses/nearby?lat=40.0&lon=5.1")]
    public async Task Invalid_input_is_a_400_not_a_500(string url)
    {
        var response = await Client().GetAsync(url);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Filter_values_are_length_limited()
    {
        var response = await Client().GetAsync($"/api/addresses/search?city={new string('x', 101)}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Admin_endpoints_require_the_key()
    {
        var response = await Client().PostAsync("/api/admin/reindex", null);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Admin_endpoints_do_not_exist_when_disabled()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/admin/reindex");
        request.Headers.Add("X-Admin-Key", "unit-test-admin-key");

        var response = await Client(("Admin:Enabled", "false")).SendAsync(request);

        // Only the GET-only SPA fallback matches: 405, never 401/2xx.
        Assert.Contains(response.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
    }

    [Fact]
    public async Task Reindex_is_a_conflict_without_elasticsearch()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/admin/reindex");
        request.Headers.Add("X-Admin-Key", "unit-test-admin-key");

        var response = await Client().SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Import_rejects_too_many_areas()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/admin/import")
        {
            Content = JsonContent.Create(new { postcodeAreas = Enumerable.Range(1000, 51).Select(i => i.ToString()).ToArray() }),
        };
        request.Headers.Add("X-Admin-Key", "unit-test-admin-key");

        var response = await Client().SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public void Startup_fails_fast_without_a_sql_connection_string()
    {
        using var factory = new WebApplicationFactory<NlAddress.Api.AppInfoOptions>().WithWebHostBuilder(b => b
            .UseEnvironment("Testing")
            .UseSetting("ConnectionStrings:Sql", ""));

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("ConnectionStrings:Sql", ex.ToString());
    }
}
