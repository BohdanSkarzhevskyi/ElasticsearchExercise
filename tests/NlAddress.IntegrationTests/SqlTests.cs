using NlAddress.Core.Addresses;
using NlAddress.Core.Search;
using NlAddress.Core.Storage;
using NlAddress.Infrastructure.Sql;
using NlAddress.Tests;

namespace NlAddress.IntegrationTests;

[Collection(InfrastructureCollection.Name)]
public sealed class SqlTests(InfrastructureFixture fixture)
{
    private SqlConnectionFactory Db => new(new SqlOptions { ConnectionString = fixture.SqlConnectionString });

    /// <summary>Gives each test its own id space in the shared database.</summary>
    private static IReadOnlyList<Address> Isolated(string prefix) =>
        TestData.Sample.Select(a => a with { Id = prefix + a.Id[prefix.Length..] }).ToList();

    [Fact]
    public async Task Upsert_inserts_then_detects_unchanged_and_updated_rows()
    {
        var repo = new SqlAddressRepository(Db);
        var data = Isolated("91");

        var first = await repo.UpsertAsync(data);
        Assert.Equal(new UpsertResult(data.Count, 0, 0), first);

        var second = await repo.UpsertAsync(data);
        Assert.Equal(new UpsertResult(0, 0, data.Count), second);

        var changed = data.Select((a, i) => i == 0 ? a with { Neighbourhood = "Changed", HouseLetter = "Z" } : a).ToList();
        var third = await repo.UpsertAsync(changed);
        Assert.Equal(new UpsertResult(0, 1, data.Count - 1), third);

        var reloaded = await repo.GetByIdAsync(data[0].Id);
        Assert.NotNull(reloaded);
        Assert.Equal("Changed", reloaded.Neighbourhood);
        Assert.Equal("Z", reloaded.HouseLetter);
        Assert.Equal(data[0].Latitude!.Value, reloaded.Latitude!.Value, 5);
    }

    [Fact]
    public async Task Import_runs_are_tracked()
    {
        var repo = new SqlAddressRepository(Db);

        var id = await repo.StartImportRunAsync("3511");
        await repo.CompleteImportRunAsync(id, new ImportRun { PostcodeArea = "3511", Status = "Succeeded", Fetched = 10, Inserted = 7, Unchanged = 3, RawBlobPath = "raw/x" });

        var run = Assert.Single(await repo.GetRecentImportRunsAsync(100), r => r.Id == id);
        Assert.Equal("Succeeded", run.Status);
        Assert.Equal(7, run.Inserted);
        Assert.NotNull(run.CompletedAt);
    }

    [Fact]
    public async Task Streams_all_rows_and_reports_statistics()
    {
        var repo = new SqlAddressRepository(Db);
        await repo.UpsertAsync(Isolated("92"));

        var streamed = await repo.StreamAllAsync().Where(a => a.Id.StartsWith("92")).ToListAsync();
        Assert.Equal(TestData.Sample.Count, streamed.Count);

        var stats = await repo.GetStatisticsAsync();
        Assert.Contains(stats, s => s.Municipality == "Amsterdam" && s.Addresses >= 4);
    }

    [Fact]
    public async Task Sql_fallback_search_supports_text_postcode_and_nearby()
    {
        var repo = new SqlAddressRepository(Db);
        await repo.UpsertAsync(Isolated("93"));
        var search = new SqlAddressSearchService(Db);

        var text = await search.SearchAsync(new AddressSearchQuery { Text = "keizersgracht 123" });
        Assert.Contains(text.Hits, h => h.Address.Id.StartsWith("93") && h.Address.Street == "Keizersgracht");
        Assert.Contains(text.Facets["municipality"], b => b.Value == "Amsterdam");

        var postcode = await search.SearchAsync(new AddressSearchQuery { Text = "3511 jk" });
        Assert.All(postcode.Hits, h => Assert.Equal("3511JK", h.Address.PostalCode));

        var nearby = await search.NearbyAsync(new NearbyQuery(52.0907, 5.1214, 300));
        Assert.NotEmpty(nearby.Hits);
        Assert.Equal("Domplein", nearby.Hits[0].Address.Street);
        Assert.All(nearby.Hits, h => Assert.InRange(h.DistanceMeters!.Value, 0, 300));
    }

    [Fact]
    public async Task Search_returns_total_and_facets_from_one_grouping_sets_pass()
    {
        var repo = new SqlAddressRepository(Db);
        await repo.UpsertAsync(Isolated("94"));
        var search = new SqlAddressSearchService(Db);

        var result = await search.SearchAsync(new AddressSearchQuery { Text = "oudegracht", PageSize = 1 });

        Assert.True(result.Total >= 1);
        Assert.Single(result.Hits);
        Assert.Equal(result.Total, result.Facets["province"].Sum(b => b.Count));
        Assert.Equal(result.Total, result.Facets["city"].Sum(b => b.Count));
    }

    [Fact]
    public async Task Streams_only_rows_changed_since_a_point_in_time()
    {
        var repo = new SqlAddressRepository(Db);
        var data = Isolated("95");
        await repo.UpsertAsync(data);
        await Task.Delay(50);
        var since = await ServerNowAsync();
        await repo.UpsertAsync([data[0] with { Neighbourhood = "Changed after" }]);

        var changed = await repo.StreamChangedSinceAsync(since).Where(a => a.Id.StartsWith("95")).ToListAsync();

        Assert.Equal(data[0].Id, Assert.Single(changed).Id);
    }

    [Fact]
    public async Task Cancelled_status_is_allowed_and_abandoned_runs_are_closed()
    {
        var repo = new SqlAddressRepository(Db);
        var cancelled = await repo.StartImportRunAsync("3511");
        await repo.CompleteImportRunAsync(cancelled, new ImportRun { PostcodeArea = "3511", Status = ImportRunStatus.Cancelled, Error = "timeout" });

        await using (var connection = await Db.OpenAsync(CancellationToken.None))
        {
            await Dapper.SqlMapper.ExecuteAsync(connection,
                "INSERT INTO dbo.ImportRuns (PostcodeArea, StartedAt) VALUES ('9999', DATEADD(hour, -3, SYSUTCDATETIME()))");
        }

        await repo.StartImportRunAsync("3512"); // sweeps runs stuck in Running

        var runs = await repo.GetRecentImportRunsAsync(100);
        Assert.Equal(ImportRunStatus.Cancelled, Assert.Single(runs, r => r.Id == cancelled).Status);
        Assert.DoesNotContain(runs, r => r.PostcodeArea == "9999" && r.Status == ImportRunStatus.Running);
    }

    private async Task<DateTimeOffset> ServerNowAsync()
    {
        await using var connection = await Db.OpenAsync(CancellationToken.None);
        var now = await Dapper.SqlMapper.ExecuteScalarAsync<DateTime>(connection, "SELECT SYSUTCDATETIME()");
        return new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc));
    }
}
