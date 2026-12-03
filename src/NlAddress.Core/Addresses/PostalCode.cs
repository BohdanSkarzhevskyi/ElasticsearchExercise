using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace NlAddress.Core.Addresses;

/// <summary>Helpers for Dutch postal codes ("1234 AB").</summary>
public static partial class PostalCode
{
    [GeneratedRegex(@"^\s*([1-9][0-9]{3})\s*([A-Za-z]{2})\s*$")]
    private static partial Regex FullPostalCodeRegex();

    [GeneratedRegex(@"^[1-9][0-9]{3}$")]
    private static partial Regex AreaRegex();

    /// <summary>Normalizes "1234 ab" / " 1234AB " to "1234AB". Returns false for anything else.</summary>
    public static bool TryNormalize(string? input, [NotNullWhen(true)] out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(input)) return false;

        var match = FullPostalCodeRegex().Match(input);
        if (!match.Success) return false;

        normalized = match.Groups[1].Value + match.Groups[2].Value.ToUpperInvariant();
        return true;
    }

    /// <summary>True for a 4-digit postal code area ("PC4"), e.g. "3511".</summary>
    public static bool IsArea(string? input) => input is not null && AreaRegex().IsMatch(input);
}
