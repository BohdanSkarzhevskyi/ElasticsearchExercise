using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Queues;
using NlAddress.Core.Addresses;
using NlAddress.Core.Storage;

namespace NlAddress.Infrastructure.Storage;

public sealed class StorageOptions
{
    public const string SectionName = "Storage";

    /// <summary>Local development (Azurite). In Azure leave empty and use the service URIs + managed identity.</summary>
    public string? ConnectionString { get; set; }
    public Uri? BlobServiceUri { get; set; }
    public Uri? QueueServiceUri { get; set; }

    public string RawContainer { get; set; } = "raw-addresses";
    public string ImportQueue { get; set; } = "import-requests";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ConnectionString) || BlobServiceUri is not null;
}

/// <summary>Stores each import's source payload as gzipped NDJSON: raw-addresses/pdok/{area}/{yyyy}/{MM}/{dd}/{HHmmss}.ndjson.gz</summary>
public sealed class BlobRawDataStore(BlobServiceClient blobs, StorageOptions options, TimeProvider time) : IRawDataStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<string> SaveAsync(string postcodeArea, IReadOnlyCollection<Address> addresses, CancellationToken ct = default)
    {
        var container = blobs.GetBlobContainerClient(options.RawContainer);
        await container.CreateIfNotExistsAsync(cancellationToken: ct);

        var now = time.GetUtcNow();
        var path = $"pdok/{postcodeArea}/{now:yyyy/MM/dd/HHmmss}.ndjson.gz";

        using var buffer = new MemoryStream();
        await using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
        {
            foreach (var a in addresses)
            {
                await JsonSerializer.SerializeAsync(gzip, a, Json, ct);
                gzip.WriteByte((byte)'\n');
            }
        }
        buffer.Position = 0;

        await container.GetBlobClient(path).UploadAsync(buffer, new BlobUploadOptions
        {
            HttpHeaders = new BlobHttpHeaders { ContentType = "application/x-ndjson", ContentEncoding = "gzip" },
            Metadata = new Dictionary<string, string>
            {
                ["source"] = "pdok-locatieserver",
                ["postcodeArea"] = postcodeArea,
                ["count"] = addresses.Count.ToString(),
            },
        }, ct);

        return $"{options.RawContainer}/{path}";
    }
}

/// <summary>Used when no storage account is configured (e.g. API-only local runs): raw payloads are not retained.</summary>
public sealed class NullRawDataStore : IRawDataStore
{
    public Task<string> SaveAsync(string postcodeArea, IReadOnlyCollection<Address> addresses, CancellationToken ct = default) =>
        Task.FromResult("(not retained)");
}

/// <param name="TraceParent">W3C traceparent of the request that enqueued the work, so the import can be
/// correlated with it end to end (API request → queue → Function).</param>
public sealed record ImportRequestMessage(string PostcodeArea, string? TraceParent = null);

public sealed class StorageImportQueue(QueueServiceClient queues, StorageOptions options) : IImportQueue
{
    private int _ensured;

    public async Task EnqueueAsync(IEnumerable<string> postcodeAreas, CancellationToken ct = default)
    {
        var queue = queues.GetQueueClient(options.ImportQueue);
        await EnsureQueueAsync(queue, ct);
        var traceParent = Activity.Current?.Id;
        foreach (var area in postcodeAreas.Where(PostalCode.IsArea).Distinct())
        {
            await queue.SendMessageAsync(JsonSerializer.Serialize(new ImportRequestMessage(area, traceParent), JsonSerializerOptions.Web), ct);
        }
    }

    /// <summary>
    /// Creates the queue when missing (Azurite). In Azure the queue is provisioned by Bicep and the web app's identity
    /// only has "Queue Data Message Sender", which cannot create queues: a 403 here is expected and harmless.
    /// </summary>
    private async Task EnsureQueueAsync(Azure.Storage.Queues.QueueClient queue, CancellationToken ct)
    {
        if (Volatile.Read(ref _ensured) == 1) return;
        try
        {
            await queue.CreateIfNotExistsAsync(cancellationToken: ct);
        }
        catch (RequestFailedException ex) when (ex.Status == 403)
        {
        }
        Volatile.Write(ref _ensured, 1);
    }
}
