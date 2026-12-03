using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NlAddress.Infrastructure;

var builder = FunctionsApplication.CreateBuilder(args);
builder.ConfigureFunctionsWebApplication();

// Same configuration code as the API (AppConfiguration.cs): App Configuration with a quota-friendly refresh,
// optional at startup. The functions refresh it explicitly (no HTTP middleware for timer/queue triggers).
// AppConfig:ResolveSecrets=false: the importer needs no secrets, so this identity has no Key Vault access.
if (builder.Configuration.AddNlAddressAppConfiguration(withFeatureFlags: false))
    builder.Services.AddAzureAppConfiguration();

builder.Services
    .AddApplicationInsightsTelemetryWorkerService()
    .ConfigureFunctionsApplicationInsights();

// The App Insights SDK adds a default "Warning and above" filter for worker logs; drop it so
// host.json / appsettings log levels apply (import summaries are logged at Information).
builder.Logging.Services.Configure<LoggerFilterOptions>(options =>
{
    var defaultRule = options.Rules.FirstOrDefault(r =>
        r.ProviderName == "Microsoft.Extensions.Logging.ApplicationInsights.ApplicationInsightsLoggerProvider");
    if (defaultRule is not null) options.Rules.Remove(defaultRule);
});

builder.Services.AddNlAddressInfrastructure(builder.Configuration);

builder.Build().Run();
