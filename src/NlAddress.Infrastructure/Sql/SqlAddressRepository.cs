using System.Data;
using System.Runtime.CompilerServices;
using Dapper;
using Microsoft.Data.SqlClient;
using NlAddress.Core.Addresses;
using NlAddress.Core.Storage;
using Polly;
using Polly.Retry;

namespace NlAddress.Infrastructure.Sql;

public sealed class SqlOptions
{
    /// <summary>
    /// Local: SQL auth against the docker container.
    /// Azure: "Server=tcp:...;Database=...;Authentication=Active Directory Managed Identity;User Id=&lt;uami client id&gt;".
    /// </summary>
    public string ConnectionString { get; set; } = string.Empty;
}

public sealed class SqlConnectionFactory(SqlOptions options)
{
    /// <summary>
    /// Azure SQL error numbers worth retrying: reconfiguration/failover (40613, 40197, 4060, 49918-49920),
    /// resource governance (40501, 10928, 10929), deadlock victim (1205) and transport-level errors.
    /// </summary>
    internal static readonly HashSet<int> TransientErrors =
    [
        -2, 20, 64, 233, 1205, 4060, 4221, 10053, 10054, 10060, 10928, 10929, 11001,
        40143, 40197, 40501, 40540, 40613, 42108, 42109, 49918, 49919, 49920,
    ];

    internal static bool IsTransient(Exception ex) => ex switch
    {
        SqlException sql => sql.Errors.Cast<SqlError>().Any(e => TransientErrors.Contains(e.Number)),
        TimeoutException => true,
        _ => false,
    };

    /// <summary>Exponential backoff with jitter: ~0.5s, 1s, 2s (bounded by the caller's cancellation token).</summary>
    private static readonly ResiliencePipeline Retry = new ResiliencePipelineBuilder()
        .AddRetry(new RetryStrategyOptions
        {
            MaxRetryAttempts = 3,
            BackoffType = DelayBackoffType.Exponential,
            UseJitter = true,
            Delay = TimeSpan.FromMilliseconds(500),
            ShouldHandle = new PredicateBuilder().Handle<Exception>(IsTransient),
        })
        .Build();

    public async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        return await Retry.ExecuteAsync(async token =>
        {
            var connection = new SqlConnection(options.ConnectionString);
            try
            {
                await connection.OpenAsync(token);
                return connection;
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }, ct);
    }

    /// <summary>Opens a connection and runs <paramref name="work"/>, retrying the whole unit on transient errors.
    /// Only use for idempotent work (reads, MERGE upserts, status updates).</summary>
    public async Task<T> RunAsync<T>(Func<SqlConnection, CancellationToken, Task<T>> work, CancellationToken ct)
    {
        return await Retry.ExecuteAsync(async token =>
        {
            await using var connection = new SqlConnection(options.ConnectionString);
            await connection.OpenAsync(token);
            return await work(connection, token);
        }, ct);
    }
}

public sealed class SqlAddressRepository(SqlConnectionFactory db) : IAddressRepository
{
    internal const string AddressColumns = """
        Id, DisplayName, Street, HouseNumber, HouseLetter, HouseNumberAddition, PostalCode, City, Municipality,
        MunicipalityCode, Province, ProvinceCode, Neighbourhood, District, AddressableObjectId,
        CAST(Latitude AS float) AS Latitude, CAST(Longitude AS float) AS Longitude
        """;

    public async Task<UpsertResult> UpsertAsync(IReadOnlyCollection<Address> addresses, CancellationToken ct = default)
    {
        if (addresses.Count == 0) return new UpsertResult(0, 0, 0);

        var tvp = ToTableValuedParameter(addresses);
        // The MERGE is idempotent, so a retry after a deadlock/failover cannot double-apply anything.
        return await db.RunAsync((connection, token) => connection.QuerySingleAsync<UpsertResult>(new CommandDefinition(
            "dbo.usp_UpsertAddresses",
            new { Addresses = tvp.AsTableValuedParameter("dbo.AddressTableType") },
            commandType: CommandType.StoredProcedure,
            commandTimeout: 120,
            cancellationToken: token)), ct);
    }

    public async Task<Address?> GetByIdAsync(string id, CancellationToken ct = default)
    {
        return await db.RunAsync((connection, token) => connection.QuerySingleOrDefaultAsync<Address>(new CommandDefinition(
            $"SELECT {AddressColumns} FROM dbo.Addresses WHERE Id = @id",
            new { id = new DbString { Value = id, IsAnsi = true, Length = 16 } },
            cancellationToken: token)), ct);
    }

    public async IAsyncEnumerable<Address> StreamAllAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await foreach (var a in connection.QueryUnbufferedAsync<Address>(
                           $"SELECT {AddressColumns} FROM dbo.Addresses ORDER BY Id").WithCancellation(ct))
        {
            yield return a;
        }
    }

    public async IAsyncEnumerable<Address> StreamChangedSinceAsync(DateTimeOffset since, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await foreach (var a in connection.QueryUnbufferedAsync<Address>(
                           $"SELECT {AddressColumns} FROM dbo.Addresses WHERE UpdatedAt >= @since ORDER BY Id",
                           new { since = since.UtcDateTime }).WithCancellation(ct))
        {
            yield return a;
        }
    }

    public async Task<long> CountAsync(CancellationToken ct = default)
    {
        return await db.RunAsync((connection, token) => connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COUNT_BIG(*) FROM dbo.Addresses", cancellationToken: token)), ct);
    }

    public async Task<IReadOnlyList<AreaStatistic>> GetStatisticsAsync(CancellationToken ct = default)
    {
        var rows = await db.RunAsync((connection, token) => connection.QueryAsync<AreaStatistic>(new CommandDefinition(
            """
            SELECT Province, Municipality, Addresses,
                   CAST(LastUpdated AS datetimeoffset(3)) AS LastUpdated
            FROM dbo.vw_AreaStatistics
            ORDER BY Addresses DESC
            """, cancellationToken: token)), ct);
        return rows.AsList();
    }

    /// <summary>Runs still "Running" after this long were abandoned (worker killed without a chance to record it).</summary>
    internal static readonly TimeSpan AbandonedAfter = TimeSpan.FromHours(1);

    public async Task<long> StartImportRunAsync(string postcodeArea, CancellationToken ct = default)
    {
        // Not retried: the INSERT is not idempotent. The sweep closes runs whose worker died (timeout/scale-in)
        // without reaching the catch block in AddressImportService.
        await using var connection = await db.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            """
            UPDATE dbo.ImportRuns
            SET Status = 'Failed', CompletedAt = SYSUTCDATETIME(), Error = N'Abandoned: no outcome recorded within the time limit.'
            WHERE Status = 'Running' AND StartedAt < DATEADD(second, -@abandonedAfterSeconds, SYSUTCDATETIME());

            INSERT INTO dbo.ImportRuns (PostcodeArea) OUTPUT INSERTED.Id VALUES (@postcodeArea);
            """,
            new { postcodeArea, abandonedAfterSeconds = (int)AbandonedAfter.TotalSeconds }, cancellationToken: ct));
    }

    public async Task CompleteImportRunAsync(long runId, ImportRun outcome, CancellationToken ct = default)
    {
        await db.RunAsync((connection, token) => connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE dbo.ImportRuns
            SET CompletedAt = SYSUTCDATETIME(), Status = @Status, Fetched = @Fetched, Inserted = @Inserted,
                Updated = @Updated, Unchanged = @Unchanged, Indexed = @Indexed, RawBlobPath = @RawBlobPath, Error = @Error
            WHERE Id = @runId
            """,
            new
            {
                runId, outcome.Status, outcome.Fetched, outcome.Inserted, outcome.Updated, outcome.Unchanged,
                outcome.Indexed, outcome.RawBlobPath, outcome.Error,
            }, cancellationToken: token)), ct);
    }

    public async Task<IReadOnlyList<ImportRun>> GetRecentImportRunsAsync(int count, CancellationToken ct = default)
    {
        var rows = await db.RunAsync((connection, token) => connection.QueryAsync<ImportRun>(new CommandDefinition(
            """
            SELECT TOP (@count) Id, PostcodeArea,
                   CAST(StartedAt AS datetimeoffset(3)) AS StartedAt, CAST(CompletedAt AS datetimeoffset(3)) AS CompletedAt,
                   Status, Fetched, Inserted, Updated, Unchanged, Indexed, RawBlobPath, Error
            FROM dbo.ImportRuns
            ORDER BY StartedAt DESC, Id DESC
            """, new { count = Math.Clamp(count, 1, 100) }, cancellationToken: token)), ct);
        return rows.AsList();
    }

    internal static DataTable ToTableValuedParameter(IEnumerable<Address> addresses)
    {
        var table = new DataTable();
        table.Columns.Add("Id", typeof(string));
        table.Columns.Add("DisplayName", typeof(string));
        table.Columns.Add("Street", typeof(string));
        table.Columns.Add("HouseNumber", typeof(int));
        table.Columns.Add("HouseLetter", typeof(string));
        table.Columns.Add("HouseNumberAddition", typeof(string));
        table.Columns.Add("PostalCode", typeof(string));
        table.Columns.Add("City", typeof(string));
        table.Columns.Add("Municipality", typeof(string));
        table.Columns.Add("MunicipalityCode", typeof(string));
        table.Columns.Add("Province", typeof(string));
        table.Columns.Add("ProvinceCode", typeof(string));
        table.Columns.Add("Neighbourhood", typeof(string));
        table.Columns.Add("District", typeof(string));
        table.Columns.Add("AddressableObjectId", typeof(string));
        table.Columns.Add("Latitude", typeof(decimal));
        table.Columns.Add("Longitude", typeof(decimal));

        foreach (var a in addresses)
        {
            table.Rows.Add(
                a.Id, a.DisplayName, a.Street, a.HouseNumber, (object?)a.HouseLetter ?? DBNull.Value,
                (object?)a.HouseNumberAddition ?? DBNull.Value, a.PostalCode, a.City, a.Municipality,
                (object?)a.MunicipalityCode ?? DBNull.Value, a.Province, (object?)a.ProvinceCode ?? DBNull.Value,
                (object?)a.Neighbourhood ?? DBNull.Value, (object?)a.District ?? DBNull.Value,
                (object?)a.AddressableObjectId ?? DBNull.Value,
                a.Latitude is { } lat ? Math.Round((decimal)lat, 6) : DBNull.Value,
                a.Longitude is { } lon ? Math.Round((decimal)lon, 6) : DBNull.Value);
        }
        return table;
    }
}
