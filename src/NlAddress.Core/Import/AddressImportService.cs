using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NlAddress.Core.Addresses;
using NlAddress.Core.Pdok;
using NlAddress.Core.Search;
using NlAddress.Core.Storage;

namespace NlAddress.Core.Import;

public sealed class ImportOptions
{
    public const string SectionName = "Import";

    /// <summary>Postcode areas (PC4) imported by the scheduled job. Defaults: Utrecht and Amsterdam city centres.</summary>
    public string[] PostcodeAreas { get; set; } = ["3511", "3512", "3513", "1011", "1012", "1015", "1016", "1017"];

    /// <summary>Addresses per SQL upsert / Elasticsearch bulk request.</summary>
    public int BatchSize { get; set; } = 1_000;

    /// <summary>Maximum number of areas one admin request may enqueue (API and Function HTTP trigger).</summary>
    public const int MaxAreasPerRequest = 50;
}

public sealed record ImportOutcome(string PostcodeArea, int Fetched, UpsertResult Upserted, int Indexed, int IndexFailures, string RawBlobPath, TimeSpan Duration);

/// <summary>Raised when Elasticsearch rejected documents with a retryable status; the queue message should be retried.</summary>
public sealed class TransientIndexingException(string message) : Exception(message);

/// <summary>
/// Imports one postcode area: PDOK → raw landing zone (Blob) → Azure SQL (MERGE) → Elasticsearch (bulk).
/// Every step is idempotent, so a queue message can be retried safely.
/// </summary>
public sealed partial class AddressImportService(
    IAddressSource source,
    IRawDataStore rawStore,
    IAddressRepository repository,
    IAddressIndexer indexer,
    IOptions<ImportOptions> options,
    ILogger<AddressImportService> logger)
{
    public const string MeterName = "NlAddress.Import";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Runs = Meter.CreateCounter<long>("nladdress.import.runs", description: "Import runs by status");
    private static readonly Counter<long> Upserted = Meter.CreateCounter<long>("nladdress.import.addresses", description: "Addresses written to SQL by kind");
    private static readonly Counter<long> IndexFailures = Meter.CreateCounter<long>("nladdress.import.index_failures", description: "Documents Elasticsearch rejected");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("nladdress.import.duration", unit: "s", description: "Import duration per postcode area");

    public async Task<ImportOutcome> ImportPostcodeAreaAsync(string postcodeArea, CancellationToken ct = default)
    {
        if (!PostalCode.IsArea(postcodeArea))
            throw new ArgumentException($"'{postcodeArea}' is not a 4-digit postcode area.", nameof(postcodeArea));

        var sw = Stopwatch.StartNew();
        var runId = await repository.StartImportRunAsync(postcodeArea, ct);
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["ImportRunId"] = runId, ["PostcodeArea"] = postcodeArea });
        try
        {
            var addresses = new List<Address>();
            await foreach (var a in source.GetByPostcodeAreaAsync(postcodeArea, ct)) addresses.Add(a);

            // De-duplicate defensively: the source is paged and could shift between requests.
            addresses = addresses.DistinctBy(a => a.Id).ToList();

            var rawPath = await rawStore.SaveAsync(postcodeArea, addresses, ct);

            var upserted = new UpsertResult(0, 0, 0);
            var indexed = 0;
            var failed = 0;
            var transient = 0;
            if (indexer.IsEnabled) await indexer.EnsureIndexAsync(ct);

            foreach (var batch in addresses.Chunk(Math.Max(options.Value.BatchSize, 1)))
            {
                var r = await repository.UpsertAsync(batch, ct);
                upserted = new UpsertResult(upserted.Inserted + r.Inserted, upserted.Updated + r.Updated, upserted.Unchanged + r.Unchanged);

                var b = await indexer.IndexAsync(batch, ct);
                indexed += b.Indexed;
                failed += b.Failed;
                transient += b.TransientFailures;
                foreach (var e in b.Errors.Take(5)) LogIndexError(logger, postcodeArea, e);
            }

            Upserted.Add(upserted.Inserted, new KeyValuePair<string, object?>("kind", "inserted"));
            Upserted.Add(upserted.Updated, new KeyValuePair<string, object?>("kind", "updated"));
            if (failed > 0) IndexFailures.Add(failed);

            // Elasticsearch was overloaded (429/5xx) even after retries: fail the run so the queue redelivers the
            // message. SQL is already up to date and the import is idempotent, so the retry only re-indexes.
            if (transient > 0)
                throw new TransientIndexingException($"{transient} documents were rejected with a retryable status by Elasticsearch.");

            var outcome = new ImportOutcome(postcodeArea, addresses.Count, upserted, indexed, failed, rawPath, sw.Elapsed);
            var status = failed == 0 ? ImportRunStatus.Succeeded : ImportRunStatus.CompletedWithErrors;
            await repository.CompleteImportRunAsync(runId, new ImportRun
            {
                PostcodeArea = postcodeArea,
                Status = status,
                Fetched = outcome.Fetched,
                Inserted = upserted.Inserted,
                Updated = upserted.Updated,
                Unchanged = upserted.Unchanged,
                Indexed = indexed,
                RawBlobPath = rawPath,
            }, ct);

            Record(status, sw);
            LogImported(logger, postcodeArea, outcome.Fetched, upserted.Inserted, upserted.Updated, upserted.Unchanged, indexed, sw.ElapsedMilliseconds);
            return outcome;
        }
        catch (Exception ex)
        {
            // Also covers cancellation (function timeout, host shutdown, scale-in), so a run never stays "Running".
            var cancelled = ex is OperationCanceledException && ct.IsCancellationRequested;
            var status = cancelled ? ImportRunStatus.Cancelled : ImportRunStatus.Failed;
            try
            {
                await repository.CompleteImportRunAsync(runId, new ImportRun
                {
                    PostcodeArea = postcodeArea,
                    Status = status,
                    Error = ex.Message.Length > 2000 ? ex.Message[..2000] : ex.Message,
                }, CancellationToken.None);
            }
            catch (Exception recordEx)
            {
                LogRecordFailed(logger, postcodeArea, recordEx);
            }
            Record(status, sw);
            throw;
        }
    }

    private static void Record(string status, Stopwatch sw)
    {
        var tag = new KeyValuePair<string, object?>("status", status);
        Runs.Add(1, tag);
        Duration.Record(sw.Elapsed.TotalSeconds, tag);
    }

    [LoggerMessage(LogLevel.Information,
        "Imported {Area}: fetched={Fetched} inserted={Inserted} updated={Updated} unchanged={Unchanged} indexed={Indexed} in {ElapsedMs} ms")]
    private static partial void LogImported(ILogger logger, string area, int fetched, int inserted, int updated, int unchanged, int indexed, long elapsedMs);

    [LoggerMessage(LogLevel.Warning, "Indexing error while importing {Area}: {Error}")]
    private static partial void LogIndexError(ILogger logger, string area, string error);

    [LoggerMessage(LogLevel.Error, "Could not record the outcome of the import of {Area}")]
    private static partial void LogRecordFailed(ILogger logger, string area, Exception ex);
}
