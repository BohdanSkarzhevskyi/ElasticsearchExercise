using NlAddress.Core.Addresses;

namespace NlAddress.Core.Storage;

public sealed record UpsertResult(int Inserted, int Updated, int Unchanged)
{
    public int Total => Inserted + Updated + Unchanged;
}

public sealed record ImportRun
{
    public long Id { get; init; }
    public required string PostcodeArea { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public required string Status { get; init; }
    public int Fetched { get; init; }
    public int Inserted { get; init; }
    public int Updated { get; init; }
    public int Unchanged { get; init; }
    public int Indexed { get; init; }
    public string? RawBlobPath { get; init; }
    public string? Error { get; init; }
}

/// <summary>What anonymous callers see of an import run: no error text or internal storage paths.</summary>
public sealed record PublicImportRun(
    long Id, string PostcodeArea, DateTimeOffset StartedAt, DateTimeOffset? CompletedAt, string Status,
    int Fetched, int Inserted, int Updated, int Unchanged, int Indexed)
{
    public static PublicImportRun From(ImportRun r) =>
        new(r.Id, r.PostcodeArea, r.StartedAt, r.CompletedAt, r.Status, r.Fetched, r.Inserted, r.Updated, r.Unchanged, r.Indexed);
}

public static class ImportRunStatus
{
    public const string Running = "Running";
    public const string Succeeded = "Succeeded";
    public const string CompletedWithErrors = "CompletedWithErrors";
    public const string Failed = "Failed";
    public const string Cancelled = "Cancelled";
}

public sealed record AreaStatistic(string Province, string Municipality, long Addresses, DateTimeOffset? LastUpdated);

/// <summary>Azure SQL is the system of record; Elasticsearch is a derived read model.</summary>
public interface IAddressRepository
{
    Task<UpsertResult> UpsertAsync(IReadOnlyCollection<Address> addresses, CancellationToken ct = default);
    Task<Address?> GetByIdAsync(string id, CancellationToken ct = default);
    IAsyncEnumerable<Address> StreamAllAsync(CancellationToken ct = default);
    /// <summary>Rows inserted or updated at or after <paramref name="since"/> (UTC, SQL server clock).</summary>
    IAsyncEnumerable<Address> StreamChangedSinceAsync(DateTimeOffset since, CancellationToken ct = default);
    Task<long> CountAsync(CancellationToken ct = default);
    Task<IReadOnlyList<AreaStatistic>> GetStatisticsAsync(CancellationToken ct = default);

    Task<long> StartImportRunAsync(string postcodeArea, CancellationToken ct = default);
    Task CompleteImportRunAsync(long runId, ImportRun outcome, CancellationToken ct = default);
    Task<IReadOnlyList<ImportRun>> GetRecentImportRunsAsync(int count, CancellationToken ct = default);
}

/// <summary>Landing zone for raw source payloads (Blob Storage), kept for replay and auditing.</summary>
public interface IRawDataStore
{
    Task<string> SaveAsync(string postcodeArea, IReadOnlyCollection<Address> addresses, CancellationToken ct = default);
}

/// <summary>Queue of postcode areas waiting to be imported.</summary>
public interface IImportQueue
{
    Task EnqueueAsync(IEnumerable<string> postcodeAreas, CancellationToken ct = default);
}
