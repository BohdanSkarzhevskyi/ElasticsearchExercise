using NlAddress.Core.Addresses;

namespace NlAddress.UnitTests;

public class PostalCodeTests
{
    [Theory]
    [InlineData("3511KZ", "3511KZ")]
    [InlineData("3511 kz", "3511KZ")]
    [InlineData("  1012lg ", "1012LG")]
    public void TryNormalize_accepts_common_notations(string input, string expected)
    {
        Assert.True(PostalCode.TryNormalize(input, out var normalized));
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0123AB")] // Dutch postcodes never start with 0
    [InlineData("3511")]
    [InlineData("3511 K")]
    [InlineData("35111AB")]
    public void TryNormalize_rejects_invalid_input(string? input) =>
        Assert.False(PostalCode.TryNormalize(input, out _));

    [Theory]
    [InlineData("3511", true)]
    [InlineData("1011", true)]
    [InlineData("0999", false)]
    [InlineData("351", false)]
    [InlineData("3511A", false)]
    public void IsArea_validates_pc4(string input, bool expected) => Assert.Equal(expected, PostalCode.IsArea(input));
}
