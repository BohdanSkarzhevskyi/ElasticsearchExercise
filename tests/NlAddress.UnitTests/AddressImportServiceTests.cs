using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NlAddress.Core.Addresses;
using NlAddress.Core.Import;
using NlAddress.Core.Pdok;
using NlAddress.Core.Search;
using NlAddress.Core.Storage;
using NlAddress.Tests;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace NlAddress.UnitTests;

public class AddressImportServiceTests
{
    private readonly IAddressSource _source = Substitute.For<IAddressSource>();
    private readonly IRawDataStore _raw = Substitute.For<IRawDataStore>();
    private readonly IAddressRepository _repo = Substitute.For<IAddressRepository>();
    private readonly IAddressIndexer _indexer = Substitute.For<IAddressIndexer>();

    private AddressImportService CreateSut(int batchSize = 1000) => new(
        _source, _raw, _repo, _indexer, Options.Create(new ImportOptions { BatchSize = batchSize }),
        NullLogger<AddressImportService>.Instance);

    public AddressImportServiceTests()
    {
        _repo.StartImportRunAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(42L);
        _raw.SaveAsync(Arg.Any<string>(), Arg.Any<IReadOnlyCollection<Address>>(), Arg.Any<CancellationToken>()).Returns("raw/path");
        _indexer.IsEnabled.Returns(true);
        _repo.UpsertAsync(Arg.Any<IReadOnlyCollection<Address>>(), Arg.Any<CancellationToken>())
            .Returns(ci => new UpsertResult(ci.Arg<IReadOnlyCollection<Address>>().Count, 0, 0));
        _indexer.IndexAsync(Arg.Any<IReadOnlyCollection<Address>>(), Arg.Any<CancellationToken>())
            .Returns(ci => new BulkIndexResult(ci.Arg<IReadOnlyCollection<Address>>().Count, 0, []));
    }

    [Fact]
    public async Task Imports_in_batches_and_records_a_successful_run()
    {
        var utrecht = TestData.Sample.Where(a => a.PostalCodeArea == "3511").ToList();
        _source.GetByPostcodeAreaAsync("3511", Arg.Any<CancellationToken>()).Returns(utrecht.ToAsyncEnumerable());

        var outcome = await CreateSut(batchSize: 2).ImportPostcodeAreaAsync("3511");

        Assert.Equal(utrecht.Count, outcome.Fetched);
        Assert.Equal(utrecht.Count, outcome.Upserted.Inserted);
        Assert.Equal(utrecht.Count, outcome.Indexed);
        await _repo.Received(3).UpsertAsync(Arg.Any<IReadOnlyCollection<Address>>(), Arg.Any<CancellationToken>()); // 5 rows / batch 2
        await _indexer.Received(1).EnsureIndexAsync(Arg.Any<CancellationToken>());
        await _repo.Received(1).CompleteImportRunAsync(42, Arg.Is<ImportRun>(r =>
            r.Status == "Succeeded" && r.Fetched == utrecht.Count && r.RawBlobPath == "raw/path"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Duplicate_source_rows_are_removed()
    {
        var a = TestData.Sample[0];
        _source.GetByPostcodeAreaAsync("3511", Arg.Any<CancellationToken>()).Returns(new[] { a, a, a }.ToAsyncEnumerable());

        var outcome = await CreateSut().ImportPostcodeAreaAsync("3511");

        Assert.Equal(1, outcome.Fetched);
    }

    [Fact]
    public async Task Index_failures_mark_the_run_as_completed_with_errors()
    {
        _source.GetByPostcodeAreaAsync("3511", Arg.Any<CancellationToken>()).Returns(TestData.Sample.Take(2).ToAsyncEnumerable());
        _indexer.IndexAsync(Arg.Any<IReadOnlyCollection<Address>>(), Arg.Any<CancellationToken>())
            .Returns(new BulkIndexResult(1, 1, ["x: mapper_parsing_exception"]));

        await CreateSut().ImportPostcodeAreaAsync("3511");

        await _repo.Received(1).CompleteImportRunAsync(42, Arg.Is<ImportRun>(r => r.Status == "CompletedWithErrors"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Source_failure_is_recorded_and_rethrown_so_the_queue_retries()
    {
        _source.GetByPostcodeAreaAsync("3511", Arg.Any<CancellationToken>()).Returns(Failing());

        await Assert.ThrowsAsync<HttpRequestException>(() => CreateSut().ImportPostcodeAreaAsync("3511"));

        await _repo.Received(1).CompleteImportRunAsync(42, Arg.Is<ImportRun>(r => r.Status == "Failed" && r.Error!.Contains("PDOK down")), Arg.Any<CancellationToken>());
        await _repo.DidNotReceive().UpsertAsync(Arg.Any<IReadOnlyCollection<Address>>(), Arg.Any<CancellationToken>());

        static async IAsyncEnumerable<Address> Failing()
        {
            await Task.Yield();
            throw new HttpRequestException("PDOK down");
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }
    }

    [Fact]
    public async Task Skips_index_setup_when_elasticsearch_is_disabled()
    {
        _indexer.IsEnabled.Returns(false);
        _source.GetByPostcodeAreaAsync("3511", Arg.Any<CancellationToken>()).Returns(TestData.Sample.Take(1).ToAsyncEnumerable());

        await CreateSut().ImportPostcodeAreaAsync("3511");

        await _indexer.DidNotReceive().EnsureIndexAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Cancellation_is_recorded_so_the_run_does_not_stay_running()
    {
        using var cts = new CancellationTokenSource();
        _source.GetByPostcodeAreaAsync("3511", Arg.Any<CancellationToken>()).Returns(CancelledSource(cts));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateSut().ImportPostcodeAreaAsync("3511", cts.Token));

        await _repo.Received(1).CompleteImportRunAsync(42, Arg.Is<ImportRun>(r => r.Status == ImportRunStatus.Cancelled), CancellationToken.None);

        static async IAsyncEnumerable<Address> CancelledSource(CancellationTokenSource cts)
        {
            await Task.Yield();
            await cts.CancelAsync();
            cts.Token.ThrowIfCancellationRequested();
            yield break;
        }
    }

    [Fact]
    public async Task Transient_index_failures_fail_the_run_so_the_queue_retries()
    {
        _source.GetByPostcodeAreaAsync("3511", Arg.Any<CancellationToken>()).Returns(TestData.Sample.Take(2).ToAsyncEnumerable());
        _indexer.IndexAsync(Arg.Any<IReadOnlyCollection<Address>>(), Arg.Any<CancellationToken>())
            .Returns(new BulkIndexResult(1, 1, ["x: 429 es_rejected_execution_exception"], TransientFailures: 1));

        await Assert.ThrowsAsync<TransientIndexingException>(() => CreateSut().ImportPostcodeAreaAsync("3511"));

        await _repo.Received(1).UpsertAsync(Arg.Any<IReadOnlyCollection<Address>>(), Arg.Any<CancellationToken>());
        await _repo.Received(1).CompleteImportRunAsync(42, Arg.Is<ImportRun>(r => r.Status == ImportRunStatus.Failed), CancellationToken.None);
    }

    [Fact]
    public async Task A_failure_to_record_the_outcome_does_not_hide_the_original_error()
    {
        _source.GetByPostcodeAreaAsync("3511", Arg.Any<CancellationToken>()).Returns(TestData.Sample.Take(1).ToAsyncEnumerable());
        _repo.UpsertAsync(Arg.Any<IReadOnlyCollection<Address>>(), Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException("sql down"));
        _repo.CompleteImportRunAsync(Arg.Any<long>(), Arg.Any<ImportRun>(), Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException("still down"));

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => CreateSut().ImportPostcodeAreaAsync("3511"));
        Assert.Equal("sql down", ex.Message);
    }

    [Theory]
    [InlineData("351")]
    [InlineData("3511*")]
    [InlineData("abcd")]
    public async Task Rejects_invalid_postcode_areas(string area) =>
        await Assert.ThrowsAsync<ArgumentException>(() => CreateSut().ImportPostcodeAreaAsync(area));
}
