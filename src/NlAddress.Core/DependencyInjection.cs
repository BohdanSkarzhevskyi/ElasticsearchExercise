using System.Runtime.CompilerServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NlAddress.Core.Import;
using NlAddress.Core.Pdok;

[assembly: InternalsVisibleTo("NlAddress.UnitTests")]

namespace NlAddress.Core;

public static class DependencyInjection
{
    public static IServiceCollection AddNlAddressCore(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<PdokOptions>(configuration.GetSection(PdokOptions.SectionName));
        services.Configure<ImportOptions>(configuration.GetSection(ImportOptions.SectionName));

        var pdok = configuration.GetSection(PdokOptions.SectionName).Get<PdokOptions>() ?? new PdokOptions();
        services.AddHttpClient<IAddressSource, PdokLocatieserverClient>(c =>
            {
                c.BaseAddress = pdok.BaseUrl;
                c.DefaultRequestHeaders.UserAgent.ParseAdd("NlAddress-PetProject/1.0");
            })
            // Retries with jittered backoff, circuit breaker and timeouts for a public API we don't control.
            .AddStandardResilienceHandler();

        services.AddScoped<AddressImportService>();
        return services;
    }
}
