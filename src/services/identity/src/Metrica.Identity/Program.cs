using Microsoft.EntityFrameworkCore;
using Metrica.Identity;
using Metrica.Messaging;
using Metrica.ServiceDefaults;

// Content root = cartella dell'assembly: appsettings*.json (Kestrel solo su 127.0.0.1:5083) si leggono anche se il
// processo parte da un'altra cartella (`dotnet <dll>`); altrimenti Kestrel ricadrebbe su localhost:5000 o su ASPNETCORE_URLS.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

builder.AddServiceDefaults();

builder.Services.AddNatsMessaging(builder.Configuration);

// La stringa di connessione si legge alla prima risoluzione del contesto (non qui), cosi' un override aggiunto dopo
// la registrazione (ad esempio dalle WebApplicationFactory) e' rispettato. Nessun logging dei dati sensibili.
builder.Services.AddDbContext<IdentityDbContext>((services, options) =>
{
    var connectionString = services.GetRequiredService<IConfiguration>().GetConnectionString("Identity");
    IdentityDbContext.Configure(
        options,
        string.IsNullOrWhiteSpace(connectionString)
            ? throw new InvalidOperationException("Manca la stringa di connessione 'ConnectionStrings:Identity'.")
            : connectionString);
});

builder.Services.AddOutbox<IdentityDbContext>();
builder.Services.AddOutboxRelay<IdentityDbContext>();

// Opzioni `Identity:*`, cifratura dei token (DEC-004) e fiducia negli indirizzi inoltrati (DEC-015).
builder.Services.AddIdentityConfiguration();

// ASP.NET Core Identity (senza ruoli), cookie `metrica.identity`, limitazione per indirizzo e per endpoint (T05).
builder.Services.AddAccounts();

// Server OAuth/OIDC (OpenIddict): codice con PKCE, refresh token con rotazione, chiavi e client del gateway (T06).
builder.Services.AddOidcServer();

// Accesso con Strava: opzioni `Strava:*`, gestore OAuth, cookie esterno, token cifrati ed eventi (T07).
builder.Services.AddStravaLogin();

if (builder.Environment.IsDevelopment())
{
    // Chiavi di sviluppo generate una volta FUORI dal repository (DEC-004); mai registrato negli altri ambienti.
    // Se il binario sta in un checkout git, la cartella delle chiavi non puo' mai finire in quel repository.
    builder.Services.AddSingleton(_ => DevelopmentKeyStore.CreateForHost(AppContext.BaseDirectory));
}

builder.Services.AddOpenApi();

// /health/ready: solo il database. NATS non e' un controllo di prontezza.
builder.Services.AddHealthChecks()
    .AddCheck<DatabaseHealthCheck>("database", tags: [ServiceDefaultsExtensions.ReadyTag]);

var app = builder.Build();

// Stringa di connessione controllata subito (REQ-016), sull'host costruito, che vede anche gli override aggiunti dopo la registrazione.
if (args is ["migrate", ..] || !app.Environment.IsDevelopment())
{
    app.Configuration.RequireConfiguration("ConnectionStrings:Identity");
}

// `migrate` e `healthcheck` (DEC-006, DEC-015) finiscono qui: niente pipeline, endpoint, servizi in background né migrazione di Development.
if (await ServiceCommands.TryRunAsync(args, app, services =>
        services.GetRequiredService<IdentityDbContext>().MigrateUnderLock()) is { } exitCode)
{
    return exitCode;
}

// Primo della pipeline: l'indirizzo e lo schema del chiamante veri servono a tutto cio' che viene dopo (limitazione per
// indirizzo, cookie Secure). Si fida solo dei proxy configurati (IdentityConfigurationExtensions).
app.UseForwardedHeaders();

// Le risposte di identity (profilo, errori) non si conservano in nessuna cache del browser o dei proxy.
app.Use((context, next) =>
{
    context.Response.OnStarting(
        static state =>
        {
            ((HttpContext)state).Response.Headers.CacheControl = "no-store";
            return Task.CompletedTask;
        },
        context);
    return next(context);
});

// Errori in ProblemDetails senza mai riportare l'input (corpo malformato -> 400, guasti -> 500 con il solo tipo nel log).
app.UseMiddleware<ProblemExceptionMiddleware>();

// La limitazione usa l'indirizzo gia' corretto da UseForwardedHeaders e sta prima dell'autenticazione e degli endpoint.
app.UseRateLimiter();

// Tetto delle richieste client_credentials a /connect/token per client e indirizzo (T03): prima di OpenIddict, quindi conta anche
// i tentativi con il segreto sbagliato.
app.UseMiddleware<ClientCredentialsRateLimitMiddleware>();
app.UseAuthentication();
app.UseAuthorization();

// Migrazioni all'avvio SOLO in Development: negli altri ambienti si applicano con un processo dedicato.
if (app.Environment.IsDevelopment())
{
    using var scope = app.Services.CreateScope();
    scope.ServiceProvider.GetRequiredService<IdentityDbContext>().MigrateUnderLock();

    app.MapOpenApi();   // /openapi/v1.json: documento dell'API, solo in sviluppo
}

app.MapServiceDefaults();
app.MapAccountEndpoints();
app.MapOidcEndpoints();
app.MapStravaEndpoints();
app.MapStravaInternalEndpoints();

app.Run();
return 0;

/// <summary>Punto d'ingresso reso visibile ai test di integrazione (<c>WebApplicationFactory&lt;Program&gt;</c>).</summary>
public partial class Program;
