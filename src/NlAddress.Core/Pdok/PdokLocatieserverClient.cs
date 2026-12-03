using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using NlAddress.Core.Addresses;

namespace NlAddress.Core.Pdok;

public sealed class PdokOptions
{
    public const string SectionName = "Pdok";
    public Uri BaseUrl { get; set; } = new("https://api.pdok.nl/bzk/locatieserver/search/v3_1/");
}

public interface IAddressSource
{
    IAsyncEnumerable<Address> GetByPostcodeAreaAsync(string postcodeArea, CancellationToken ct = default);
}

/// <summary>
/// Client for the PDOK Locatieserver (public, keyless API on top of the Dutch BAG register).
/// https://api.pdok.nl/bzk/locatieserver/search/v3_1/ui/
/// </summary>
public sealed partial class PdokLocatieserverClient(HttpClient http, ILogger<PdokLocatieserverClient> logger) : IAddressSource
{
    private const string Fields =
        "id,nummeraanduiding_id,adresseerbaarobject_id,weergavenaam,straatnaam,huisnummer,huisletter," +
        "huisnummertoevoeging,postcode,woonplaatsnaam,gemeentenaam,gemeentecode,provincienaam,provinciecode," +
        "buurtnaam,wijknaam,centroide_ll";

    public async IAsyncEnumerable<Address> GetByPostcodeAreaAsync(
        string postcodeArea, [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!PostalCode.IsArea(postcodeArea))
            throw new ArgumentException($"'{postcodeArea}' is not a 4-digit postcode area.", nameof(postcodeArea));

        const int pageSize = 100; // Locatieserver caps rows per request at 100.
        var start = 0;
        long total;
        do
        {
            var url = $"free?q=*:*&fq=type:adres&fq=postcode:{postcodeArea}*&fl={Fields}" +
                      $"&sort=id%20asc&rows={pageSize}&start={start}";
            var page = await http.GetFromJsonAsync<SolrEnvelope>(url, ct)
                       ?? throw new InvalidOperationException("Empty response from PDOK.");

            total = page.Response.NumFound;
            LogPage(logger, postcodeArea, start, total);

            foreach (var doc in page.Response.Docs)
            {
                if (Map(doc) is { } address) yield return address;
            }

            start += pageSize;
        } while (start < total);
    }

    internal static Address? Map(PdokDocument d)
    {
        if (d.NummeraanduidingId is null || d.Straatnaam is null || d.Huisnummer is null || d.Postcode is null)
            return null;

        var (lat, lon) = ParsePoint(d.CentroideLl);
        return new Address
        {
            Id = d.NummeraanduidingId,
            DisplayName = d.Weergavenaam ?? $"{d.Straatnaam} {d.Huisnummer}, {d.Postcode} {d.Woonplaatsnaam}",
            Street = d.Straatnaam,
            HouseNumber = d.Huisnummer.Value,
            HouseLetter = d.Huisletter,
            HouseNumberAddition = d.Huisnummertoevoeging,
            PostalCode = d.Postcode,
            City = d.Woonplaatsnaam ?? string.Empty,
            Municipality = d.Gemeentenaam ?? string.Empty,
            MunicipalityCode = d.Gemeentecode,
            Province = d.Provincienaam ?? string.Empty,
            ProvinceCode = d.Provinciecode,
            Neighbourhood = d.Buurtnaam,
            District = d.Wijknaam,
            AddressableObjectId = d.AdresseerbaarobjectId,
            Latitude = lat,
            Longitude = lon,
        };
    }

    /// <summary>Parses WKT "POINT(lon lat)" (WGS84).</summary>
    internal static (double? Lat, double? Lon) ParsePoint(string? wkt)
    {
        if (string.IsNullOrWhiteSpace(wkt)) return (null, null);
        var open = wkt.IndexOf('(');
        var close = wkt.IndexOf(')');
        if (open < 0 || close <= open) return (null, null);

        var parts = wkt[(open + 1)..close].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 ||
            !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon) ||
            !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat))
            return (null, null);

        return (lat, lon);
    }

    [LoggerMessage(LogLevel.Debug, "PDOK page for {Area}: start={Start} of {Total}")]
    private static partial void LogPage(ILogger logger, string area, int start, long total);

    internal sealed record SolrEnvelope([property: JsonPropertyName("response")] SolrResponse Response);

    internal sealed record SolrResponse(
        [property: JsonPropertyName("numFound")] long NumFound,
        [property: JsonPropertyName("docs")] IReadOnlyList<PdokDocument> Docs);
}

internal sealed record PdokDocument
{
    [JsonPropertyName("nummeraanduiding_id")] public string? NummeraanduidingId { get; init; }
    [JsonPropertyName("adresseerbaarobject_id")] public string? AdresseerbaarobjectId { get; init; }
    [JsonPropertyName("weergavenaam")] public string? Weergavenaam { get; init; }
    [JsonPropertyName("straatnaam")] public string? Straatnaam { get; init; }
    [JsonPropertyName("huisnummer")] public int? Huisnummer { get; init; }
    [JsonPropertyName("huisletter")] public string? Huisletter { get; init; }
    [JsonPropertyName("huisnummertoevoeging")] public string? Huisnummertoevoeging { get; init; }
    [JsonPropertyName("postcode")] public string? Postcode { get; init; }
    [JsonPropertyName("woonplaatsnaam")] public string? Woonplaatsnaam { get; init; }
    [JsonPropertyName("gemeentenaam")] public string? Gemeentenaam { get; init; }
    [JsonPropertyName("gemeentecode")] public string? Gemeentecode { get; init; }
    [JsonPropertyName("provincienaam")] public string? Provincienaam { get; init; }
    [JsonPropertyName("provinciecode")] public string? Provinciecode { get; init; }
    [JsonPropertyName("buurtnaam")] public string? Buurtnaam { get; init; }
    [JsonPropertyName("wijknaam")] public string? Wijknaam { get; init; }
    [JsonPropertyName("centroide_ll")] public string? CentroideLl { get; init; }
}
