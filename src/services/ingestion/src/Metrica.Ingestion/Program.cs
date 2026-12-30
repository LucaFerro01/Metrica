using Microsoft.EntityFrameworkCore;
using Metrica.Contracts;
using Metrica.Ingestion;
using Metrica.Ingestion.Jobs;
using Metrica.Ingestion.Parsing;
using Metrica.Ingestion.Strava;
using Metrica.Messaging;
using Metrica.ServiceDefaults;

// Content root = cartella dell'assembly: appsettings*.json (Kestrel solo su 127.0.0.1:5081) si leggono anche se il
// processo parte da un'altra cartella (`dotnet <dll>`); altrimenti Kestrel ricadrebbe su localhost:5000 o su ASPNETCORE_URLS.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

builder.AddServiceDefaults();
builder.AddServiceAuthentication(ApiAudiences.Ingestion);   // token firmati da identity; identita' fissa solo con Dev:UserId in Development (DEC-008)

builder.Services.AddNatsMessaging(builder.Configuration);

// La stringa di connessione si legge alla prima risoluzione del contesto (non qui), cosi' un override aggiunto dopo
// la registrazione (ad esempio dalle WebApplicationFactory) e' rispettato. Nessun logging dei dati sensibili (REQ-034).
builder.Services.AddDbContext<IngestionDbContext>((services, options) =>
    IngestionDbContext.Configure(
        options,
        services.GetRequiredService<IConfiguration>().GetConnectionString("Ingestion")
            ?? throw new InvalidOperationException("Manca la stringa di connessione 'ConnectionStrings:Ingestion'.")));

builder.Services.AddOutbox<IngestionDbContext>();        // senza questa IOutbox non e' registrato (T10)
builder.Services.AddOutboxRelay<IngestionDbContext>();

// Coda dei lavori di sincronizzazione, limitatore e worker: il worker parte solo con Sync:Enabled=true (predefinito false).
builder.Services.AddSyncJobs();

// Client di identity (token di servizio, endpoint interni) e di Strava (T08): registrati ma pigri, nessuna configurazione obbligatoria
// finche' la sincronizzazione e' spenta.
builder.Services.AddStravaClients();

// Gestori dei lavori di importazione (T09: activity_fetch e activity_delete). Nessuno li accoda finche' T10 e T12 non sono pronti e
// Sync:Enabled resta falso di default.
builder.Services.AddStravaImportJobs();
builder.Services.AddStravaBackfill();

// Eventi di collegamento (T11): consumatori durevoli di ConnectionLinked e ConnectionRevoked e funzione condivisa di revoca. I consumatori
// partono (e creano il durevole su NATS) solo con Sync:Enabled=true.
builder.Services.AddStravaConnectionEvents(builder.Configuration);

// Webhook di Strava (T12): ricezione, deduplica e lavoro `webhook_event`. Spento (404) finche' Strava:Webhook non e' configurato.
builder.Services.AddStravaWebhook();

// I parser non hanno stato: si condividono tra le richieste (T08).
builder.Services.AddSingleton<IActivityFileParser, GpxParser>();
builder.Services.AddSingleton<IActivityFileParser, FitParser>();

// Opzioni dell'upload (Upload:MaxBytes, Upload:ParseTimeoutSeconds), validate all'avvio. I valori si leggono alla prima
// risoluzione (non qui): un override aggiunto dopo la registrazione (WebApplicationFactory) e' rispettato.
builder.Services.AddOptions<UploadOptions>()
    .BindConfiguration(UploadOptions.SectionName)
    .Validate(
        o => o.IsValid(),
        $"Upload: MaxBytes deve essere tra 1 e {UploadOptions.MaxBytesCeiling} e ParseTimeoutSeconds tra 1 e {UploadOptions.ParseTimeoutCeilingSeconds}.")
    .ValidateOnStart();

builder.Services.AddOpenApi(options => options.AddUploadRequestBody());

// /health/ready: solo il database. NATS non e' un controllo di prontezza (REQ-013).
builder.Services.AddHealthChecks()
    .AddCheck<DatabaseHealthCheck>("database", tags: [ServiceDefaultsExtensions.ReadyTag]);

var app = builder.Build();

// Stringa di connessione controllata subito (REQ-016), sull'host costruito, che vede anche gli override aggiunti dopo la registrazione.
if (args is ["migrate", ..] || !app.Environment.IsDevelopment())
{
    app.Configuration.RequireConfiguration("ConnectionStrings:Ingestion");
}

// `migrate` e `healthcheck` (DEC-006, DEC-015) finiscono qui: niente pipeline, endpoint, servizi in background né migrazione di Development.
if (await ServiceCommands.TryRunAsync(args, app, services =>
        services.GetRequiredService<IngestionDbContext>().MigrateUnderLock()) is { } exitCode)
{
    return exitCode;
}

// Migrazioni all'avvio SOLO in Development (REQ-024): negli altri ambienti si applicano con un processo dedicato.
if (app.Environment.IsDevelopment())
{
    using var scope = app.Services.CreateScope();
    scope.ServiceProvider.GetRequiredService<IngestionDbContext>().MigrateUnderLock();   // con un blocco consultivo (due o piu migrazioni): vedi il metodo

    app.MapOpenApi();   // /openapi/v1.json: documento dell'API, solo in sviluppo
}

app.MapServiceDefaults();
app.MapUploadEndpoint();
app.MapStravaSyncEndpoints();
app.MapStravaWebhookEndpoints();

app.Run();
return 0;

/// <summary>Punto d'ingresso reso visibile ai test di integrazione (<c>WebApplicationFactory&lt;Program&gt;</c>).</summary>
public partial class Program;
