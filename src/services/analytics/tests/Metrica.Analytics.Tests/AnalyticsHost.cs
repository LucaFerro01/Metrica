using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Metrica.TestInfrastructure;

namespace Metrica.Analytics.Tests;

/// <summary>
/// L'host reale di <c>Metrica.Analytics</c> (<c>Program</c>) in processo, con la stringa di connessione del ruolo
/// <c>analytics_svc</c> e l'URL di NATS dei contenitori di prova.
/// </summary>
/// <remarks>
/// <b>Ricalcolo.</b> <c>Recompute:Enabled</c> e' <c>false</c> a meno che <c>startupSettings</c> lo accenda: il servizio in background non gira
/// negli host dei test che non lo riguardano.
/// <br/><b>Trappola della configurazione.</b> <c>ConfigureAppConfiguration</c> e' applicato DOPO la costruzione dell'host: vale solo per i
/// valori letti alla prima risoluzione dei servizi (<c>ConnectionStrings:Analytics</c>, <c>Nats:Url</c>). <c>Auth:*</c> e
/// <c>Dev:UserId</c> sono letti da <c>Program</c> mentre registra i servizi: vanno in <c>startupSettings</c>
/// (<c>UseSetting</c>), altrimenti sono IGNORATI IN SILENZIO. Nessun <c>Dev:UserId</c>: valgono solo i token.
/// </remarks>
internal sealed class AnalyticsHost(
    string environment,
    string connectionString,
    string natsUrl,
    IReadOnlyDictionary<string, string?>? startupSettings = null,
    ILoggerProvider? logs = null,
    Action<IServiceCollection>? configureServices = null) : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);

        // Il ricalcolo in background e' spento di default negli host di prova: i test sui lavori in coda, sulle API e sui consumatori restano
        // deterministici. I test del ricalcolo lo accendono con "Recompute:Enabled" (o pilotano a mano il processore).
        builder.UseSetting("Recompute:Enabled", "false");

        foreach (var (key, value) in startupSettings ?? new Dictionary<string, string?>())
        {
            if (value is not null)
            {
                builder.UseSetting(key, value);
            }
        }

        if (configureServices is not null)
        {
            builder.ConfigureTestServices(configureServices);
        }

        builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Nats:Url"] = natsUrl,
                ["ConnectionStrings:Analytics"] = connectionString,
            }));
        builder.ConfigureLogging(logging =>
        {
            logging.ClearProviders();
            if (logs is not null)
            {
                logging.AddProvider(logs);
            }
        });
    }

    /// <summary>Host in <c>Development</c> sul database condiviso come ruolo <c>analytics_svc</c>, con i token di <paramref name="issuer"/>.</summary>
    public static AnalyticsHost Development(
        TimescaleFixture db,
        NatsFixture nats,
        TestTokenIssuer issuer,
        TestJwksServer jwks,
        IReadOnlyDictionary<string, string?>? extraStartupSettings = null,
        ILoggerProvider? logs = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Auth:Issuer"] = issuer.Issuer,
            ["Auth:BackchannelAddress"] = jwks.BaseAddress,
        };
        foreach (var (key, value) in extraStartupSettings ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        return new AnalyticsHost("Development", db.ConnectionStringFor("analytics"), nats.Url, settings, logs, configureServices);
    }

    /// <summary>Avvia l'host (i servizi si risolvono alla prima richiesta o a <c>Services</c>) e restituisce un client.</summary>
    public HttpClient Start()
    {
        _ = Services;
        return CreateClient();
    }
}
