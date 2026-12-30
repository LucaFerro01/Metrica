using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Metrica.Analytics;
using Metrica.Contracts;
using Metrica.Messaging;
using Metrica.ServiceDefaults;

// Content root = cartella dell'assembly: appsettings*.json (Kestrel solo su 127.0.0.1:5084) si leggono anche se il
// processo parte da un'altra cartella (`dotnet <dll>`); altrimenti Kestrel ricadrebbe su localhost:5000 o su ASPNETCORE_URLS.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

builder.AddServiceDefaults();
builder.AddServiceAuthentication(ApiAudiences.Analytics);   // token firmati da identity con audience metrica-analytics (DEC-012)

builder.Services.AddNatsMessaging(builder.Configuration);

// La stringa di connessione si legge alla prima risoluzione del contesto (non qui), cosi' un override aggiunto dopo
// la registrazione (ad esempio dalle WebApplicationFactory) e' rispettato. Nessun logging dei dati sensibili.
builder.Services.AddDbContext<AnalyticsDbContext>((services, options) =>
    AnalyticsDbContext.Configure(
        options,
        services.GetRequiredService<IConfiguration>().GetConnectionString("Analytics")
            ?? throw new InvalidOperationException("Manca la stringa di connessione 'ConnectionStrings:Analytics'.")));

// Calcolo delle metriche per attivita' (REQ-020): la versione dell'algoritmo e' sostituibile (nei test), l'orologio anche.
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.TryAddSingleton<IAlgorithmVersionProvider, AlgorithmVersionProvider>();
builder.Services.AddScoped<ActivityMetricsCalculator>();

// API del profilo, delle proposte, delle zone e delle costanti di carico (REQ-006..REQ-010, REQ-023): servizi per richiesta, nessuna opzione.
builder.Services.AddScoped<RecomputeRequests>();
builder.Services.AddScoped<ProfileService>();
builder.Services.AddScoped<ZoneSettingsService>();

// API di lettura (REQ-011..REQ-018, REQ-023): servizi per richiesta, in sola lettura, nessuna opzione.
builder.Services.AddScoped<ActivityReadService>();
builder.Services.AddScoped<PeriodReadService>();
builder.Services.AddScoped<EstimatesReadService>();

// Ricalcolo in background (REQ-021, REQ-022; DEC-010): acceso di default (Recompute:Enabled). Il servizio e' sempre registrato e, se spento,
// termina subito senza toccare il database. Chiavi sconosciute e valori non validi fanno fallire l'avvio; le opzioni si leggono alla prima
// risoluzione (un override aggiunto dopo la registrazione e' rispettato).
builder.Services.AddSingleton<IValidateOptions<RecomputeOptions>, RecomputeOptionsValidator>();
builder.Services.AddOptions<RecomputeOptions>()
    .BindConfiguration(RecomputeOptions.SectionName, binder => binder.ErrorOnUnknownConfiguration = true)
    .ValidateOnStart();
builder.Services.TryAddSingleton<RecomputeInfrastructureFailures>();
builder.Services.TryAddSingleton<IRecomputeProbe, NoRecomputeProbe>();
builder.Services.TryAddSingleton<RecomputeWorkerPacing>();
builder.Services.AddScoped<RecomputeProcessor>();
builder.Services.AddScoped<RecomputeMaintenance>();
builder.Services.AddScoped<IRecomputeStatus, RecomputeStatus>();
builder.Services.AddHostedService<RecomputeWorker>();

// Consumatori durevoli degli eventi di activities (REQ-005; DEC-002): opzioni lette ORA da builder.Configuration (sezioni
// Consumers:ActivityStored, :ActivityUpdated, :ActivityRemoved; chiavi sconosciute rifiutate all'avvio). Un override aggiunto dopo la
// costruzione dell'host (ConfigureAppConfiguration delle WebApplicationFactory) non arriva qui: nei test serve UseSetting.
builder.Services.AddEventConsumer<AnalyticsDbContext, ActivitySnapshot, ActivityStoredHandler>(
    ActivityStoredConsumer.CreateOptions(builder.Configuration));
builder.Services.AddEventConsumer<AnalyticsDbContext, ActivitySnapshot, ActivityUpdatedHandler>(
    ActivityUpdatedConsumer.CreateOptions(builder.Configuration));
builder.Services.AddEventConsumer<AnalyticsDbContext, ActivityRemoved, ActivityRemovedHandler>(
    ActivityRemovedConsumer.CreateOptions(builder.Configuration));

// /health/ready: solo il database. NATS non e' un controllo di prontezza.
builder.Services.AddHealthChecks()
    .AddCheck<DatabaseHealthCheck>("database", tags: [ServiceDefaultsExtensions.ReadyTag]);

// JSON delle API (e quindi dello schema OpenAPI) come i contratti: enum in camelCase come stringhe; numeri solo come numeri.
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
});

builder.Services.AddOpenApi(options => options.AddAnalyticsApiDocument());

var app = builder.Build();

// Stringa di connessione controllata subito (REQ-016), sull'host costruito, che vede anche gli override aggiunti dopo la registrazione.
if (args is ["migrate", ..] || !app.Environment.IsDevelopment())
{
    app.Configuration.RequireConfiguration("ConnectionStrings:Analytics");
}

// `migrate` e `healthcheck` (DEC-006, DEC-015) finiscono qui: niente pipeline, endpoint, servizi in background né migrazione di Development.
if (await ServiceCommands.TryRunAsync(args, app, services =>
        services.GetRequiredService<AnalyticsDbContext>().MigrateUnderLock()) is { } exitCode)
{
    return exitCode;
}

// Migrazioni all'avvio SOLO in Development: negli altri ambienti si applicano con un processo dedicato.
if (app.Environment.IsDevelopment())
{
    using var scope = app.Services.CreateScope();
    scope.ServiceProvider.GetRequiredService<AnalyticsDbContext>().MigrateUnderLock();   // con un blocco consultivo: vedi il metodo

    app.MapOpenApi();   // /openapi/v1.json: documento dell'API, solo in sviluppo
}

// Gestore globale delle eccezioni: la PRIMA cosa nella pipeline (dentro la pagina di errore dello sviluppatore, che quindi non mostra
// mai lo stack): risposta 500 fissa e nei log solo il tipo dell'eccezione.
app.UseMiddleware<UnhandledErrorMiddleware>();

app.MapServiceDefaults();
app.MapProfileEndpoints();   // in tutti gli ambienti; fuori da Development lo schema Deny risponde 401
app.MapZoneEndpoints();
app.MapStatusEndpoints();
app.MapReadEndpoints();

// Il fallback autenticato rende il confine di sicurezza esplicito: senza token valido per l'audience metrica-analytics ogni percorso e' 401
// (e non rivela quali esistano), con un token valido e' 404, anche per un metodo HTTP sbagliato su un percorso esistente (non 405).
// Gli endpoint veri hanno comunque RequireAuthorization() (REQ-024).
app.MapFallback(() => Results.NotFound()).RequireAuthorization().ExcludeFromDescription();

app.Run();
return 0;

/// <summary>Punto d'ingresso reso visibile ai test di integrazione (<c>WebApplicationFactory&lt;Program&gt;</c>).</summary>
public partial class Program;
