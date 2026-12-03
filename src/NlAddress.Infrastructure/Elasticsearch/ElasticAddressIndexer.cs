using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.Core.Bulk;
using Elastic.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NlAddress.Core.Addresses;
using NlAddress.Core.Search;

namespace NlAddress.Infrastructure.Elasticsearch;

/// <summary>
/// Manages the address index lifecycle:
/// <list type="bullet">
/// <item>versioned concrete indices behind a single alias,</item>
/// <item>incremental bulk indexing through the alias (per-item retries for 429/5xx),</item>
/// <item>zero-downtime full rebuilds: load a new index with refresh disabled, swap the alias atomically, then
/// re-index rows that changed in SQL while the rebuild ran (they were written to the old index).</item>
/// </list>
/// Rebuilds are single-flight across processes: a lock index (<c>{alias}_rebuild_lock</c>) is created atomically
/// by the rebuild that wins and deleted when it finishes. A failed rebuild deletes its half-built index.
/// Index/alias administration uses raw JSON through the low-level transport so the mapping lives in one
/// reviewable file (address-index.json); document operations use the typed client.
/// </summary>
public sealed partial class ElasticAddressIndexer(
    ElasticsearchClient client,
    IOptions<ElasticsearchOptions> options,
    TimeProvider time,
    ILogger<ElasticAddressIndexer> logger) : IAddressIndexer
{
    private const int RebuildBatchSize = 2_000;
    private const int MaxBulkAttempts = 4;

    /// <summary>Safety margin between the app clock and SQL's SYSUTCDATETIME() for the post-swap catch-up.</summary>
    internal static readonly TimeSpan CatchUpClockSkew = TimeSpan.FromMinutes(5);

    /// <summary>A lock older than this belongs to a rebuild whose process died; it is taken over.</summary>
    internal static readonly TimeSpan StaleLockAfter = TimeSpan.FromHours(2);

    private string Alias => options.Value.IndexAlias;
    private string LockIndex => $"{Alias}_rebuild_lock";
    internal TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    public bool IsEnabled => true;

    public async Task EnsureIndexAsync(CancellationToken ct = default)
    {
        if (await AliasExistsAsync(ct)) return;

        var index = NewIndexName();
        var created = false;
        try
        {
            await CreateIndexAsync(index, bulkLoad: false, ct);
            created = true;
            await SendAsync(Elastic.Transport.HttpMethod.POST, "/_aliases",
                new JsonObject { ["actions"] = new JsonArray(AliasAction("add", index, isWriteIndex: true)) }, ct);
            LogCreated(logger, index, Alias);
        }
        catch (InvalidOperationException)
        {
            // Lost a race with a concurrent import (e.g. parallel queue messages): another index already became the
            // alias's write index, or another process created an index with the same name. Remove only an index we
            // created (never the winner's), and accept the winner.
            if (created) await DeleteIndexQuietlyAsync(index);
            // The winner may still be between "create index" and "add alias".
            for (var i = 0; i < 10; i++)
            {
                if (await AliasExistsAsync(CancellationToken.None)) return;
                await Task.Delay(TimeSpan.FromMilliseconds(200), time, CancellationToken.None);
            }
            throw;
        }
    }

    public async Task<BulkIndexResult> IndexAsync(IReadOnlyCollection<Address> addresses, CancellationToken ct = default)
    {
        if (addresses.Count == 0) return BulkIndexResult.Empty;
        return await BulkAsync(Alias, addresses, ct);
    }

    public async Task<ReindexResult> RebuildAsync(
        IAsyncEnumerable<Address> source,
        Func<DateTimeOffset, IAsyncEnumerable<Address>>? changedSince = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        await AcquireRebuildLockAsync(ct);
        try
        {
            var startedAt = time.GetUtcNow();
            var previous = await GetIndicesBehindAliasAsync(ct);
            await DeleteOrphanIndicesAsync(previous, ct);

            var newIndex = NewIndexName();
            await CreateIndexAsync(newIndex, bulkLoad: true, ct);

            long total = 0;
            try
            {
                var batch = new List<Address>(RebuildBatchSize);
                await foreach (var address in source.WithCancellation(ct))
                {
                    batch.Add(address);
                    if (batch.Count < RebuildBatchSize) continue;
                    total += await FlushAsync(newIndex, batch, ct);
                }
                if (batch.Count > 0) total += await FlushAsync(newIndex, batch, ct);

                // Restore normal settings for serving traffic, then make everything searchable.
                await SendAsync(Elastic.Transport.HttpMethod.PUT, $"/{newIndex}/_settings",
                    new JsonObject { ["index"] = new JsonObject { ["refresh_interval"] = "1s", ["number_of_replicas"] = options.Value.NumberOfReplicas } }, ct);
                await client.Indices.RefreshAsync(newIndex, ct);

                // Atomic swap: readers never see an empty or half-built index. From here on the work is committed,
                // so it is no longer bound to the caller's token.
                var actions = new JsonArray(AliasAction("add", newIndex, isWriteIndex: true));
                foreach (var old in previous) actions.Add(AliasAction("remove", old));
                await SendAsync(Elastic.Transport.HttpMethod.POST, "/_aliases", new JsonObject { ["actions"] = actions }, CancellationToken.None);
            }
            catch
            {
                LogRebuildFailed(logger, newIndex);
                await DeleteIndexQuietlyAsync(newIndex);
                throw;
            }

            // Imports that ran during the load wrote to the old index; their rows have UpdatedAt >= startedAt in SQL.
            long caughtUp = 0;
            if (changedSince is not null)
            {
                var batch = new List<Address>(RebuildBatchSize);
                await foreach (var address in changedSince(startedAt - CatchUpClockSkew).WithCancellation(CancellationToken.None))
                {
                    batch.Add(address);
                    if (batch.Count < RebuildBatchSize) continue;
                    caughtUp += await FlushAsync(Alias, batch, CancellationToken.None);
                }
                if (batch.Count > 0) caughtUp += await FlushAsync(Alias, batch, CancellationToken.None);
            }

            foreach (var old in previous) await DeleteIndexQuietlyAsync(old);

            LogRebuilt(logger, newIndex, total, caughtUp, sw.ElapsedMilliseconds);
            return new ReindexResult(newIndex, previous.FirstOrDefault(), total, sw.Elapsed, caughtUp);
        }
        finally
        {
            await DeleteIndexQuietlyAsync(LockIndex);
        }

        async Task<long> FlushAsync(string target, List<Address> items, CancellationToken token)
        {
            var r = await BulkAsync(target, items, token);
            items.Clear();
            if (r.Failed > 0)
                throw new InvalidOperationException($"Rebuild aborted: {r.Failed} documents failed. First error: {r.Errors.FirstOrDefault()}");
            return r.Indexed;
        }
    }

    private async Task AcquireRebuildLockAsync(CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var body = new JsonObject
            {
                ["settings"] = new JsonObject { ["number_of_shards"] = 1, ["number_of_replicas"] = 0 },
                ["mappings"] = new JsonObject { ["_meta"] = new JsonObject { ["host"] = Environment.MachineName, ["startedAt"] = time.GetUtcNow().ToString("O") } },
            };
            var response = await client.Transport.RequestAsync<StringResponse>(
                Elastic.Transport.HttpMethod.PUT, $"/{LockIndex}", PostData.String(body.ToJsonString()), ct);
            if (response.ApiCallDetails.HasSuccessfulStatusCode) return;
            if (!response.Body.Contains("resource_already_exists_exception", StringComparison.Ordinal))
                EnsureSuccess(response, "acquire rebuild lock");

            var created = await GetCreationDateAsync(LockIndex, ct);
            if (created is null || time.GetUtcNow() - created < StaleLockAfter)
                throw new RebuildInProgressException($"Another rebuild of '{Alias}' is in progress (lock index {LockIndex}).");

            LogStaleLock(logger, LockIndex, created.Value);
            await DeleteIndexQuietlyAsync(LockIndex);
        }
        throw new RebuildInProgressException($"Could not acquire the rebuild lock for '{Alias}'.");
    }

    private async Task<DateTimeOffset?> GetCreationDateAsync(string index, CancellationToken ct)
    {
        var response = await client.Transport.RequestAsync<StringResponse>(
            Elastic.Transport.HttpMethod.GET, $"/{index}/_settings/index.creation_date", ct);
        if (!response.ApiCallDetails.HasSuccessfulStatusCode) return null;
        var value = JsonNode.Parse(response.Body)?[index]?["settings"]?["index"]?["creation_date"]?.GetValue<string>();
        return long.TryParse(value, out var ms) ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
    }

    /// <summary>Deletes versioned indices of this alias that are not behind it (left by crashed rebuilds before this fix).</summary>
    private async Task DeleteOrphanIndicesAsync(IReadOnlyList<string> live, CancellationToken ct)
    {
        var response = await client.Transport.RequestAsync<StringResponse>(
            Elastic.Transport.HttpMethod.GET, $"/_cat/indices/{Alias}-*?format=json&h=index", ct);
        if (!response.ApiCallDetails.HasSuccessfulStatusCode) return;

        var versioned = new Regex($"^{Regex.Escape(Alias)}-[0-9]{{17}}$");
        var orphans = (JsonNode.Parse(response.Body)?.AsArray() ?? [])
            .Select(n => n?["index"]?.GetValue<string>())
            .OfType<string>()
            .Where(i => versioned.IsMatch(i) && !live.Contains(i));
        foreach (var orphan in orphans)
        {
            LogOrphan(logger, orphan);
            await DeleteIndexQuietlyAsync(orphan);
        }
    }

    private async Task<BulkIndexResult> BulkAsync(string target, IReadOnlyCollection<Address> addresses, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var pending = addresses.DistinctBy(a => a.Id).ToList();
        var indexed = 0;
        var transient = 0;
        var errors = new List<string>();

        for (var attempt = 1; pending.Count > 0; attempt++)
        {
            var operations = new BulkOperationsCollection();
            foreach (var a in pending)
                operations.Add(new BulkIndexOperation<AddressDocument>(AddressDocument.From(a, now)) { Id = a.Id });

            var response = await client.BulkAsync(new BulkRequest(target) { Operations = operations }, ct);
            var lastAttempt = attempt >= MaxBulkAttempts;

            if (response.Items.Count == 0)
            {
                var status = response.ApiCallDetails?.HttpStatusCode;
                if (!lastAttempt && IsRetryable(status))
                {
                    await DelayAsync(attempt, ct);
                    continue;
                }
                throw new InvalidOperationException($"Bulk request failed ({status?.ToString() ?? "no response"}).");
            }

            var retry = new List<Address>();
            var items = response.Items.ToList(); // same order as the operations
            for (var i = 0; i < items.Count && i < pending.Count; i++)
            {
                var item = items[i];
                if (item.Error is null) { indexed++; continue; }
                if (IsRetryable(item.Status))
                {
                    if (!lastAttempt) { retry.Add(pending[i]); continue; }
                    transient++;
                }
                errors.Add($"{item.Id}: {item.Status} {item.Error.Type} {item.Error.Reason}");
            }

            if (retry.Count == 0) break;
            LogBulkRetry(logger, retry.Count, attempt);
            pending = retry;
            await DelayAsync(attempt, ct);
        }

        return new BulkIndexResult(indexed, errors.Count, errors, transient);
    }

    private static bool IsRetryable(int? status) => status is 429 or >= 500;

    private Task DelayAsync(int attempt, CancellationToken ct) =>
        Task.Delay(RetryBaseDelay * Math.Pow(2, attempt - 1) * (0.8 + Random.Shared.NextDouble() * 0.4), time, ct);

    private async Task CreateIndexAsync(string index, bool bulkLoad, CancellationToken ct)
    {
        var body = IndexDefinition.Load();
        var settings = body["settings"]!;
        // Bulk-load tuning: no refreshes and no replicas while loading; restored before the alias swap.
        settings["number_of_replicas"] = bulkLoad ? 0 : options.Value.NumberOfReplicas;
        if (bulkLoad) settings["refresh_interval"] = "-1";
        await SendAsync(Elastic.Transport.HttpMethod.PUT, $"/{index}", body, ct);
    }

    private async Task<bool> AliasExistsAsync(CancellationToken ct)
    {
        var exists = await client.Transport.RequestAsync<StringResponse>(Elastic.Transport.HttpMethod.HEAD, $"/_alias/{Alias}", ct);
        return exists.ApiCallDetails.HttpStatusCode == 200;
    }

    private async Task<IReadOnlyList<string>> GetIndicesBehindAliasAsync(CancellationToken ct)
    {
        var response = await client.Transport.RequestAsync<StringResponse>(Elastic.Transport.HttpMethod.GET, $"/_alias/{Alias}", ct);
        if (response.ApiCallDetails.HttpStatusCode == 404) return [];
        EnsureSuccess(response, "get alias");
        return JsonNode.Parse(response.Body)!.AsObject().Select(kv => kv.Key).ToList();
    }

    private async Task DeleteIndexQuietlyAsync(string index)
    {
        try
        {
            var response = await client.Transport.RequestAsync<StringResponse>(Elastic.Transport.HttpMethod.DELETE, $"/{index}", CancellationToken.None);
            if (!response.ApiCallDetails.HasSuccessfulStatusCode && response.ApiCallDetails.HttpStatusCode != 404)
                LogDeleteFailed(logger, index, response.ApiCallDetails.HttpStatusCode);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogDeleteFailed(logger, index, null);
        }
    }

    private async Task SendAsync(Elastic.Transport.HttpMethod method, string path, JsonNode body, CancellationToken ct)
    {
        var response = await client.Transport.RequestAsync<StringResponse>(
            method, path, PostData.String(body.ToJsonString()), ct);
        EnsureSuccess(response, $"{method} {path}");
    }

    private static void EnsureSuccess(StringResponse response, string operation)
    {
        if (response.ApiCallDetails.HasSuccessfulStatusCode) return;
        throw new InvalidOperationException(
            $"Elasticsearch {operation} failed ({response.ApiCallDetails.HttpStatusCode}): {response.Body}");
    }

    private JsonObject AliasAction(string action, string index, bool? isWriteIndex = null)
    {
        var inner = new JsonObject { ["index"] = index, ["alias"] = Alias };
        if (isWriteIndex is { } w) inner["is_write_index"] = w;
        return new JsonObject { [action] = inner };
    }

    private string NewIndexName() => $"{Alias}-{time.GetUtcNow():yyyyMMddHHmmssfff}";

    [LoggerMessage(LogLevel.Information, "Created index {Index} behind alias {Alias}")]
    private static partial void LogCreated(ILogger logger, string index, string alias);

    [LoggerMessage(LogLevel.Information, "Rebuilt {Index} with {Documents} documents (+{CaughtUp} changed during the rebuild) in {ElapsedMs} ms; alias swapped")]
    private static partial void LogRebuilt(ILogger logger, string index, long documents, long caughtUp, long elapsedMs);

    [LoggerMessage(LogLevel.Error, "Rebuild into {Index} failed; deleting the partial index")]
    private static partial void LogRebuildFailed(ILogger logger, string index);

    [LoggerMessage(LogLevel.Warning, "Taking over stale rebuild lock {LockIndex} created at {CreatedAt}")]
    private static partial void LogStaleLock(ILogger logger, string lockIndex, DateTimeOffset createdAt);

    [LoggerMessage(LogLevel.Warning, "Deleting orphan index {Index} (not behind the alias)")]
    private static partial void LogOrphan(ILogger logger, string index);

    [LoggerMessage(LogLevel.Warning, "Could not delete index {Index} (HTTP {Status})")]
    private static partial void LogDeleteFailed(ILogger logger, string index, int? status);

    [LoggerMessage(LogLevel.Warning, "Retrying {Count} bulk items rejected with a retryable status (attempt {Attempt})")]
    private static partial void LogBulkRetry(ILogger logger, int count, int attempt);
}

internal static class IndexDefinition
{
    private static readonly Lazy<string> Json = new(() =>
    {
        using var stream = typeof(IndexDefinition).Assembly.GetManifestResourceStream("address-index.json")
                           ?? throw new InvalidOperationException("Embedded address-index.json not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    /// <summary>Returns a fresh, mutable copy of the index settings + mappings.</summary>
    public static JsonNode Load() => JsonNode.Parse(Json.Value, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip })!;
}
