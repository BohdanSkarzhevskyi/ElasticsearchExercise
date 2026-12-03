using NlAddress.Core.Search;
using NlAddress.Core.Storage;

namespace NlAddress.Api;

public sealed record ReindexStatus(string State, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt, ReindexResult? Result, string? Error);

/// <summary>
/// Runs a full index rebuild in the background, at most one per process. Cancelled only by host shutdown, never by
/// the HTTP client disconnecting. Cross-instance exclusion is the indexer's lock index.
/// </summary>
public sealed partial class ReindexJob(
    IAddressIndexer indexer,
    IAddressRepository repository,
    IHostApplicationLifetime lifetime,
    TimeProvider time,
    ILogger<ReindexJob> logger)
{
    private readonly Lock _gate = new();
    private Task? _running;

    public ReindexStatus Status { get; private set; } = new("Idle", null, null, null, null);

    public bool TryStart()
    {
        lock (_gate)
        {
            if (_running is { IsCompleted: false }) return false;
            Status = new ReindexStatus("Running", time.GetUtcNow(), null, null, null);
            _running = Task.Run(RunAsync);
            return true;
        }
    }

    private async Task RunAsync()
    {
        var ct = lifetime.ApplicationStopping;
        var startedAt = Status.StartedAt;
        try
        {
            var result = await indexer.RebuildAsync(repository.StreamAllAsync(ct), since => repository.StreamChangedSinceAsync(since, ct), ct);
            Status = new ReindexStatus("Succeeded", startedAt, time.GetUtcNow(), result, null);
        }
        catch (Exception ex)
        {
            LogFailed(logger, ex);
            var state = ex is RebuildInProgressException ? "AlreadyRunningElsewhere" : "Failed";
            Status = new ReindexStatus(state, startedAt, time.GetUtcNow(), null, ex.Message);
        }
    }

    [LoggerMessage(LogLevel.Error, "Background index rebuild failed")]
    private static partial void LogFailed(ILogger logger, Exception ex);
}

/// <summary>
/// Creates the index + alias at startup when missing, so a fresh cluster serves (empty) results instead of
/// index_not_found errors. Failures are logged, not fatal: readiness reports the alias as missing (Degraded).
/// </summary>
public sealed partial class EnsureSearchIndexOnStartup(IAddressIndexer indexer, ILogger<EnsureSearchIndexOnStartup> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await indexer.EnsureIndexAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogFailed(logger, ex);
        }
    }

    [LoggerMessage(LogLevel.Warning, "Could not ensure the search index at startup")]
    private static partial void LogFailed(ILogger logger, Exception ex);
}

public static class SecurityHeaders
{
    /// <summary>
    /// The React app and the API share one origin. Leaflet needs inline style attributes and OpenStreetMap tiles;
    /// nothing else is loaded from elsewhere.
    /// </summary>
    internal const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data: https://*.tile.openstreetmap.org; connect-src 'self'; font-src 'self'; " +
        "object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";

    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app) => app.Use((context, next) =>
    {
        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";
        headers.ContentSecurityPolicy = ContentSecurityPolicy;
        return next(context);
    });
}
