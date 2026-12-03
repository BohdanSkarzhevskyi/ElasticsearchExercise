using NlAddress.Core.Addresses;

namespace NlAddress.Tests;

/// <summary>Small, realistic BAG sample shared by unit and integration tests.</summary>
public static class TestData
{
    public static Address Make(string id, string street, int number, string postcode, string city, string municipality,
        string province, double lat, double lon, string? letter = null, string? addition = null, string? neighbourhood = null) => new()
    {
        Id = id,
        DisplayName = $"{street} {number}{letter}{(addition is null ? "" : "-" + addition)}, {postcode} {city}",
        Street = street,
        HouseNumber = number,
        HouseLetter = letter,
        HouseNumberAddition = addition,
        PostalCode = postcode,
        City = city,
        Municipality = municipality,
        MunicipalityCode = municipality == "Utrecht" ? "0344" : "0363",
        Province = province,
        ProvinceCode = province == "Utrecht" ? "PV26" : "PV27",
        Neighbourhood = neighbourhood,
        District = null,
        AddressableObjectId = "0" + id[1..],
        Latitude = lat,
        Longitude = lon,
    };

    public static IReadOnlyList<Address> Sample { get; } =
    [
        Make("0344200000139403", "3e Buurkerksteeg", 1, "3511KZ", "Utrecht", "Utrecht", "Utrecht", 52.0904487, 5.11852312, neighbourhood: "Lange Elisabethstraat, Mariaplaats en omgeving"),
        Make("0344200000044928", "Achter Clarenburg", 1, "3511JH", "Utrecht", "Utrecht", "Utrecht", 52.0908, 5.1162),
        Make("0344200000100001", "Lange Elisabethstraat", 10, "3511JK", "Utrecht", "Utrecht", "Utrecht", 52.0907, 5.1189),
        Make("0344200000100002", "Lange Elisabethstraat", 12, "3511JK", "Utrecht", "Utrecht", "Utrecht", 52.0908, 5.1190, letter: "A"),
        Make("0344200000100003", "Oudegracht", 158, "3511AZ", "Utrecht", "Utrecht", "Utrecht", 52.0898, 5.1205),
        Make("0344200000100004", "Domplein", 9, "3512JC", "Utrecht", "Utrecht", "Utrecht", 52.0907, 5.1214),
        Make("0363200000100001", "Damrak", 1, "1012LG", "Amsterdam", "Amsterdam", "Noord-Holland", 52.3765, 4.8970),
        Make("0363200000100002", "Damrak", 70, "1012LM", "Amsterdam", "Amsterdam", "Noord-Holland", 52.3742, 4.8951),
        Make("0363200000100003", "Prinsengracht", 263, "1016GV", "Amsterdam", "Amsterdam", "Noord-Holland", 52.3752, 4.8840, addition: "H"),
        Make("0363200000100004", "Keizersgracht", 123, "1015CJ", "Amsterdam", "Amsterdam", "Noord-Holland", 52.3779, 4.8878),
    ];
}
