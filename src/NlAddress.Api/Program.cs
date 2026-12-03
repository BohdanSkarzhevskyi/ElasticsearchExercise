using System.Threading.RateLimiting;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.FeatureManagement;
using NlAddress.Api;
using NlAddress.Core.Import;
using NlAddress.Infrastructure;
using NlAddress.Infrastructure.Elasticsearch;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);

// Nothing this API accepts is large (the biggest body is a list of ≤50 postcode areas).
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 64 * 1024);

// ---------------------------------------------------------------------------------------------
// Configuration: appsettings → env vars → Azure App Configuration (+ Key Vault references).
// Every feature-branch deployment gets its own App Configuration *label* (the branch slug),
// so a branch can override settings / feature flags without touching the shared dev values.
// See AppConfiguration.cs for refresh/quota and fail-soft behaviour.
// ---------------------------------------------------------------------------------------------
var useAppConfig = builder.Configuration.AddNlAddressAppConfiguration(withFeatureFlags: true);
if (useAppConfig) builder.Services.AddAzureAppConfiguration();

// Application Insights via the Azure Monitor OpenTelemetry distro (traces, metrics, logs, dependencies),
// plus Elasticsearch client spans and the import metrics.
if (!string.IsNullOrWhiteSpace(builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
{
    builder.Services.AddOpenTelemetry()
        .UseAzureMonitor()
        .WithTracing(t => t.AddSource("Elastic.Transport"))
        .WithMetrics(m => m.AddMeter(AddressImportService.MeterName));
}

builder.Services.AddNlAddressInfrastructure(builder.Configuration);
builder.Services.AddHealthChecks().AddNlAddressHealthChecks(builder.Configuration);
builder.Services.AddFeatureManagement();
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.Configure<AppInfoOptions>(builder.Configuration.GetSection("App"));
builder.Services.AddSingleton<ReindexJob>();
if (builder.Configuration.GetSection(ElasticsearchOptions.SectionName).Get<ElasticsearchOptions>()?.IsConfigured == true)
    builder.Services.AddHostedService<EnsureSearchIndexOnStartup>();

// Behind App Service the TCP peer is the front end; the client IP is in X-Forwarded-For.
// ForwardLimit = 1 takes only the entry the front end appended, so callers cannot spoof their partition key.
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.ForwardLimit = 1;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    // Every endpoint (including static files and health) shares a per-client budget...
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(http => RateLimitPartition.GetFixedWindowLimiter(
        ClientKey(http), _ => new FixedWindowRateLimiterOptions { PermitLimit = 300, Window = TimeSpan.FromMinutes(1) }));

    // ...search-as-you-type gets its own budget...
    options.AddPolicy(RateLimits.Search, http => RateLimitPartition.GetFixedWindowLimiter(
        ClientKey(http), _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1) }));

    // ...and endpoints that aggregate over the whole table or touch every dependency get a small one.
    options.AddPolicy(RateLimits.Expensive, http => RateLimitPartition.GetFixedWindowLimiter(
        ClientKey(http), _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1) }));

    static string ClientKey(HttpContext http) => http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
});

builder.Services.AddOutputCache(options =>
{
    options.AddPolicy(CachePolicies.Stats, p => p.Expire(TimeSpan.FromSeconds(60)));
    options.AddPolicy(CachePolicies.Info, p => p.Expire(TimeSpan.FromSeconds(30)));
});

var app = builder.Build();

if (string.IsNullOrEmpty(app.Configuration["Admin:ApiKey"]) && app.Configuration.GetValue("Admin:Enabled", true))
    app.Logger.LogWarning("Admin:ApiKey is not configured: admin endpoints will reject every request.");

app.UseForwardedHeaders();
app.UseExceptionHandler();
app.UseStatusCodePages();
if (!app.Environment.IsDevelopment()) app.UseHsts();
app.UseSecurityHeaders();
if (useAppConfig) app.UseAzureAppConfiguration();
app.UseRateLimiter();
app.UseOutputCache();

app.UseDefaultFiles();
app.UseStaticFiles();

// The OpenAPI document lists the admin endpoints; only publish it where developers need it.
if (app.Environment.IsDevelopment()) app.MapOpenApi();

app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = c => c.Tags.Contains("ready"),
    ResponseWriter = HealthResponseWriter.WriteAsync,
}).RequireRateLimiting(RateLimits.Expensive);

app.MapAddressEndpoints();
app.MapAdminEndpoints();
app.MapFallbackToFile("index.html");

app.Run();

public partial class Program;
