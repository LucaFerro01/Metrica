using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;
using Metrica.Gateway;
using Metrica.ServiceDefaults;

// Content root = cartella dell'assembly: appsettings*.json (Kestrel solo su localhost:5080, rotte e cluster YARP) si leggono
// anche se il processo parte da un'altra cartella (`dotnet <dll>`); altrimenti Kestrel ricadrebbe su localhost:5000 o su ASPNETCORE_URLS.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

builder.AddServiceDefaults();

// BFF (DEC-002): sezioni Auth e Bff obbligatorie e valide (avvio fallito altrimenti), sessione in memoria, client OIDC riservato.
builder.AddBff();

// REQ-034: a livello Information YARP registra l'URL di destinazione, query string compresa, che puo' contenere dati personali.
// La regola e' di codice (dopo quelle di configurazione, che quindi non la riabilitano).
builder.Logging.AddFilter("Yarp.ReverseProxy", LogLevel.Warning);

// Opzioni validate all'avvio (chiave sconosciuta, valore non numerico o fuori intervallo = avvio fallito). Si leggono alla prima
// risoluzione: un override aggiunto dopo la registrazione (WebApplicationFactory) e' rispettato.
builder.Services.AddSingleton<WebhookRateLimiter>();
builder.Services.AddOptions<GatewayOptions>()
    // Prima del bind: con un valore semplice al posto dell'elenco l'errore del binder riporterebbe il valore.
    .Configure<IConfiguration>((_, configuration) => GatewayOptions.RequireTrustedProxiesAsList(configuration))
    .BindConfiguration(GatewayOptions.SectionName, binder => binder.ErrorOnUnknownConfiguration = true)
    .Validate(o => o.IsValid(), GatewayOptions.ValidationMessage)
    .Validate(o => o.AreTrustedProxiesValid(), GatewayOptions.TrustedProxiesValidationMessage)
    .ValidateOnStart();

// REQ-011: X-Forwarded-For e X-Forwarded-Proto solo dai proxy di Gateway:TrustedProxies.
builder.Services.AddTrustedProxies();
// Il middleware di ASP.NET a Debug nomina l'indirizzo dei chiamanti non fidati: nei log non deve comparire.
builder.Logging.AddFilter("Microsoft.AspNetCore.HttpOverrides.ForwardedHeadersMiddleware", LogLevel.Information);

// Limite globale del corpo di Kestrel (Upload:MaxBytes di ingestion + 1 MiB di overhead multipart): per i corpi chunked, senza
// Content-Length, e' Kestrel a interrompere la lettura oltre il limite. Per quelli con Content-Length vedi RequestBodyLimitMiddleware.
builder.Services.AddOptions<KestrelServerOptions>()
    .Configure<IOptions<GatewayOptions>>((kestrel, gateway) => kestrel.Limits.MaxRequestBodySize = gateway.Value.MaxRequestBodyBytes);

// Il gateway non ha database ne' controlli di prontezza propri: /health/ready di ServiceDefaults, senza controlli, risponde 200.
builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
    .AddTransforms(IdentityBoundary.AddTransforms)
    .AddTransforms(CredentialBoundary.AddTransforms)
    .AddTransforms(TrustedProxies.AddTransforms);

var app = builder.Build();

// `healthcheck` (DEC-015) finisce qui, senza pipeline né servizi in background; il gateway non ha database, quindi `migrate` fallisce.
if (await ServiceCommands.TryRunAsync(args, app, migrate: null) is { } exitCode)
{
    return exitCode;
}

// Proxy attendibili: prima di tutto il resto, che deve vedere l'indirizzo e lo schema del client. Senza proxy non fa nulla.
app.UseTrustedProxies();

// CSRF (DEC-011): per primo tra i controlli, prima di limite del corpo, autenticazione ed endpoint (anche /api/bff/logout e /api/identity/*).
app.UseMiddleware<CsrfMiddleware>();

// Blocco dei percorsi interni di identity e degli endpoint OIDC non pubblici (DEC-016): dopo il CSRF, prima di YARP.
app.UseMiddleware<InternalPathBlockMiddleware>();

// Rotta pubblica del webhook di Strava (DEC-003): limite di frequenza e di corpo propri; il percorso (con il segreto) non si registra.
app.UseMiddleware<WebhookMiddleware>();
app.UseMiddleware<RequestBodyLimitMiddleware>();

// Il parametro userId del client non deve arrivare ai backend (REQ-021): si toglie prima di YARP, sulla stringa grezza,
// cosi' gli altri parametri non vengono ricodificati.
app.Use((context, next) =>
{
    context.Request.QueryString = IdentityBoundary.RemoveUserIdParameter(context.Request.QueryString);
    return next(context);
});

// Autenticazione dopo i middleware esistenti (limite del corpo, userId): gestisce anche il ritorno OIDC /api/bff/signin-oidc.
app.UseAuthentication();

// Le rotte dei servizi dichiarano la politica `session`: senza sessione 401 a corpo vuoto, mai un redirect.
app.UseAuthorization();

app.MapServiceDefaults();
app.MapBff();
app.MapMapFiles();
app.MapReverseProxy();

app.Run();
return 0;

/// <summary>Punto d'ingresso reso visibile ai test di integrazione (<c>WebApplicationFactory&lt;Program&gt;</c>).</summary>
public partial class Program;
