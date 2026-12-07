using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Metrica.Ingestion.Jobs;

/// <summary>Registrazione della coda dei lavori, del limitatore e del worker.</summary>
public static class SyncServiceCollectionExtensions
{
    /// <summary>
    /// Registra le opzioni <c>Sync:*</c> e <c>Strava:*</c> (validate all'avvio, chiavi sconosciute rifiutate), <see cref="SyncJobQueue"/>,
    /// <see cref="StravaRateLimiter"/>, l'hook <see cref="IJobLifecycle"/> vuoto di default e il <see cref="JobWorker"/>.
    /// </summary>
    /// <remarks>
    /// Il worker e' sempre registrato ma esce subito se <c>Sync:Enabled</c> non e' vero (predefinito: falso): la decisione si prende alla
    /// prima risoluzione delle opzioni, non qui, cosi' un override di configurazione aggiunto dopo la registrazione e' rispettato e
    /// gli host esistenti non cambiano comportamento. Richiede <see cref="IngestionDbContext"/> e <c>IConfiguration</c>.
    /// </remarks>
    public static IServiceCollection AddSyncJobs(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<SyncOptions>().BindConfiguration(SyncOptions.SectionName).ValidateOnStart();
        services.AddOptions<StravaOptions>().BindConfiguration(StravaOptions.SectionName).ValidateOnStart();
        services.AddSingleton<IValidateOptions<SyncOptions>, SyncOptionsValidator>();
        services.AddSingleton<IValidateOptions<StravaOptions>, StravaOptionsValidator>();

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<SyncJobQueue>();
        services.TryAddScoped<StravaRateLimiter>();
        services.TryAddScoped<IJobLifecycle, NoOpJobLifecycle>();
        services.AddHostedService<JobWorker>();
        return services;
    }
}
