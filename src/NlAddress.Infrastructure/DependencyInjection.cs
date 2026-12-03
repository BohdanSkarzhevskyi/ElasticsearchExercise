using System.Runtime.CompilerServices;
using Azure.Core;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Queues;
using Dapper;
using Elastic.Clients.Elasticsearch;
using Elastic.Transport;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using NlAddress.Core;
using NlAddress.Core.Search;
using NlAddress.Core.Storage;
using NlAddress.Infrastructure.Elasticsearch;
using NlAddress.Infrastructure.Sql;
using NlAddress.Infrastructure.Storage;

[assembly: InternalsVisibleTo("NlAddress.UnitTests")]
[assembly: InternalsVisibleTo("NlAddress.IntegrationTests")]

namespace NlAddress.Infrastructure;

public static class DependencyInjection
{
    /// <summary>
    /// Credential for Azure services. In Azure the apps run as a user-assigned managed identity
    /// (AZURE_CLIENT_ID is set in app settings); locally it falls back to `az login` / Visual Studio.
    /// </summary>
    public static TokenCredential CreateAzureCredential() => new DefaultAzureCredential(new DefaultAzureCredentialOptions
    {
        ManagedIdentityClientId = Environment.GetEnvironmentVariable("AZURE_CLIENT_ID"),
    });

    public static IServiceCollection AddNlAddressInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddNlAddressCore(configuration);
        services.AddSingleton(TimeProvider.System);
        SqlMapper.AddTypeHandler(new DateTimeOffsetHandler());

        // --- Azure SQL (system of record) ---
        // Misconfiguration fails at startup (ValidateOnStart), not on the first request.
        services.AddOptions<SqlOptions>()
            .Configure(o => o.ConnectionString = configuration.GetConnectionString("Sql") ?? string.Empty)
            .Validate(o => !string.IsNullOrWhiteSpace(o.ConnectionString), "ConnectionStrings:Sql is required.")
            .Validate(o => IsValidSqlConnectionString(o.ConnectionString), "ConnectionStrings:Sql is not a valid SQL Server connection string.")
            .ValidateOnStart();
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<SqlOptions>>().Value);
        services.AddSingleton<SqlConnectionFactory>();
        services.AddSingleton<IAddressRepository, SqlAddressRepository>();
        services.AddSingleton<SqlAddressSearchService>();

        // --- Elasticsearch (read model) ---
        services.AddOptions<ElasticsearchOptions>()
            .Bind(configuration.GetSection(ElasticsearchOptions.SectionName))
            .Validate(o => !o.IsConfigured || System.Uri.TryCreate(o.Uri, UriKind.Absolute, out _), "Elasticsearch:Uri must be an absolute URL.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.IndexAlias) && o.IndexAlias == o.IndexAlias.ToLowerInvariant(), "Elasticsearch:IndexAlias must be a non-empty lowercase name.")
            .Validate(o => o.NumberOfReplicas >= 0, "Elasticsearch:NumberOfReplicas must be 0 or greater.")
            .ValidateOnStart();
        var es = configuration.GetSection(ElasticsearchOptions.SectionName).Get<ElasticsearchOptions>() ?? new ElasticsearchOptions();
        if (es.IsConfigured)
        {
            services.AddSingleton(_ => CreateElasticClient(es));
            services.AddSingleton<IAddressIndexer, ElasticAddressIndexer>();
            services.AddSingleton<ElasticAddressSearchService>();
        }
        else
        {
            services.AddSingleton<IAddressIndexer, DisabledAddressIndexer>();
        }

        // "Search:Provider" = Elasticsearch | Sql | Auto (default: Elasticsearch when configured).
        var provider = configuration["Search:Provider"] ?? "Auto";
        var useElastic = es.IsConfigured && !provider.Equals("Sql", StringComparison.OrdinalIgnoreCase);
        if (useElastic) services.AddSingleton<IAddressSearchService>(sp => sp.GetRequiredService<ElasticAddressSearchService>());
        else services.AddSingleton<IAddressSearchService>(sp => sp.GetRequiredService<SqlAddressSearchService>());

        // --- Storage: raw landing zone (Blob) + import queue ---
        services.AddOptions<StorageOptions>()
            .Bind(configuration.GetSection(StorageOptions.SectionName))
            .Validate(o => !string.IsNullOrWhiteSpace(o.ConnectionString) || o.BlobServiceUri is null || o.QueueServiceUri is not null,
                "Storage:QueueServiceUri is required when Storage:BlobServiceUri is set.")
            .ValidateOnStart();
        var storage = configuration.GetSection(StorageOptions.SectionName).Get<StorageOptions>() ?? new StorageOptions();
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<StorageOptions>>().Value);
        if (storage.IsConfigured)
        {
            var credential = CreateAzureCredential();
            var queueOptions = new QueueClientOptions { MessageEncoding = QueueMessageEncoding.Base64 }; // what the Functions queue trigger expects
            services.AddSingleton(_ => string.IsNullOrWhiteSpace(storage.ConnectionString)
                ? new BlobServiceClient(storage.BlobServiceUri!, credential)
                : new BlobServiceClient(storage.ConnectionString));
            services.AddSingleton(_ => string.IsNullOrWhiteSpace(storage.ConnectionString)
                ? new QueueServiceClient(storage.QueueServiceUri!, credential, queueOptions)
                : new QueueServiceClient(storage.ConnectionString, queueOptions));
            services.AddSingleton<IRawDataStore, BlobRawDataStore>();
            services.AddSingleton<IImportQueue, StorageImportQueue>();
        }
        else
        {
            services.AddSingleton<IRawDataStore, NullRawDataStore>();
        }

        return services;
    }

    /// <summary>Readiness must answer quickly even when a dependency hangs (SQL Connect Timeout is 60 s).</summary>
    internal static readonly TimeSpan HealthCheckTimeout = TimeSpan.FromSeconds(5);

    public static IHealthChecksBuilder AddNlAddressHealthChecks(this IHealthChecksBuilder builder, IConfiguration configuration)
    {
        builder.AddCheck<SqlHealthCheck>("sql", tags: ["ready"], timeout: HealthCheckTimeout);
        if (configuration.GetSection(ElasticsearchOptions.SectionName).Get<ElasticsearchOptions>()?.IsConfigured == true)
            builder.AddCheck<ElasticsearchHealthCheck>("elasticsearch", tags: ["ready"], timeout: HealthCheckTimeout);
        return builder;
    }

    private static bool IsValidSqlConnectionString(string value)
    {
        try
        {
            _ = new SqlConnectionStringBuilder(value);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static ElasticsearchClient CreateElasticClient(ElasticsearchOptions es)
    {
        var settings = new ElasticsearchClientSettings(new Uri(es.Uri!))
            .DefaultIndex(es.IndexAlias)
            .RequestTimeout(TimeSpan.FromSeconds(30))
            .ThrowExceptions(false);

        if (!string.IsNullOrWhiteSpace(es.ApiKey)) settings = settings.Authentication(new ApiKey(es.ApiKey));
        else if (!string.IsNullOrWhiteSpace(es.Username)) settings = settings.Authentication(new BasicAuthentication(es.Username, es.Password ?? string.Empty));

        if (es.DisableCertificateValidation) settings = settings.ServerCertificateValidationCallback(CertificateValidations.AllowAll);

        return new ElasticsearchClient(settings);
    }

    private sealed class DateTimeOffsetHandler : SqlMapper.TypeHandler<DateTimeOffset>
    {
        public override void SetValue(System.Data.IDbDataParameter parameter, DateTimeOffset value) => parameter.Value = value;
        public override DateTimeOffset Parse(object value) => value switch
        {
            DateTimeOffset dto => dto,
            DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
            _ => DateTimeOffset.Parse(value.ToString()!, System.Globalization.CultureInfo.InvariantCulture),
        };
    }
}

internal sealed class SqlHealthCheck(SqlConnectionFactory db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            await using var connection = await db.OpenAsync(ct);
            await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT 1", cancellationToken: ct));
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            return new HealthCheckResult(context.Registration.FailureStatus, "SQL unreachable", ex);
        }
    }
}

internal sealed class ElasticsearchHealthCheck(ElasticsearchClient client, IOptions<ElasticsearchOptions> options) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        var health = await client.Cluster.HealthAsync(ct);
        if (!health.IsValidResponse) return new HealthCheckResult(context.Registration.FailureStatus, "Elasticsearch unreachable");

        var data = new Dictionary<string, object> { ["status"] = health.Status.ToString(), ["alias"] = options.Value.IndexAlias };
        if (health.Status == Elastic.Clients.Elasticsearch.HealthStatus.Red)
            return HealthCheckResult.Unhealthy("Cluster is red", data: data);

        // A reachable cluster without the alias cannot serve a single search (index_not_found).
        var alias = await client.Transport.RequestAsync<StringResponse>(Elastic.Transport.HttpMethod.HEAD, $"/_alias/{options.Value.IndexAlias}", ct);
        return alias.ApiCallDetails.HttpStatusCode == 200
            ? HealthCheckResult.Healthy("Cluster reachable", data)
            : HealthCheckResult.Degraded("Index alias missing; run an import or POST /api/admin/reindex", data: data);
    }
}
