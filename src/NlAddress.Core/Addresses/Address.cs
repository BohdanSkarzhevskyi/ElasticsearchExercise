namespace NlAddress.Core.Addresses;

/// <summary>
/// A Dutch address as registered in the BAG (Basisregistratie Adressen en Gebouwen).
/// <see cref="Id"/> is the BAG "nummeraanduiding" identifier, which is stable across imports.
/// </summary>
public sealed record Address
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string Street { get; init; }
    public required int HouseNumber { get; init; }
    public string? HouseLetter { get; init; }
    public string? HouseNumberAddition { get; init; }
    public required string PostalCode { get; init; }
    public required string City { get; init; }
    public required string Municipality { get; init; }
    public string? MunicipalityCode { get; init; }
    public required string Province { get; init; }
    public string? ProvinceCode { get; init; }
    public string? Neighbourhood { get; init; }
    public string? District { get; init; }
    public string? AddressableObjectId { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }

    /// <summary>First four digits of the postal code ("PC4" area), e.g. 3511.</summary>
    public string PostalCodeArea => PostalCode.Length >= 4 ? PostalCode[..4] : PostalCode;
}
