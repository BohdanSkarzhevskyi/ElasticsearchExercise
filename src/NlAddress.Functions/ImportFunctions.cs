using System.Diagnostics;
using System.Text.Json;
using Azure.Storage.Queues;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration.AzureAppConfiguration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NlAddress.Core.Addresses;
using NlAddress.Core.Import;
using NlAddress.Core.Search;
using NlAddress.Core.Storage;
using NlAddress.Infrastructure.Storage;

namespace NlAddress.Functions;

/// <summary>
/// Import pipeline:
///   ScheduledImport (timer) / TriggerImport (HTTP)  →  queue "import-requests" (one message per PC4 area)
///   ImportPostcodeArea (queue trigger)              →  PDOK → Blob (raw) → Azure SQL → Elasticsearch
/// Fan-out through a queue gives per-area retries and a poison queue for free.
/// </summary>
public sealed partial class ImportFunctions(
    IImportQueue queue,
    AddressImportService importer,
    IOptionsMonitor<ImportOptions> options,
    IEnumerable<IConfigurationRefresherProvider> refreshers,
    ILogger<ImportFunctions> logger)
{
    internal static readonly ActivitySource Activities = new("NlAddress.Functions");

    [Function(nameof(ScheduledImport))]
    public async Task ScheduledImport([TimerTrigger("%Import:Schedule%")] TimerInfo timer, CancellationToken ct)
    {
        await RefreshConfigurationAsync();
        var areas = options.CurrentValue.PostcodeAreas;
        await queue.EnqueueAsync(areas, ct);
        LogScheduled(logger, areas.Length);
    }

    [Function(nameof(TriggerImport))]
    public async Task<IActionResult> TriggerImport(
        [HttpTrigger(AuthorizationLevel.Function, "post", Route = "import")] HttpRequest request, CancellationToken ct)
    {
        await RefreshConfigurationAsync();
        var (requested, error) = await ReadRequestAsync(request, ct);
        if (error is not null) return new BadRequestObjectResult(error);

        var areas = (requested ?? options.CurrentValue.PostcodeAreas).Where(PostalCode.IsArea).Distinct().ToArray();
        if (areas.Length is 0 or > ImportOptions.MaxAreasPerRequest)
            return new BadRequestObjectResult($"Provide 1-{ImportOptions.MaxAreasPerRequest} valid 4-digit postcode areas.");

        await queue.EnqueueAsync(areas, ct);
        return new AcceptedResult(location: (string?)null, value: new { queued = areas });
    }

    [Function(nameof(ImportPostcodeArea))]
    public async Task ImportPostcodeArea(
        [QueueTrigger("import-requests", Connection = "AzureWebJobsStorage")] ImportRequestMessage message,
        CancellationToken ct)
    {
        // Continue the trace of the request that enqueued the work (API → queue → Function).
        using var activity = Activities.StartActivity(nameof(ImportPostcodeArea), ActivityKind.Consumer, message.TraceParent);
        using var scope = logger.BeginScope(new Dictionary<string, object?> { ["EnqueuedBy"] = message.TraceParent });

        // Exceptions bubble up so the runtime retries (maxDequeueCount=5) and then moves the message to the poison queue.
        await importer.ImportPostcodeAreaAsync(message.PostcodeArea, ct);
    }

    /// <summary>An empty body means "use the configured areas"; malformed JSON is a 400, not a 500.</summary>
    public static async Task<(string[]? Areas, string? Error)> ReadRequestAsync(HttpRequest request, CancellationToken ct)
    {
        using var reader = new StreamReader(request.Body);
        var body = await reader.ReadToEndAsync(ct);
        if (string.IsNullOrWhiteSpace(body)) return (null, null);
        try
        {
            return (JsonSerializer.Deserialize<AdminImportRequest>(body, JsonSerializerOptions.Web)?.PostcodeAreas, null);
        }
        catch (JsonException)
        {
            return (null, "Body must be JSON: {\"postcodeAreas\":[\"3511\"]}");
        }
    }

    private async Task RefreshConfigurationAsync()
    {
        foreach (var provider in refreshers)
            foreach (var refresher in provider.Refreshers)
                await refresher.TryRefreshAsync();
    }

    public sealed record AdminImportRequest(string[]? PostcodeAreas);

    [LoggerMessage(LogLevel.Information, "Scheduled import queued {Count} postcode areas")]
    private static partial void LogScheduled(ILogger logger, int count);
}

public sealed record ReindexRequestMessage(string? RequestedBy = null);

/// <summary>
/// Zero-downtime full rebuild of the search index from Azure SQL (new index + alias swap + catch-up).
/// The HTTP trigger only enqueues: a rebuild can outlive the ~230 s HTTP front-end limit, and a queue trigger gets
/// retries and a poison queue. The indexer's lock index keeps rebuilds single-flight across instances.
/// </summary>
public sealed partial class IndexFunctions(
    IAddressIndexer indexer,
    IAddressRepository repository,
    IServiceProvider services,
    ILogger<IndexFunctions> logger)
{
    public const string QueueName = "reindex-requests";

    [Function(nameof(TriggerReindex))]
    public async Task<IActionResult> TriggerReindex(
        [HttpTrigger(AuthorizationLevel.Function, "post", Route = "reindex")] HttpRequest request, CancellationToken ct)
    {
        if (!indexer.IsEnabled)
            return new ConflictObjectResult("Elasticsearch is not configured in this environment.");

        if (services.GetService(typeof(QueueServiceClient)) is not QueueServiceClient queues)
            return new ConflictObjectResult("Storage (Storage:*) is not configured; cannot queue a rebuild.");

        var queue = queues.GetQueueClient(QueueName);
        await queue.CreateIfNotExistsAsync(cancellationToken: ct);
        await queue.SendMessageAsync(JsonSerializer.Serialize(new ReindexRequestMessage(Activity.Current?.Id), JsonSerializerOptions.Web), ct);
        return new AcceptedResult(location: (string?)null, value: new { queued = true });
    }

    [Function(nameof(RebuildSearchIndex))]
    public async Task RebuildSearchIndex(
        [QueueTrigger(QueueName, Connection = "AzureWebJobsStorage")] ReindexRequestMessage message,
        CancellationToken ct)
    {
        if (!indexer.IsEnabled) return;
        try
        {
            var result = await indexer.RebuildAsync(
                repository.StreamAllAsync(ct), since => repository.StreamChangedSinceAsync(since, ct), ct);
            LogRebuilt(logger, result.NewIndex, result.Documents, result.CaughtUp);
        }
        catch (RebuildInProgressException ex)
        {
            // Another instance is already rebuilding; a second rebuild right after it would add nothing.
            LogSkipped(logger, ex.Message);
        }
    }

    [LoggerMessage(LogLevel.Information, "Rebuilt {Index}: {Documents} documents, {CaughtUp} caught up")]
    private static partial void LogRebuilt(ILogger logger, string index, long documents, long caughtUp);

    [LoggerMessage(LogLevel.Warning, "Rebuild skipped: {Reason}")]
    private static partial void LogSkipped(ILogger logger, string reason);
}
