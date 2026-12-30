using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Metrica.ServiceDefaults;

/// <summary>Impostazioni comuni a tutti i servizi: OpenTelemetry, health check, logging strutturato.</summary>
public static class ServiceDefaultsExtensions
{
    /// <summary>Tag dei controlli eseguiti da <c>/health/ready</c>.</summary>
    public const string ReadyTag = "ready";

    /// <summary>Categorie di log (e relativi prefissi) tenute a Warning: server OAuth/OIDC, gestori di autenticazione, IdentityModel e routing (percorsi).</summary>
    internal static readonly string[] AuthenticationLogCategories =
    [
        "OpenIddict",
        "Microsoft.AspNetCore.Authentication",
        "Microsoft.IdentityModel",

        // Non e' autenticazione, ma stesso trattamento: a Debug il routing (DfaMatcher) registra il PERCORSO della richiesta, che per il
        // webhook di Strava contiene il segreto (strava-sync REQ-026, DEC-012).
        "Microsoft.AspNetCore.Routing",
    ];

    private const string OtlpEndpointEnvironmentKey = "OTEL_EXPORTER_OTLP_ENDPOINT";
    private const string OtlpEndpointConfigurationKey = "Otlp:Endpoint";

    /// <summary>Aggiunge i segreti da file (<see cref="SecretFiles"/>) e registra OpenTelemetry, health check e logging JSON con scopi (per il <c>correlationId</c>).</summary>
    public static IHostApplicationBuilder AddServiceDefaults(this IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // Per primo: ogni lettura di configurazione che segue vede anche i segreti.
        builder.Configuration.AddSecretFiles();

        builder.AddLogging();
        builder.AddOpenTelemetryDefaults();

        // Il middleware del correlationId e il primo della pipeline, davanti ad autenticazione e routing:
        // copre ogni richiesta, anche quelle rifiutate con 401 o senza endpoint.
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IStartupFilter, CorrelationIdStartupFilter>());

        // `live` non registra alcun controllo; `ready` esegue quelli con tag `ready`, aggiunti dal servizio.
        builder.Services.AddHealthChecks();

        return builder;
    }

    /// <summary>Mappa <c>/health/live</c> e <c>/health/ready</c>.</summary>
    public static WebApplication MapServiceDefaults(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
        app.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = registration => registration.Tags.Contains(ReadyTag),
        });

        return app;
    }

    private static void AddLogging(this IHostApplicationBuilder builder)
    {
        // Solo console JSON: niente provider predefiniti dell'host (EventLog su Windows, Debug) con formati diversi.
        builder.Logging.ClearProviders();
        builder.Logging.AddJsonConsole(options => options.IncludeScopes = true);

        // REQ-034: a livello Information il framework logga path e query string di ogni richiesta, che possono
        // contenere dati personali. Nessun logging di corpo o intestazioni (niente HttpLogging).
        // Il livello e' None (non Warning) perche' il livello Critical abilitato fa creare a ASP.NET Core uno scope di richiesta con
        // RequestPath, che con IncludeScopes finirebbe in OGNI riga di log emessa durante la richiesta: il webhook di Strava ha il
        // segreto nel percorso (REQ-026, DEC-012). Si perdono i campi dello scope di hosting (RequestId, RequestPath, TraceId...): il correlationId resta (e' il filo dei log).
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.None);

        // REQ-026: a Information e Debug i componenti di autenticazione registrano richieste con `state`, `code` e
        // frammenti di token. Il livello Warning per queste categorie vale anche se la configurazione (appsettings,
        // variabili d'ambiente) lo abbassa.
        builder.Services.PostConfigure<LoggerFilterOptions>(ApplyAuthenticationLogFloor);
    }

    /// <summary>
    /// Porta a Warning il livello minimo delle categorie di <see cref="AuthenticationLogCategories"/> in modo che nessuna
    /// regola della configurazione lo abbassi. La selezione delle regole di <c>ILoggerFactory</c> preferisce la regola di uno
    /// specifico provider a una generica e, a parita', la categoria piu' lunga: un semplice <c>AddFilter</c> non basterebbe
    /// contro <c>Logging:Console:LogLevel:Default</c> o contro una categoria piu' specifica come
    /// <c>Microsoft.AspNetCore.Authentication.JwtBearer</c>. Quindi si alzano le regole esistenti sotto quei prefissi e si
    /// aggiunge, per la regola generica e per ogni provider che ha regole, una regola per ciascun prefisso.
    /// </summary>
    internal static void ApplyAuthenticationLogFloor(LoggerFilterOptions options)
    {
        for (var i = 0; i < options.Rules.Count; i++)
        {
            var rule = options.Rules[i];
            if (rule.CategoryName is { } category
                && IsAuthenticationCategory(category)
                && (rule.Filter is not null || rule.LogLevel is null || rule.LogLevel < LogLevel.Warning))
            {
                options.Rules[i] = new LoggerFilterRule(rule.ProviderName, rule.CategoryName, LogLevel.Warning, filter: null);
            }
        }

        var providers = options.Rules.Select(rule => rule.ProviderName).Distinct().ToList();
        if (!providers.Contains(null))
        {
            providers.Add(null);
        }

        foreach (var provider in providers)
        {
            foreach (var category in AuthenticationLogCategories)
            {
                options.Rules.Add(new LoggerFilterRule(provider, category, LogLevel.Warning, filter: null));
            }
        }
    }

    // Vero per la categoria di una regola uguale a uno dei prefissi o sotto di esso (anche con carattere jolly finale).
    private static bool IsAuthenticationCategory(string category)
    {
        var wildcard = category.IndexOf('*', StringComparison.Ordinal);
        var name = wildcard >= 0 ? category[..wildcard] : category;
        return AuthenticationLogCategories.Any(prefix =>
            name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && (name.Length == prefix.Length || name[prefix.Length] == '.'));
    }

    private static void AddOpenTelemetryDefaults(this IHostApplicationBuilder builder)
    {
        var telemetry = builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(builder.Environment.ApplicationName))
            .WithTracing(tracing => tracing
                // REQ-026, DEC-012: il segreto del webhook di Strava sta nel percorso; lo span non deve portarlo (ne' la query).
                .AddAspNetCoreInstrumentation(options => options.EnrichWithHttpRequest = TelemetryRedaction.RedactServer)
                .AddHttpClientInstrumentation(options => options.EnrichWithHttpRequestMessage = TelemetryRedaction.RedactClient))
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation());

        // L'esportatore OTLP esiste solo se e configurato un endpoint: altrimenti nessun errore di rete.
        if (!string.IsNullOrWhiteSpace(builder.Configuration[OtlpEndpointEnvironmentKey]))
        {
            telemetry.UseOtlpExporter(); // legge OTEL_EXPORTER_OTLP_ENDPOINT (e protocollo) dalla configurazione
        }
        else if (builder.Configuration[OtlpEndpointConfigurationKey] is { Length: > 0 } configured)
        {
            if (!Uri.TryCreate(configured, UriKind.Absolute, out var endpoint))
            {
                throw new InvalidOperationException(
                    $"La configurazione '{OtlpEndpointConfigurationKey}' non e un URI assoluto valido.");
            }

            telemetry.UseOtlpExporter(OtlpExportProtocol.Grpc, endpoint);
        }
    }
}
