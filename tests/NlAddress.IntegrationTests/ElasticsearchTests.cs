using Elastic.Clients.Elasticsearch;
using Elastic.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NlAddress.Core.Search;
using NlAddress.Infrastructure;
using NlAddress.Infrastructure.Elasticsearch;
using NlAddress.Tests;

namespace NlAddress.IntegrationTests;

[Collection(InfrastructureCollection.Name)]
public sealed class ElasticsearchTests(InfrastructureFixture fixture) : IAsyncLifetime
{
    private readonly ElasticsearchOptions _options = fixture.ElasticOptions();
    private ElasticsearchClient _client = null!;
    private ElasticAddressIndexer _indexer = null!;
    private ElasticAddressSearchService _search = null!;

    public async Task InitializeAsync()
    {
        _client = DependencyInjection.CreateElasticClient(_options);
        _indexer = new ElasticAddressIndexer(_client, Options.Create(_options), TimeProvider.System, NullLogger<ElasticAddressIndexer>.Instance);
        _search = new ElasticAddressSearchService(_client, Options.Create(_options));

        await _indexer.EnsureIndexAsync();
        var result = await _indexer.IndexAsync(TestData.Sample);
        Assert.Equal(TestData.Sample.Count, result.Indexed);
        Assert.Equal(0, result.Failed);
        await _client.Indices.RefreshAsync(_options.IndexAlias);
    }

    public Task DisposeAsync() => _client.Indices.DeleteAsync($"{_options.IndexAlias}-*");

    [Fact]
    public async Task EnsureIndex_is_idempotent_and_creates_a_versioned_index_behind_the_alias()
    {
        await _indexer.EnsureIndexAsync();

        var alias = await _client.Indices.GetAliasAsync(new Elastic.Clients.Elasticsearch.IndexManagement.GetAliasRequest(name: _options.IndexAlias));
        var index = Assert.Single(alias.Aliases!);
        Assert.StartsWith(_options.IndexAlias + "-", index.Key);
    }

    [Fact]
    public async Task Finds_by_street_prefix_search_as_you_type()
    {
        var result = await _search.SearchAsync(new AddressSearchQuery { Text = "lange elisa" });

        Assert.Equal(2, result.Total);
        Assert.All(result.Hits, h => Assert.Equal("Lange Elisabethstraat", h.Address.Street));
        Assert.Contains("<mark>", result.Hits[0].HighlightedDisplayName);
    }

    [Fact]
    public async Task Tolerates_typos_with_fuzziness()
    {
        var result = await _search.SearchAsync(new AddressSearchQuery { Text = "prinsengrcht amsterdam" });

        Assert.Equal("Prinsengracht", Assert.Single(result.Hits).Address.Street);
    }

    [Fact]
    public async Task House_number_ranks_the_exact_address_first()
    {
        var result = await _search.SearchAsync(new AddressSearchQuery { Text = "damrak 70" });

        Assert.Equal(70, result.Hits[0].Address.HouseNumber);
    }

    [Theory]
    [InlineData("3511", 5)]
    [InlineData("3511 jk", 2)]
    [InlineData("1012LG", 1)]
    public async Task Postcode_input_matches_by_normalized_prefix(string text, int expected)
    {
        var result = await _search.SearchAsync(new AddressSearchQuery { Text = text });
        Assert.Equal(expected, result.Total);
    }

    [Fact]
    public async Task Returns_facets_and_applies_filters()
    {
        var all = await _search.SearchAsync(new AddressSearchQuery());
        Assert.Equal(TestData.Sample.Count, all.Total);
        Assert.Contains(all.Facets["province"], b => b is { Value: "Noord-Holland", Count: 4 });
        Assert.Contains(all.Facets["province"], b => b is { Value: "Utrecht", Count: 6 });

        var filtered = await _search.SearchAsync(new AddressSearchQuery { Province = "Noord-Holland" });
        Assert.Equal(4, filtered.Total);
        Assert.All(filtered.Hits, h => Assert.Equal("Amsterdam", h.Address.City));
    }

    [Fact]
    public async Task Suggest_returns_highlighted_completions()
    {
        var suggestions = await _search.SuggestAsync("keizersg");

        var s = Assert.Single(suggestions);
        Assert.Equal("0363200000100004", s.Id);
        Assert.Contains("<mark>", s.Highlighted);
    }

    [Fact]
    public async Task Nearby_returns_addresses_sorted_by_distance()
    {
        // Dom tower, Utrecht
        var result = await _search.NearbyAsync(new NearbyQuery(52.0907, 5.1214, RadiusMeters: 500));

        Assert.Equal("Domplein", result.Hits[0].Address.Street);
        Assert.True(result.Hits.Select(h => h.DistanceMeters!.Value).SequenceEqual(result.Hits.Select(h => h.DistanceMeters!.Value).Order()));
        Assert.DoesNotContain(result.Hits, h => h.Address.City == "Amsterdam");
    }

    [Fact]
    public async Task Rebuild_swaps_the_alias_atomically_and_removes_the_old_index()
    {
        var before = (await _client.Indices.GetAliasAsync(new Elastic.Clients.Elasticsearch.IndexManagement.GetAliasRequest(name: _options.IndexAlias))).Aliases!.Keys.Single();

        var result = await _indexer.RebuildAsync(TestData.Sample.Take(3).ToAsyncEnumerable());

        Assert.Equal(3, result.Documents);
        Assert.Equal(before, result.PreviousIndex);
        var after = (await _client.Indices.GetAliasAsync(new Elastic.Clients.Elasticsearch.IndexManagement.GetAliasRequest(name: _options.IndexAlias))).Aliases!.Keys.Single();
        Assert.Equal(result.NewIndex, after);
        Assert.False((await _client.Indices.ExistsAsync(before)).Exists);

        var search = await _search.SearchAsync(new AddressSearchQuery());
        Assert.Equal(3, search.Total);
    }

    private async Task<IReadOnlyList<string>> IndicesBehindAliasAsync() =>
        (await _client.Indices.GetAliasAsync(new Elastic.Clients.Elasticsearch.IndexManagement.GetAliasRequest(name: _options.IndexAlias))).Aliases!.Keys.ToList();

    private async Task<IReadOnlyList<string>> AllVersionedIndicesAsync()
    {
        var response = await _client.Transport.RequestAsync<Elastic.Transport.StringResponse>(
            Elastic.Transport.HttpMethod.GET, $"/_cat/indices/{_options.IndexAlias}-*?format=json&h=index");
        return System.Text.Json.Nodes.JsonNode.Parse(response.Body)!.AsArray().Select(n => n!["index"]!.GetValue<string>()).ToList();
    }

    [Fact]
    public async Task Failed_rebuild_deletes_its_partial_index_and_keeps_serving_the_old_one()
    {
        var before = await IndicesBehindAliasAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => _indexer.RebuildAsync(FailingSource()));

        Assert.Equal(before, await IndicesBehindAliasAsync());
        Assert.Equal(before, await AllVersionedIndicesAsync()); // no orphan left behind
        Assert.Equal(TestData.Sample.Count, (await _search.SearchAsync(new AddressSearchQuery())).Total);
        Assert.False((await _client.Indices.ExistsAsync(_options.IndexAlias + "_rebuild_lock")).Exists); // lock released

        static async IAsyncEnumerable<NlAddress.Core.Addresses.Address> FailingSource()
        {
            yield return TestData.Sample[0];
            await Task.Yield();
            throw new InvalidOperationException("SQL stream broke");
        }
    }

    [Fact]
    public async Task Only_one_rebuild_runs_at_a_time()
    {
        await _client.Indices.CreateAsync(_options.IndexAlias + "_rebuild_lock");
        try
        {
            await Assert.ThrowsAsync<RebuildInProgressException>(() => _indexer.RebuildAsync(TestData.Sample.ToAsyncEnumerable()));
        }
        finally
        {
            await _client.Indices.DeleteAsync(_options.IndexAlias + "_rebuild_lock");
        }
    }

    [Fact]
    public async Task Rebuild_removes_orphans_and_catches_up_rows_changed_during_the_load()
    {
        var orphan = $"{_options.IndexAlias}-20000101000000000";
        await _client.Indices.CreateAsync(orphan);
        var lateWrite = TestData.Sample[^1] with { Id = "0000000000000999", Street = "Laatstestraat", DisplayName = "Laatstestraat 1, Utrecht" };

        var result = await _indexer.RebuildAsync(
            TestData.Sample.ToAsyncEnumerable(),
            changedSince: _ => new[] { lateWrite }.ToAsyncEnumerable());
        await _client.Indices.RefreshAsync(_options.IndexAlias);

        Assert.Equal(1, result.CaughtUp);
        Assert.False((await _client.Indices.ExistsAsync(orphan)).Exists);
        Assert.Equal([result.NewIndex], await AllVersionedIndicesAsync());
        Assert.Single((await _search.SearchAsync(new AddressSearchQuery { Text = "laatstestraat" })).Hits);
    }

    [Fact]
    public async Task Concurrent_ensure_index_calls_leave_exactly_one_index()
    {
        var options = fixture.ElasticOptions();
        var indexer = new ElasticAddressIndexer(_client, Options.Create(options), TimeProvider.System, NullLogger<ElasticAddressIndexer>.Instance);

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => indexer.EnsureIndexAsync()));

        var response = await _client.Transport.RequestAsync<Elastic.Transport.StringResponse>(
            Elastic.Transport.HttpMethod.GET, $"/_cat/indices/{options.IndexAlias}-*?format=json&h=index");
        Assert.Single(System.Text.Json.Nodes.JsonNode.Parse(response.Body)!.AsArray());
        await _client.Indices.DeleteAsync($"{options.IndexAlias}-*");
    }
}
