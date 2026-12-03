using NlAddress.Core.Addresses;

namespace NlAddress.Core.Search;

public sealed record AddressSearchQuery
{
    public string? Text { get; init; }
    public string? Province { get; init; }
    public string? Municipality { get; init; }
    public string? City { get; init; }
    public string? PostalCode { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 20;

    public const int MaxPageSize = 100;
    public const int MaxResultWindow = 10_000;
    public const int MaxTextLength = 100;
    public const int MaxFilterLength = 100;

    /// <summary>Offset of the first hit. Computed in 64-bit so huge page numbers cannot overflow into a negative offset.</summary>
    public long From => (Math.Max((long)Page, 1) - 1) * Math.Max(PageSize, 1);
}

public sealed record NearbyQuery(double Latitude, double Longitude, int RadiusMeters = 500, int Size = 20)
{
    public const int MaxRadiusMeters = 5_000;
}

public sealed record AddressHit(Address Address, double? Score, string? HighlightedDisplayName, double? DistanceMeters = null);

public sealed record FacetBucket(string Value, long Count);

public sealed record AddressSearchResult
{
    public required long Total { get; init; }
    public required IReadOnlyList<AddressHit> Hits { get; init; }
    public IReadOnlyDictionary<string, IReadOnlyList<FacetBucket>> Facets { get; init; } =
        new Dictionary<string, IReadOnlyList<FacetBucket>>();
    public required string Provider { get; init; }
    public long TookMs { get; init; }
}

public sealed record Suggestion(string Id, string Text, string? Highlighted);

/// <summary>Read side: full-text search over addresses (Elasticsearch, or SQL as a fallback).</summary>
public interface IAddressSearchService
{
    string Provider { get; }
    Task<AddressSearchResult> SearchAsync(AddressSearchQuery query, CancellationToken ct = default);
    Task<IReadOnlyList<Suggestion>> SuggestAsync(string prefix, int size = 8, CancellationToken ct = default);
    Task<AddressSearchResult> NearbyAsync(NearbyQuery query, CancellationToken ct = default);
}

/// <summary>Write side of the search index.</summary>
public interface IAddressIndexer
{
    bool IsEnabled { get; }
    Task EnsureIndexAsync(CancellationToken ct = default);
    Task<BulkIndexResult> IndexAsync(IReadOnlyCollection<Address> addresses, CancellationToken ct = default);
    /// <summary>
    /// Builds a brand-new index from <paramref name="source"/> and atomically swaps the alias to it.
    /// <paramref name="changedSince"/> (optional) re-reads rows changed after the rebuild started, so writes that
    /// landed in the old index while the new one was loading are not lost by the swap.
    /// </summary>
    Task<ReindexResult> RebuildAsync(
        IAsyncEnumerable<Address> source,
        Func<DateTimeOffset, IAsyncEnumerable<Address>>? changedSince = null,
        CancellationToken ct = default);
}

/// <param name="TransientFailures">Items that still failed with a retryable status (429/5xx) after in-process retries.</param>
public sealed record BulkIndexResult(int Indexed, int Failed, IReadOnlyList<string> Errors, int TransientFailures = 0)
{
    public static BulkIndexResult Empty { get; } = new(0, 0, []);
}

public sealed record ReindexResult(string NewIndex, string? PreviousIndex, long Documents, TimeSpan Duration, long CaughtUp = 0);

/// <summary>Thrown when a rebuild is requested while another one holds the rebuild lock.</summary>
public sealed class RebuildInProgressException(string message) : InvalidOperationException(message);

/// <summary>No-op indexer used when Elasticsearch is not configured (e.g. in Azure without an ES cluster).</summary>
public sealed class DisabledAddressIndexer : IAddressIndexer
{
    public bool IsEnabled => false;
    public Task EnsureIndexAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task<BulkIndexResult> IndexAsync(IReadOnlyCollection<Address> addresses, CancellationToken ct = default) =>
        Task.FromResult(BulkIndexResult.Empty);
    public Task<ReindexResult> RebuildAsync(
        IAsyncEnumerable<Address> source, Func<DateTimeOffset, IAsyncEnumerable<Address>>? changedSince = null, CancellationToken ct = default) =>
        throw new InvalidOperationException("Elasticsearch is not configured; set Elasticsearch:Uri.");
}
