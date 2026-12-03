using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.AzureAppConfiguration;

namespace NlAddress.Infrastructure;

/// <summary>
/// Shared Azure App Configuration wiring for the API and the Function App:
/// appsettings → env vars → App Configuration (null label, then the branch label) + Key Vault references.
/// <list type="bullet">
/// <item><b>Quota-friendly:</b> the Free tier allows ~1,000 requests/day per store, shared by every app. Refresh is a
/// single sentinel check every <c>AppConfig:RefreshIntervalSeconds</c> (default 15 min); bump <c>App:Sentinel</c>
/// after changing keys or flags.</item>
/// <item><b>Fails soft:</b> the store is optional with a bounded startup timeout. If it is unreachable or throttled
/// (429), the app starts on app settings + appsettings.json defaults instead of crash-looping. Admin endpoints then
/// fail closed (no Admin:ApiKey).</item>
/// <item><b>Secrets only where needed:</b> with <c>AppConfig:ResolveSecrets=false</c> (Function App, feature
/// environments) Key Vault references resolve to empty strings, so those identities need no Key Vault access.</item>
/// </list>
/// </summary>
public static class AppConfiguration
{
    public const string EndpointKey = "AppConfig:Endpoint";
    public static readonly TimeSpan DefaultRefreshInterval = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(30);

    /// <returns>true when an App Configuration store is configured (call UseAzureAppConfiguration / refresh then).</returns>
    public static bool AddNlAddressAppConfiguration(this IConfigurationManager configuration, bool withFeatureFlags)
    {
        var endpoint = configuration[EndpointKey];
        if (string.IsNullOrWhiteSpace(endpoint)) return false;

        var credential = DependencyInjection.CreateAzureCredential();
        var label = configuration["App:ConfigLabel"];
        var resolveSecrets = configuration.GetValue("AppConfig:ResolveSecrets", true);
        var refreshSeconds = configuration.GetValue<int?>("AppConfig:RefreshIntervalSeconds");
        var refresh = refreshSeconds is > 0 ? TimeSpan.FromSeconds(refreshSeconds.Value) : DefaultRefreshInterval;

        configuration.AddAzureAppConfiguration(options =>
        {
            options.Connect(new Uri(endpoint), credential)
                .Select(KeyFilter.Any, LabelFilter.Null);
            if (!string.IsNullOrWhiteSpace(label)) options.Select(KeyFilter.Any, label); // branch overrides win

            options.ConfigureStartupOptions(startup => startup.Timeout = StartupTimeout);
            options.ConfigureKeyVault(kv =>
            {
                if (resolveSecrets) kv.SetCredential(credential);
                else kv.SetSecretResolver(_ => ValueTask.FromResult(string.Empty));
            });
            options.ConfigureRefresh(r => r
                .Register("App:Sentinel", refreshAll: true)
                .SetRefreshInterval(refresh));

            if (withFeatureFlags)
            {
                options.UseFeatureFlags(flags =>
                {
                    flags.Select(KeyFilter.Any, LabelFilter.Null);
                    if (!string.IsNullOrWhiteSpace(label)) flags.Select(KeyFilter.Any, label);
                    flags.SetRefreshInterval(refresh);
                });
            }
        }, optional: true);

        return true;
    }
}
