using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Metrica.TrainingPlan;

/// <summary>Registrazione del client di analytics.</summary>
internal static class AnalyticsClientRegistration
{
    /// <summary>
    /// Registra <see cref="IAnalyticsGateway"/> (typed client), <c>IHttpContextAccessor</c> e <see cref="TimeProvider"/>. Indirizzo da
    /// <c>Analytics:InternalAddress</c>, timeout da <c>Analytics:TimeoutSeconds</c>. Nessuna politica di ripetizione; nessun logging standard
    /// di <c>HttpClient</c> (loggherebbe URL e query con gli id); i reindirizzamenti non si seguono (il token non segue altrove); nessun cookie.
    /// </summary>
    public static IServiceCollection AddAnalyticsClient(this IServiceCollection services, IConfiguration configuration)
    {
        // Chiavi sconosciute e valori non validi fanno fallire l'avvio (messaggio con il nome della chiave); lettura alla prima risoluzione.
        services.AddSingleton<IValidateOptions<AnalyticsOptions>, AnalyticsOptionsValidator>();
        services.AddOptions<AnalyticsOptions>()
            .Bind(configuration.GetSection(AnalyticsOptions.SectionName), binder => binder.ErrorOnUnknownConfiguration = true)
            .ValidateOnStart();
        services.AddHttpContextAccessor();
        services.TryAddSingleton(TimeProvider.System);

        services.AddHttpClient<IAnalyticsGateway, AnalyticsClient>((provider, client) =>
            {
                var options = provider.GetRequiredService<IOptions<AnalyticsOptions>>().Value;
                var address = new Uri(options.InternalAddress, UriKind.Absolute);   // gia' validato da AnalyticsOptionsValidator

                client.BaseAddress = address;
                client.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
                client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
            })
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
            });

        return services;
    }
}
