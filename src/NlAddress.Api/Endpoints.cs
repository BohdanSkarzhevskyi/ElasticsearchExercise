using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.FeatureManagement;
using NlAddress.Core.Addresses;
using NlAddress.Core.Import;
using NlAddress.Core.Search;
using NlAddress.Core.Storage;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("NlAddress.UnitTests")]

namespace NlAddress.Api;

public sealed class AppInfoOptions
{
    public string Environment { get; set; } = "local";
    public string? Branch { get; set; }
    public string? ConfigLabel { get; set; }
    public string? Version { get; set; }
    public string? Banner { get; set; }
}

public static class FeatureFlags
{
    public const string NearbySearch = "NearbySearch";
    public const string ShowRelevanceScore = "ShowRelevanceScore";
    public static readonly string[] All = [NearbySearch, ShowRelevanceScore];
}

public static class RateLimits
{
    public const string Search = "search";
    public const string Expensive = "expensive";
}

public static class CachePolicies
{
    public const string Stats = "stats";
    public const string Info = "info";
}

public static class AddressEndpoints
{
    public static void MapAddressEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api").WithTags("Addresses");

        api.MapGet("/info", async (IOptionsSnapshot<AppInfoOptions> info, IAddressSearchService search, IAddressIndexer indexer, IFeatureManager features) =>
        {
            var flags = new Dictionary<string, bool>();
            foreach (var f in FeatureFlags.All) flags[f] = await features.IsEnabledAsync(f);
            var o = info.Value;
            return Results.Ok(new
            {
                o.Environment, o.Branch, o.ConfigLabel, o.Version, o.Banner,
                SearchProvider = search.Provider,
                ElasticsearchEnabled = indexer.IsEnabled,
                Features = flags,
            });
        }).CacheOutput(CachePolicies.Info);

        api.MapGet("/addresses/search", async Task<Results<Ok<AddressSearchResult>, ValidationProblem>> (
            string? q, string? province, string? municipality, string? city, string? postalCode,
            int? page, int? pageSize, IAddressSearchService search, CancellationToken ct) =>
        {
            var errors = new Dictionary<string, string[]>();
            if (q?.Length > AddressSearchQuery.MaxTextLength) errors["q"] = [$"Maximum length is {AddressSearchQuery.MaxTextLength} characters."];
            foreach (var (name, value) in new[] { ("province", province), ("municipality", municipality), ("city", city), ("postalCode", postalCode) })
                if (value?.Length > AddressSearchQuery.MaxFilterLength) errors[name] = [$"Maximum length is {AddressSearchQuery.MaxFilterLength} characters."];
            if (pageSize is < 1 or > AddressSearchQuery.MaxPageSize) errors["pageSize"] = [$"Must be between 1 and {AddressSearchQuery.MaxPageSize}."];
            if (page is < 1) errors["page"] = ["Must be 1 or greater."];
            var query = new AddressSearchQuery
            {
                Text = q, Province = province, Municipality = municipality, City = city, PostalCode = postalCode,
                Page = page ?? 1, PageSize = pageSize ?? 20,
            };
            if (query.From + query.PageSize > AddressSearchQuery.MaxResultWindow) errors["page"] = ["Page is beyond the result window; refine the query."];
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            return TypedResults.Ok(await search.SearchAsync(query, ct));
        }).RequireRateLimiting(RateLimits.Search);

        api.MapGet("/addresses/suggest", async (string q, int? size, IAddressSearchService search, CancellationToken ct) =>
            q.Length > AddressSearchQuery.MaxTextLength
                ? Results.ValidationProblem(new Dictionary<string, string[]> { ["q"] = [$"Maximum length is {AddressSearchQuery.MaxTextLength} characters."] })
                : Results.Ok(await search.SuggestAsync(q, size ?? 8, ct)))
            .RequireRateLimiting(RateLimits.Search);

        api.MapGet("/addresses/nearby", async (double lat, double lon, int? radius, int? size,
            IAddressSearchService search, IFeatureManager features, CancellationToken ct) =>
        {
            if (!await features.IsEnabledAsync(FeatureFlags.NearbySearch)) return Results.NotFound();
            // NaN/Infinity compare false against every bound, so they must be rejected explicitly.
            if (!double.IsFinite(lat) || !double.IsFinite(lon) || lat is < 50.5 or > 53.8 || lon is < 3.2 or > 7.3)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["lat/lon"] = ["Coordinates must be within the Netherlands."] });
            return Results.Ok(await search.NearbyAsync(new NearbyQuery(lat, lon, radius ?? 500, size ?? 20), ct));
        }).RequireRateLimiting(RateLimits.Search);

        // Single address always comes from the system of record (SQL), not the search index.
        api.MapGet("/addresses/{id}", async (string id, IAddressRepository repository, CancellationToken ct) =>
            id.Length is > 0 and <= 16 && await repository.GetByIdAsync(id, ct) is { } address
                ? Results.Ok(address)
                : Results.NotFound())
            .RequireRateLimiting(RateLimits.Search);

        // Aggregates over the whole table: cached and tightly rate limited. Error text and blob paths are not public.
        api.MapGet("/stats", async (IAddressRepository repository, CancellationToken ct) =>
        {
            var total = await repository.CountAsync(ct);
            var areas = await repository.GetStatisticsAsync(ct);
            var runs = await repository.GetRecentImportRunsAsync(10, ct);
            return Results.Ok(new { TotalAddresses = total, Areas = areas, RecentImports = runs.Select(PublicImportRun.From) });
        }).CacheOutput(CachePolicies.Stats).RequireRateLimiting(RateLimits.Expensive);
    }
}

public static class AdminEndpoints
{
    public sealed record ImportRequest(string[] PostcodeAreas);

    public static void MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        // Feature environments run with Admin:Enabled=false: their identity cannot write data anyway.
        if (!app.ServiceProvider.GetRequiredService<IConfiguration>().GetValue("Admin:Enabled", true)) return;

        var admin = app.MapGroup("/api/admin").WithTags("Admin")
            .AddEndpointFilter<AdminKeyFilter>()
            .RequireRateLimiting(RateLimits.Expensive);

        // In Azure this enqueues work for the Function App; locally (no storage) it imports inline.
        admin.MapPost("/import", async (ImportRequest request, IServiceProvider sp, CancellationToken ct) =>
        {
            var areas = request.PostcodeAreas?.Where(PostalCode.IsArea).Distinct().ToArray() ?? [];
            if (areas.Length is 0 or > ImportOptions.MaxAreasPerRequest)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["postcodeAreas"] = [$"Provide 1-{ImportOptions.MaxAreasPerRequest} four-digit postcode areas."] });

            if (sp.GetService<IImportQueue>() is { } queue)
            {
                await queue.EnqueueAsync(areas, ct);
                return Results.Accepted(value: new { Queued = areas });
            }

            var importer = sp.GetRequiredService<AddressImportService>();
            var outcomes = new List<ImportOutcome>();
            foreach (var area in areas) outcomes.Add(await importer.ImportPostcodeAreaAsync(area, ct));
            return Results.Ok(outcomes);
        });

        // Full import-run details, including error text, for operators only.
        admin.MapGet("/import-runs", async (int? count, IAddressRepository repository, CancellationToken ct) =>
            Results.Ok(await repository.GetRecentImportRunsAsync(count ?? 50, ct)));

        // Rebuilds run in the background: they outlive the HTTP request (App Service cuts requests at ~230 s)
        // and are single-flight per process here and across processes via the indexer's lock index.
        admin.MapPost("/reindex", (IAddressIndexer indexer, ReindexJob job) =>
        {
            if (!indexer.IsEnabled)
                return Results.Problem("Elasticsearch is not configured in this environment.", statusCode: StatusCodes.Status409Conflict);
            return job.TryStart()
                ? Results.Accepted("/api/admin/reindex", job.Status)
                : Results.Conflict(job.Status);
        });
        admin.MapGet("/reindex", (ReindexJob job) => Results.Ok(job.Status));
    }

    /// <summary>Constant-time comparison of the X-Admin-Key header with Admin:ApiKey (a Key Vault reference in Azure).</summary>
    private sealed class AdminKeyFilter(IConfiguration configuration) : IEndpointFilter
    {
        public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
        {
            var expected = configuration["Admin:ApiKey"];
            var provided = context.HttpContext.Request.Headers["X-Admin-Key"].ToString();
            if (string.IsNullOrEmpty(expected) ||
                !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(provided)))
            {
                return Results.Unauthorized();
            }
            return await next(context);
        }
    }
}

/// <summary>Public readiness output: overall and per-check status only (no exception text, alias names or cluster data).</summary>
internal static class HealthResponseWriter
{
    public static Task WriteAsync(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync(JsonSerializer.Serialize(new
        {
            status = report.Status.ToString(),
            checks = report.Entries.ToDictionary(e => e.Key, e => e.Value.Status.ToString()),
        }));
    }
}
