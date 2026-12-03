using Microsoft.Data.SqlClient;
using NlAddress.DbMigrator;
using NlAddress.Infrastructure.Elasticsearch;
using Testcontainers.Elasticsearch;
using Testcontainers.MsSql;

namespace NlAddress.IntegrationTests;

/// <summary>Starts real Elasticsearch and SQL Server containers once per test run and applies the DbUp migrations.</summary>
public sealed class InfrastructureFixture : IAsyncLifetime
{
    /// <summary>Pinned (same tag as docker-compose.yml) so CI does not change under us.</summary>
    public const string SqlServerImage = "mcr.microsoft.com/mssql/server:2022-CU28-ubuntu-22.04";

    private readonly ElasticsearchContainer _elastic = new ElasticsearchBuilder("docker.elastic.co/elasticsearch/elasticsearch:9.5.3")
        .WithEnvironment("ES_JAVA_OPTS", "-Xms512m -Xmx512m")
        .Build();

    private readonly MsSqlContainer _sql = new MsSqlBuilder(SqlServerImage)
        .Build();

    public string SqlConnectionString { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_elastic.StartAsync(), _sql.StartAsync());

        SqlConnectionString = new SqlConnectionStringBuilder(_sql.GetConnectionString())
        {
            InitialCatalog = "NlAddress",
            TrustServerCertificate = true,
        }.ConnectionString;

        if (!DatabaseMigrator.Run(SqlConnectionString, ensureDatabase: true))
            throw new InvalidOperationException("Database migrations failed.");
    }

    /// <summary>Options pointing at the container, with a unique alias so test classes don't interfere.</summary>
    public ElasticsearchOptions ElasticOptions(string? alias = null)
    {
        var uri = new Uri(_elastic.GetConnectionString());
        var credentials = uri.UserInfo.Split(':', 2);
        return new ElasticsearchOptions
        {
            Uri = new UriBuilder(uri) { UserName = "", Password = "" }.Uri.ToString(),
            Username = Uri.UnescapeDataString(credentials[0]),
            Password = Uri.UnescapeDataString(credentials[1]),
            DisableCertificateValidation = true,
            IndexAlias = alias ?? $"addresses-test-{Guid.NewGuid():N}"[..30],
        };
    }

    public async Task DisposeAsync()
    {
        await _elastic.DisposeAsync();
        await _sql.DisposeAsync();
    }
}

[CollectionDefinition(Name)]
public sealed class InfrastructureCollection : ICollectionFixture<InfrastructureFixture>
{
    public const string Name = "infrastructure";
}
