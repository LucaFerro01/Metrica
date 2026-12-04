using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Metrica.Ingestion.Jobs;

namespace Metrica.Ingestion.Strava;

/// <summary>Registrazione dei client di <c>identity</c> e di Strava (T08).</summary>
public static class StravaClientServiceCollectionExtensions
{
    /// <summary>
    /// Registra <see cref="IIdentityTokenClient"/> (singleton, con la cache del token di servizio) e <see cref="IStravaApiClient"/> (scoped:
    /// usa il limitatore, che usa il database), con le opzioni <c>Identity:*</c> validate all'avvio. Richiede <c>AddSyncJobs</c>
    /// (opzioni <c>Strava:*</c> e limitatore). Non cambia il comportamento dell'host: i client non si creano finche' nessuno li usa e
    /// <c>Identity:*</c> non e' obbligatoria se la sincronizzazione e' spenta (vedi <see cref="IdentityClientOptionsValidator"/>).
    /// </summary>
    public static IServiceCollection AddStravaClients(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<IdentityClientOptions>().BindConfiguration(IdentityClientOptions.SectionName).ValidateOnStart();
        services.AddSingleton<IValidateOptions<IdentityClientOptions>, IdentityClientOptionsValidator>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IIdentityTokenClient, IdentityTokenClient>();
        services.TryAddSingleton<StravaHttp>();
        services.TryAddScoped<IStravaApiClient, StravaApiClient>();
        return services;
    }
}
