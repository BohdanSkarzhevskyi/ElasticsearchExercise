using NlAddress.Core.Addresses;

namespace NlAddress.Infrastructure.Elasticsearch;

public sealed class ElasticsearchOptions
{
    public const string SectionName = "Elasticsearch";

    /// <summary>Cluster URL. When empty, Elasticsearch is disabled and the SQL search fallback is used.</summary>
    public string? Uri { get; set; }

    /// <summary>Base64 API key (preferred). Stored in Key Vault, surfaced via App Configuration.</summary>
    public string? ApiKey { get; set; }

    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Alias the application reads/writes through; concrete indices are versioned ("addresses-20261201120000").</summary>
    public string IndexAlias { get; set; } = "addresses";

    /// <summary>Skip TLS validation — only for local self-signed clusters (e.g. Testcontainers).</summary>
    public bool DisableCertificateValidation { get; set; }

    /// <summary>Replicas per index once it serves traffic. 0 for single-node (local/CI); ≥1 on a real cluster.</summary>
    public int NumberOfReplicas { get; set; }

    /// <summary>Server-side search timeout; partial results are returned instead of tying up the cluster.</summary>
    public TimeSpan SearchTimeout { get; set; } = TimeSpan.FromSeconds(2);

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Uri);
}

/// <summary>Shape of the document stored in Elasticsearch (camelCase JSON).</summary>
public sealed record AddressDocument
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string Street { get; init; }
    public int HouseNumber { get; init; }
    public string? HouseLetter { get; init; }
    public string? HouseNumberAddition { get; init; }
    public required string PostalCode { get; init; }
    public required string PostalCodeArea { get; init; }
    public required string City { get; init; }
    public required string Municipality { get; init; }
    public string? MunicipalityCode { get; init; }
    public required string Province { get; init; }
    public string? ProvinceCode { get; init; }
    public string? Neighbourhood { get; init; }
    public string? District { get; init; }
    public string? AddressableObjectId { get; init; }
    public GeoPoint? Location { get; init; }
    public DateTimeOffset IndexedAt { get; init; }

    public static AddressDocument From(Address a, DateTimeOffset now) => new()
    {
        Id = a.Id,
        DisplayName = a.DisplayName,
        Street = a.Street,
        HouseNumber = a.HouseNumber,
        HouseLetter = a.HouseLetter,
        HouseNumberAddition = a.HouseNumberAddition,
        PostalCode = a.PostalCode,
        PostalCodeArea = a.PostalCodeArea,
        City = a.City,
        Municipality = a.Municipality,
        MunicipalityCode = a.MunicipalityCode,
        Province = a.Province,
        ProvinceCode = a.ProvinceCode,
        Neighbourhood = a.Neighbourhood,
        District = a.District,
        AddressableObjectId = a.AddressableObjectId,
        Location = a is { Latitude: { } lat, Longitude: { } lon } ? new GeoPoint(lat, lon) : null,
        IndexedAt = now,
    };

    public Address ToAddress() => new()
    {
        Id = Id,
        DisplayName = DisplayName,
        Street = Street,
        HouseNumber = HouseNumber,
        HouseLetter = HouseLetter,
        HouseNumberAddition = HouseNumberAddition,
        PostalCode = PostalCode,
        City = City,
        Municipality = Municipality,
        MunicipalityCode = MunicipalityCode,
        Province = Province,
        ProvinceCode = ProvinceCode,
        Neighbourhood = Neighbourhood,
        District = District,
        AddressableObjectId = AddressableObjectId,
        Latitude = Location?.Lat,
        Longitude = Location?.Lon,
    };
}

public sealed record GeoPoint(double Lat, double Lon);
