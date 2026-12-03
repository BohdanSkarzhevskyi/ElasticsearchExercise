using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using NlAddress.Core.Pdok;

namespace NlAddress.UnitTests;

public class PdokClientTests
{
    private const string PageJson = """
        {"response":{"numFound":3,"start":0,"docs":[
          {"nummeraanduiding_id":"0344200000139403","adresseerbaarobject_id":"0344010000050660",
           "weergavenaam":"3e Buurkerksteeg 1, 3511KZ Utrecht","straatnaam":"3e Buurkerksteeg","huisnummer":1,
           "postcode":"3511KZ","woonplaatsnaam":"Utrecht","gemeentenaam":"Utrecht","gemeentecode":"0344",
           "provincienaam":"Utrecht","provinciecode":"PV26","buurtnaam":"Mariaplaats","wijknaam":"Binnenstad",
           "centroide_ll":"POINT(5.11852312 52.0904487)"},
          {"nummeraanduiding_id":"0344200000191738","straatnaam":"Lange Nieuwstraat","huisnummer":12,"huisletter":"C",
           "huisnummertoevoeging":"bis","postcode":"3512PH","woonplaatsnaam":"Utrecht","gemeentenaam":"Utrecht",
           "provincienaam":"Utrecht"},
          {"nummeraanduiding_id":null,"straatnaam":"Broken","huisnummer":1,"postcode":"3511AA"}
        ]}}
        """;

    [Fact]
    public async Task Maps_documents_and_skips_incomplete_ones()
    {
        var handler = new StubHandler(_ => PageJson);
        var client = new PdokLocatieserverClient(new HttpClient(handler) { BaseAddress = new Uri("https://pdok.test/") },
            NullLogger<PdokLocatieserverClient>.Instance);

        var result = await client.GetByPostcodeAreaAsync("3511").ToListAsync();

        Assert.Equal(2, result.Count);
        var first = result[0];
        Assert.Equal("0344200000139403", first.Id);
        Assert.Equal("3e Buurkerksteeg 1, 3511KZ Utrecht", first.DisplayName);
        Assert.Equal("3511", first.PostalCodeArea);
        Assert.Equal(52.0904487, first.Latitude!.Value, 6);
        Assert.Equal(5.11852312, first.Longitude!.Value, 6);

        var second = result[1];
        Assert.Equal("C", second.HouseLetter);
        Assert.Equal("bis", second.HouseNumberAddition);
        Assert.Equal("Lange Nieuwstraat 12, 3512PH Utrecht", second.DisplayName); // synthesized when weergavenaam is missing
        Assert.Null(second.Latitude);
    }

    [Fact]
    public async Task Pages_until_numFound_is_reached()
    {
        var starts = new List<string>();
        var handler = new StubHandler(req =>
        {
            var query = System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query);
            starts.Add(query["start"]!);
            Assert.Contains("postcode:1012*", query.GetValues("fq")!);
            return """{"response":{"numFound":250,"start":0,"docs":[]}}""";
        });
        var client = new PdokLocatieserverClient(new HttpClient(handler) { BaseAddress = new Uri("https://pdok.test/") },
            NullLogger<PdokLocatieserverClient>.Instance);

        await client.GetByPostcodeAreaAsync("1012").ToListAsync();

        Assert.Equal(["0", "100", "200"], starts);
    }

    [Fact]
    public async Task Rejects_invalid_postcode_area()
    {
        var client = new PdokLocatieserverClient(new HttpClient(new StubHandler(_ => "{}")), NullLogger<PdokLocatieserverClient>.Instance);
        await Assert.ThrowsAsync<ArgumentException>(async () => await client.GetByPostcodeAreaAsync("12*").ToListAsync());
    }

    [Theory]
    [InlineData("POINT(5.1 52.2)", 52.2, 5.1)]
    [InlineData("POINT( 4.89 52.37 )", 52.37, 4.89)]
    public void ParsePoint_reads_wkt_lon_lat(string wkt, double lat, double lon)
    {
        var (pLat, pLon) = PdokLocatieserverClient.ParsePoint(wkt);
        Assert.Equal(lat, pLat);
        Assert.Equal(lon, pLon);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("POINT()")]
    [InlineData("LINESTRING(1 2, 3 4)")]
    public void ParsePoint_returns_null_for_unsupported_input(string? wkt) =>
        Assert.Equal((null, null), PdokLocatieserverClient.ParsePoint(wkt));

    private sealed class StubHandler(Func<HttpRequestMessage, string> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respond(request), Encoding.UTF8, "application/json"),
            });
    }
}
