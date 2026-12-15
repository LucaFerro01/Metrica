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
        services.AddOptions<AnalyticsOptions>().Bind(configuration.GetSection(AnalyticsOptions.SectionName));
        services.AddHttpContextAccessor();
        services.TryAddSingleton(TimeProvider.System);

        services.AddHttpClient<IAnalyticsGateway, AnalyticsClient>((provider, client) =>
            {
                var options = provider.GetRequiredService<IOptions<AnalyticsOptions>>().Value;
                if (!Uri.TryCreate(options.InternalAddress, UriKind.Absolute, out var address)
                    || (address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps))
                {
                    throw new InvalidOperationException("La configurazione 'Analytics:InternalAddress' non e' un indirizzo HTTP assoluto.");
                }

                if (!double.IsFinite(options.TimeoutSeconds) || options.TimeoutSeconds <= 0)
                {
                    throw new InvalidOperationException("La configurazione 'Analytics:TimeoutSeconds' deve essere positiva.");
                }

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
