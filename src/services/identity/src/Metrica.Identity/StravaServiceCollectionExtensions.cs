using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.Extensions.Options;

namespace Metrica.Identity;

/// <summary>
/// Registrazione dell'accesso con Strava (T07, DEC-005, DEC-017): opzioni <c>Strava:*</c>, cookie esterno
/// <c>metrica.external</c>, schema OAuth <c>Strava</c> con <see cref="StravaOAuthHandler"/> e servizi di persistenza.
/// Lo schema c'e' SEMPRE (il gestore di autenticazione risolve le opzioni di ogni schema a ogni richiesta e quelle OAuth non
/// ammettono un <c>ClientId</c> vuoto): senza credenziali ha valori segnaposto e il gestore non risponde a nulla.
/// Come il resto del servizio, la configurazione si legge alla prima risoluzione, non alla registrazione.
/// </summary>
internal static class StravaServiceCollectionExtensions
{
    /// <summary>Nome dello schema OAuth (e provider di <c>user_logins</c>).</summary>
    internal const string Scheme = "Strava";

    /// <summary>Schema e nome del cookie esterno (DEC-017): schema di accesso del gestore OAuth, mai usato per i token.</summary>
    internal const string ExternalCookieScheme = "metrica.external";

    internal const string CallbackPath = "/external/strava/callback";

    /// <summary>Durata del cookie esterno.</summary>
    internal static readonly TimeSpan ExternalCookieLifetime = TimeSpan.FromMinutes(10);

    /// <summary>Valore segnaposto di <c>ClientId</c> e <c>ClientSecret</c> quando Strava non e' configurato (mai inviato a nessuno).</summary>
    private const string Placeholder = "not-configured";

    internal static IServiceCollection AddStravaLogin(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<StravaOptions>()
            .Configure<IConfiguration>((options, configuration) => StravaOptions.Bind(configuration, options))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<StravaOptions>, StravaOptionsValidator>();

        services.AddScoped<StravaAccounts>();
        services.AddSingleton<StravaRefreshClient>();   // un solo HttpClient per il rinnovo dei token (T02)
        services.AddScoped<StravaTokenService>();
        services.AddScoped<StravaOAuthEvents>();
        services.AddHostedService<StravaStartupLog>();

        services.AddAuthentication()
            .AddCookie(ExternalCookieScheme, options =>
            {
                options.Cookie.Name = ExternalCookieScheme;
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                options.ExpireTimeSpan = ExternalCookieLifetime;
                options.SlidingExpiration = false;

                // Mai una sessione di accesso: nessun reindirizzamento, 401 e basta.
                options.Events.OnRedirectToLogin = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                };
                options.Events.OnRedirectToAccessDenied = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                };
            })
            .AddOAuth<OAuthOptions, StravaOAuthHandler>(Scheme, "Strava", options =>
            {
                options.SignInScheme = ExternalCookieScheme;
                options.CallbackPath = CallbackPath;
                options.UsePkce = false;       // non documentato da Strava (DEC-005); `state` si'
                options.SaveTokens = false;    // i token non restano in nessun cookie: li salva cifrati il servizio
                options.Scope.Clear();
                options.Scope.Add(StravaOptions.RequestedScope);   // UNICA voce: Strava vuole i valori separati da virgola
                options.BackchannelTimeout = TimeSpan.FromSeconds(10);
                options.BackchannelHttpHandler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };

                // Default del framework: SameSite=None e Secure=Always, scartati dal browser su http://localhost (DEC-017).
                // Il nome e' parte del contratto con il gateway: CredentialBoundary inoltra a identity solo i cookie che iniziano con
                // ".AspNetCore.Correlation.Strava." (trovato da T11: con un altro nome il ritorno da Strava falliva sempre).
                options.CorrelationCookie.Name = ".AspNetCore.Correlation.Strava.";
                options.CorrelationCookie.HttpOnly = true;
                options.CorrelationCookie.SameSite = SameSiteMode.Lax;
                options.CorrelationCookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;

                options.EventsType = typeof(StravaOAuthEvents);
            });

        // Client e indirizzi dalla configurazione, alla prima risoluzione (l'avvio li ha gia' validati).
        services.AddOptions<OAuthOptions>(Scheme)
            .Configure<IOptions<StravaOptions>, OidcSettings>((oauth, strava, oidc) =>
            {
                // Il cookie di correlazione ha il percorso che il BROWSER usa per il ritorno: con il prefisso pubblico (Auth:Issuer,
                // es. /api/identity) davanti al callback. Il framework userebbe il solo CallbackPath (identity non vede il prefisso,
                // tolto dal gateway) e il browser non rimanderebbe mai il cookie: ogni ritorno da Strava fallirebbe (trovato da T11).
                oauth.CorrelationCookie.Path = oidc.IssuerPath + CallbackPath;
                var value = strava.Value;
                oauth.ClientId = value.IsConfigured ? value.ClientId!.Trim() : Placeholder;
                oauth.ClientSecret = value.IsConfigured ? value.ClientSecret!.Trim() : Placeholder;
                oauth.AuthorizationEndpoint = value.AuthorizationEndpoint;
                oauth.TokenEndpoint = value.TokenEndpoint;
            });

        return services;
    }

    /// <summary>
    /// Registra all'avvio se l'accesso con Strava e' disponibile e, se manca una sola credenziale, QUALE: solo il nome della
    /// chiave, mai un valore. Non e' un errore (REQ-013).
    /// </summary>
    private sealed class StravaStartupLog(IOptions<StravaOptions> options, ILogger<Strava> logger) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            var value = options.Value;
            if (value.IsConfigured)
            {
                logger.LogInformation("Accesso con Strava disponibile.");
            }
            else if (!string.IsNullOrWhiteSpace(value.ClientId) != !string.IsNullOrWhiteSpace(value.ClientSecret))
            {
                logger.LogWarning(
                    "Accesso con Strava non disponibile: manca '{MissingKey}'.",
                    string.IsNullOrWhiteSpace(value.ClientId) ? "Strava:ClientId" : "Strava:ClientSecret");
            }
            else
            {
                logger.LogInformation("Accesso con Strava non disponibile: 'Strava:ClientId' e 'Strava:ClientSecret' non configurati.");
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
