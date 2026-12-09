using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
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

builder.Services.AddOpenApi();

var app = builder.Build();

// Migrazioni all'avvio SOLO in Development: negli altri ambienti si applicano con un processo dedicato.
if (app.Environment.IsDevelopment())
{
    using var scope = app.Services.CreateScope();
    scope.ServiceProvider.GetRequiredService<AnalyticsDbContext>().MigrateUnderLock();   // con un blocco consultivo: vedi il metodo

    app.MapOpenApi();   // /openapi/v1.json: documento dell'API, solo in sviluppo
}

app.MapServiceDefaults();
// Nessun endpoint di dominio in questo task (arrivano con T13 e successivi). Il fallback autenticato rende il confine di sicurezza
// esplicito anche senza endpoint: senza token valido per l'audience metrica-analytics ogni percorso e' 401 (e non rivela quali
// esistano), con un token valido e' 404. Gli endpoint veri avranno comunque RequireAuthorization() (REQ-024).
app.MapFallback(() => Results.NotFound()).RequireAuthorization().ExcludeFromDescription();

app.Run();

/// <summary>Punto d'ingresso reso visibile ai test di integrazione (<c>WebApplicationFactory&lt;Program&gt;</c>).</summary>
public partial class Program;
