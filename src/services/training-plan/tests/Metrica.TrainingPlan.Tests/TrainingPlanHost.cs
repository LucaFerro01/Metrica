using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>L'host reale di <c>Metrica.TrainingPlan</c> (<c>Program</c>) in processo, con i token di prova di <see cref="TestTokenIssuer"/>, collegato al database del ruolo <c>training_plan_svc</c> dei contenitori di prova.</summary>
/// <remarks>
/// <b>Trappola della configurazione.</b> <c>ConfigureAppConfiguration</c> e' applicato DOPO la costruzione dell'host: vale solo per i
/// valori letti alla prima risoluzione dei servizi. <c>Auth:*</c> e' letto da <c>Program</c> mentre registra i servizi: va in
/// <c>startupSettings</c> (<c>UseSetting</c>), altrimenti e' IGNORATO IN SILENZIO.
/// </remarks>
internal sealed class TrainingPlanHost(
    string environment,
    string connectionString,
    IReadOnlyDictionary<string, string?>? startupSettings = null,
    ILoggerProvider? logs = null,
    Action<IServiceCollection>? configureServices = null) : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);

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
                ["ConnectionStrings:TrainingPlan"] = connectionString,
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

    /// <summary>Host in <c>Development</c> che si fida dei token di <paramref name="issuer"/> (chiavi servite da <paramref name="jwks"/>).</summary>
    public static TrainingPlanHost Development(
        TimescaleFixture db,
        TestTokenIssuer issuer,
        TestJwksServer jwks,
        IReadOnlyDictionary<string, string?>? extraStartupSettings = null,
        ILoggerProvider? logs = null,
        Action<IServiceCollection>? configureServices = null,
        string? connectionString = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Auth:Issuer"] = issuer.Issuer,
            ["Auth:BackchannelAddress"] = jwks.BaseAddress,

            // I consumatori degli eventi partono con ogni host (come in analytics): senza un NATS di prova puntano a una porta chiusa e riprovano in
            // silenzio, cosi' un NATS locale dello sviluppatore non e' mai agganciato dai test. I test dei consumatori passano l'indirizzo vero.
            ["Nats:Url"] = "nats://127.0.0.1:1",
        };
        foreach (var (key, value) in extraStartupSettings ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        // Un'altra stringa di connessione (database irraggiungibile) serve ai test degli errori: lo stato 'Development' migrerebbe all'avvio, quindi in quel caso
        // l'ambiente e' 'Staging' (nessuna migrazione, nessun OpenAPI); tutto il resto della configurazione e' identico.
        return connectionString is null
            ? new TrainingPlanHost("Development", db.ConnectionStringFor("training_plan"), settings, logs, configureServices)
            : new TrainingPlanHost("Staging", connectionString, settings, logs, configureServices);
    }

    /// <summary>Avvia l'host (i servizi si risolvono alla prima richiesta o a <c>Services</c>) e restituisce un client.</summary>
    public HttpClient Start()
    {
        _ = Services;
        return CreateClient();
    }
}
