using System.Text.Json;
using System.Text.Json.Serialization;
using Metrica.Contracts;
using Metrica.Messaging;
using Metrica.ServiceDefaults;
using Metrica.TrainingPlan;
using Microsoft.Extensions.Options;

// Content root = cartella dell'assembly: appsettings*.json (Kestrel solo su 127.0.0.1:5085) si leggono anche se il
// processo parte da un'altra cartella (`dotnet <dll>`); altrimenti Kestrel ricadrebbe su localhost:5000 o su ASPNETCORE_URLS.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

builder.AddServiceDefaults();
builder.AddServiceAuthentication(ApiAudiences.TrainingPlan);   // token firmati da identity con audience metrica-training-plan (DEC-009)

builder.Services.AddNatsMessaging(builder.Configuration);

// La stringa di connessione si legge alla prima risoluzione del contesto (non qui), cosi' un override aggiunto dopo
// la registrazione (ad esempio dalle WebApplicationFactory) e' rispettato. Nessun logging dei dati sensibili.
builder.Services.AddDbContext<TrainingPlanDbContext>((services, options) =>
    TrainingPlanDbContext.Configure(
        options,
        services.GetRequiredService<IConfiguration>().GetConnectionString("TrainingPlan")
            ?? throw new InvalidOperationException("Manca la stringa di connessione 'ConnectionStrings:TrainingPlan'.")));

// /health/ready: solo il database. NATS non e' un controllo di prontezza.
builder.Services.AddHealthChecks()
    .AddCheck<DatabaseHealthCheck>("database", tags: [ServiceDefaultsExtensions.ReadyTag]);

// JSON delle API (e quindi dello schema OpenAPI) come i contratti: enum in camelCase come stringhe; numeri solo come numeri.
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
});

// Client di analytics (DEC-001): inoltra il token dell'utente della richiesta in corso, un solo tentativo, mai eccezioni.
builder.Services.AddAnalyticsClient(builder.Configuration);

builder.Services.AddScoped<TemplateService>();
builder.Services.AddScoped<MatchingService>();   // punto unico del matching persistito (consumatori, calendario e piani, correzioni manuali)
builder.Services.AddScoped<MatchApiService>();   // letture e correzioni manuali degli abbinamenti per le API (T28)
builder.Services.AddScoped<CalendarService>();   // punto unico delle modifiche alle voci del calendario: ricalcola il matching nella stessa transazione
builder.Services.AddScoped<PlanService>();

// Consumatori durevoli degli eventi di activities (REQ-022; DEC-010): opzioni lette ORA da builder.Configuration (sezioni
// Consumers:ActivityStored, :ActivityUpdated, :ActivityRemoved; chiavi sconosciute rifiutate all'avvio). Un override aggiunto dopo la
// costruzione dell'host (ConfigureAppConfiguration delle WebApplicationFactory) non arriva qui: nei test serve UseSetting.
builder.Services.AddEventConsumer<TrainingPlanDbContext, ActivitySnapshot, ActivityStoredHandler>(
    ActivityStoredConsumer.CreateOptions(builder.Configuration));
builder.Services.AddEventConsumer<TrainingPlanDbContext, ActivitySnapshot, ActivityUpdatedHandler>(
    ActivityUpdatedConsumer.CreateOptions(builder.Configuration));
builder.Services.AddEventConsumer<TrainingPlanDbContext, ActivityRemoved, ActivityRemovedHandler>(
    ActivityRemovedConsumer.CreateOptions(builder.Configuration));
// Opzioni del confronto dei piani: chiavi sconosciute e valori non validi (secondi <= 0 o > 300) fanno fallire l'avvio, con il nome della chiave.
builder.Services.AddSingleton<IValidateOptions<PlanComparisonOptions>, PlanComparisonOptionsValidator>();
builder.Services.AddOptions<PlanComparisonOptions>()
    .BindConfiguration(PlanComparisonOptions.SectionName, binder => binder.ErrorOnUnknownConfiguration = true)
    .ValidateOnStart();
builder.Services.AddScoped<PlanComparisonService>();
builder.Services.AddScoped<DashboardService>();   // lettura aggregata della Dashboard (T29, DEC-021)

builder.Services.AddOpenApi(options => options.AddTrainingPlanApiDocument());

var app = builder.Build();

// Stringa di connessione controllata subito (REQ-016), sull'host costruito, che vede anche gli override aggiunti dopo la registrazione.
if (args is ["migrate", ..] || !app.Environment.IsDevelopment())
{
    app.Configuration.RequireConfiguration("ConnectionStrings:TrainingPlan");
}

// `migrate` e `healthcheck` (DEC-006, DEC-015) finiscono qui: niente pipeline, endpoint, servizi in background né migrazione di Development.
if (await ServiceCommands.TryRunAsync(args, app, services =>
        services.GetRequiredService<TrainingPlanDbContext>().MigrateUnderLock()) is { } exitCode)
{
    return exitCode;
}

if (app.Environment.IsDevelopment())
{
    using var scope = app.Services.CreateScope();
    scope.ServiceProvider.GetRequiredService<TrainingPlanDbContext>().MigrateUnderLock();   // migrazioni solo in Development, con un blocco consultivo

    app.MapOpenApi();   // /openapi/v1.json: documento dell'API, solo in sviluppo
}

// Gestore globale delle eccezioni: la PRIMA cosa nella pipeline (dentro la pagina di errore dello sviluppatore, che quindi non mostra
// mai lo stack): risposta 500 fissa e nei log solo il tipo dell'eccezione.
app.UseMiddleware<UnhandledErrorMiddleware>();

app.MapServiceDefaults();

app.MapTemplateEndpoints();
app.MapCalendarEndpoints();
app.MapMatchEndpoints();
app.MapPlanEndpoints();
app.MapFitExportEndpoints();
app.MapIcsExportEndpoints();
app.MapDashboardEndpoints();

// Il fallback autenticato rende il confine di sicurezza esplicito: senza token valido per l'audience metrica-training-plan ogni percorso
// e' 401 (e non rivela quali esistano), con un token valido e' 404, anche per un metodo HTTP sbagliato su un percorso esistente (non 405).
// Gli endpoint veri avranno comunque RequireAuthorization().
app.MapTrainingPlanFallback();   // vedi FallbackEndpoint: 404 autenticato, 415 per un corpo non JSON su un endpoint con corpo

app.Run();
return 0;

/// <summary>Punto d'ingresso reso visibile ai test di integrazione (<c>WebApplicationFactory&lt;Program&gt;</c>).</summary>
public partial class Program;
