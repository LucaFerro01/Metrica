using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Metrica.Activities;
using Metrica.Contracts;
using Metrica.Messaging;
using Metrica.ServiceDefaults;
using StreamWriter = Metrica.Activities.StreamWriter;   // senza alias: ambiguo con System.IO.StreamWriter (using impliciti)

// Content root = cartella dell'assembly: appsettings*.json (Kestrel solo su 127.0.0.1:5082) si leggono anche se il
// processo parte da un'altra cartella (`dotnet <dll>`); altrimenti Kestrel ricadrebbe su localhost:5000 o su ASPNETCORE_URLS.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

builder.AddServiceDefaults();
builder.AddServiceAuthentication(ApiAudiences.Activities);   // token firmati da identity; identita' fissa solo con Dev:UserId in Development (DEC-008)

builder.Services.AddNatsMessaging(builder.Configuration);

// La stringa di connessione si legge alla prima risoluzione del contesto (non qui), cosi' un override aggiunto dopo
// la registrazione (ad esempio dalle WebApplicationFactory) e' rispettato. Nessun logging dei dati sensibili (REQ-034).
builder.Services.AddDbContext<ActivitiesDbContext>((services, options) =>
    ActivitiesDbContext.Configure(
        options,
        services.GetRequiredService<IConfiguration>().GetConnectionString("Activities")
            ?? throw new InvalidOperationException("Manca la stringa di connessione 'ConnectionStrings:Activities'.")));

// Outbox e relay verso NATS: gli eventi sulle attivita' (ActivityStored, ActivityUpdated, ActivityRemoved) si scrivono nella
// stessa transazione della modifica. Senza AddOutbox IOutbox non e' registrato; senza il relay gli eventi non partirebbero mai.
builder.Services.AddOutbox<ActivitiesDbContext>();
builder.Services.AddOutboxRelay<ActivitiesDbContext>();

// Orologio degli eventi pubblicati (sostituibile nei test) e pubblicatore, che legge anche lo stream dalla stessa connessione.
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddScoped<ActivityEventPublisher>();

// Scrive i punti dello stream con COPY binario nella connessione e nella transazione correnti del contesto: nello scope
// di un messaggio (T12) inbox, gestore e punti si confermano o si annullano insieme.
builder.Services.AddScoped<StreamWriter>();

// Consumatore durevole di ActivityImported (T12): opzioni lette ORA da builder.Configuration (vedi ActivityImportedConsumer).
builder.Services.AddEventConsumer<ActivitiesDbContext, ActivityImported, ActivityImportedHandler>(
    ActivityImportedConsumer.CreateOptions(builder.Configuration));

// Cancellazione di una attivita' e revoca di una fonte (T05): consumatori durevoli propri, stessa forma di opzioni
// (sezioni Consumers:ActivityDeleted e Consumers:ActivitySourceRevoked, chiavi sconosciute rifiutate all'avvio).
builder.Services.AddEventConsumer<ActivitiesDbContext, ActivityDeleted, ActivityDeletedHandler>(
    ActivityDeletedConsumer.CreateOptions(builder.Configuration));
builder.Services.AddEventConsumer<ActivitiesDbContext, ActivitySourceRevoked, ActivitySourceRevokedHandler>(
    ActivitySourceRevokedConsumer.CreateOptions(builder.Configuration));

// /health/ready: solo il database. NATS non e' un controllo di prontezza (REQ-013).
builder.Services.AddHealthChecks()
    .AddCheck<DatabaseHealthCheck>("database", tags: [ServiceDefaultsExtensions.ReadyTag]);

// API di lettura (T13): opzioni validate all'avvio (chiave sconosciuta, valore non numerico o fuori intervallo = avvio fallito).
// Si leggono alla prima risoluzione: un override aggiunto dopo la registrazione (WebApplicationFactory) e' rispettato.
builder.Services.AddOptions<ActivitiesApiOptions>()
    .BindConfiguration(ActivitiesApiOptions.SectionName, binder => binder.ErrorOnUnknownConfiguration = true)
    .Validate(o => o.IsValid(), ActivitiesApiOptions.ValidationMessage)
    .ValidateOnStart();
builder.Services.AddScoped<ActivityStreamReader>();

// Ripubblicazione dello storico (REQ-004, DEC-005): spenta di default (Republish:Enabled). Il servizio e' sempre registrato e legge le opzioni alla
// partenza: spento termina subito senza toccare il database. Chiavi sconosciute e valori non validi fanno fallire l'avvio.
builder.Services.AddSingleton<IValidateOptions<RepublishOptions>, RepublishOptionsValidator>();
builder.Services.AddOptions<RepublishOptions>()
    .BindConfiguration(RepublishOptions.SectionName, binder => binder.ErrorOnUnknownConfiguration = true)
    .ValidateOnStart();
builder.Services.AddScoped<RepublishRunner>();
builder.Services.AddHostedService<RepublishService>();

// JSON delle API (e quindi dello schema OpenAPI) come i contratti: Sport e' "run" e non "Run" o 0 (DEC-005); numeri solo come
// numeri (le opzioni web predefinite accettano anche stringhe e lo schema diventerebbe "number | string" nel client generato).
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
});

builder.Services.AddOpenApi(options => options.AddActivityApiDocument());

var app = builder.Build();

// Stringa di connessione controllata subito (REQ-016), sull'host costruito, che vede anche gli override aggiunti dopo la registrazione.
if (args is ["migrate", ..] || !app.Environment.IsDevelopment())
{
    app.Configuration.RequireConfiguration("ConnectionStrings:Activities");
}

// `migrate` e `healthcheck` (DEC-006, DEC-015) finiscono qui: niente pipeline, endpoint, servizi in background né migrazione di Development.
if (await ServiceCommands.TryRunAsync(args, app, services =>
        services.GetRequiredService<ActivitiesDbContext>().MigrateUnderLock()) is { } exitCode)
{
    return exitCode;
}

// Migrazioni all'avvio SOLO in Development (REQ-024): negli altri ambienti si applicano con un processo dedicato.
if (app.Environment.IsDevelopment())
{
    using var scope = app.Services.CreateScope();
    scope.ServiceProvider.GetRequiredService<ActivitiesDbContext>().MigrateUnderLock();   // con un blocco consultivo: vedi il metodo

    app.MapOpenApi();   // /openapi/v1.json: documento dell'API, solo in sviluppo
}

app.MapServiceDefaults();
app.MapActivityEndpoints();   // in tutti gli ambienti; fuori da Development lo schema Deny risponde 401

app.Run();
return 0;

/// <summary>Punto d'ingresso reso visibile ai test di integrazione (<c>WebApplicationFactory&lt;Program&gt;</c>).</summary>
public partial class Program;
