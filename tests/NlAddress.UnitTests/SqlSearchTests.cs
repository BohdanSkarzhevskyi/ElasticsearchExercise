using NlAddress.Core.Search;
using NlAddress.Infrastructure.Sql;
using NlAddress.Tests;

namespace NlAddress.UnitTests;

public class SqlSearchTests
{
    [Fact]
    public void Text_tokens_are_and_matched_and_parameterized()
    {
        var (where, p) = SqlAddressSearchService.BuildWhere(new AddressSearchQuery { Text = "damrak, 70" });

        Assert.Equal("WHERE DisplayName LIKE @t0 ESCAPE '\\' AND DisplayName LIKE @t1 ESCAPE '\\'", where);
        Assert.Equal("%damrak%", p.Get<string>("t0"));
        Assert.Equal("%70%", p.Get<string>("t1"));
    }

    [Fact]
    public void Postcode_text_becomes_a_prefix_match()
    {
        var (where, p) = SqlAddressSearchService.BuildWhere(new AddressSearchQuery { Text = "3511 k" });

        Assert.Equal("WHERE PostalCode LIKE @postcodePrefix", where);
        Assert.Equal("3511K%", p.Get<string>("postcodePrefix"));
    }

    [Fact]
    public void Filters_are_combined()
    {
        var (where, _) = SqlAddressSearchService.BuildWhere(new AddressSearchQuery { Province = "Utrecht", City = "Utrecht", PostalCode = "3511kz" });
        Assert.Equal("WHERE Province = @province AND City = @city AND PostalCode = @postalCode", where);
    }

    [Theory]
    [InlineData("100%", "100\\%")]
    [InlineData("a_b", "a\\_b")]
    [InlineData("[x]", "\\[x]")]
    public void Like_wildcards_are_escaped(string input, string expected) =>
        Assert.Equal(expected, SqlAddressSearchService.EscapeLike(input));

    [Fact]
    public void Table_valued_parameter_maps_nullable_columns_to_dbnull()
    {
        var table = SqlAddressRepository.ToTableValuedParameter(TestData.Sample);

        Assert.Equal(TestData.Sample.Count, table.Rows.Count);
        Assert.Equal(17, table.Columns.Count);
        Assert.Equal(DBNull.Value, table.Rows[0]["HouseLetter"]);
        Assert.Equal("A", table.Rows[3]["HouseLetter"]);
        Assert.Equal(52.090449m, table.Rows[0]["Latitude"]);
    }
}
