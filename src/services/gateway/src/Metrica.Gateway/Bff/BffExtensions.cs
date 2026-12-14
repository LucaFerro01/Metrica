using System.Net;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Metrica.ServiceDefaults;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Metrica.Gateway;

/// <summary>Cookie che si rifa' alla richiesta, ma riconosce anche <c>X-Forwarded-Proto: https</c> di un proxy locale e l'origine pubblica https.</summary>
/// <remarks>
/// Non si usa il middleware delle intestazioni inoltrate: riscriverebbe lo schema della richiesta anche per YARP (che inoltra
/// <c>X-Forwarded-Proto</c> ai servizi) e cambierebbe il confine di sicurezza sulle intestazioni. L'intestazione conta solo se
/// il chiamante diretto e' un indirizzo di loopback (il proxy di sviluppo o un terminatore TLS sulla stessa macchina).
/// </remarks>
internal sealed class BffCookieBuilder(bool publicOriginIsHttps) : CookieBuilder
{
    public override CookieOptions Build(HttpContext context, DateTimeOffset expiresFrom)
    {
        var options = base.Build(context, expiresFrom);
        options.Secure |= publicOriginIsHttps || IsForwardedHttps(context);
        return options;
    }

    private static bool IsForwardedHttps(HttpContext context)
    {
        var peer = context.Connection.RemoteIpAddress;
        if (peer is null || !IPAddress.IsLoopback(peer))
        {
            return false;
        }

        var value = context.Request.Headers["X-Forwarded-Proto"].ToString();
        var first = value.Split(',', 2)[0].Trim();
        return string.Equals(first, "https", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Sessione BFF del gateway: client OIDC riservato, cookie con identificativo casuale, token solo sul server.</summary>
internal static class BffExtensions
{
    public const string SessionCookieName = "metrica.session";
    public const string CookieScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    public const string OidcScheme = "oidc";

    /// <summary>Politica delle rotte dei servizi (<c>AuthorizationPolicy</c> nel file di YARP): serve una sessione valida.</summary>
    public const string SessionPolicy = "session";
    public const string ProblemTypeInvalidNext = "urn:metrica:problem:invalid-next";

    private const string Scopes = "openid profile offline_access activities ingestion analytics training-plan";

    public static WebApplicationBuilder AddBff(this WebApplicationBuilder builder)
    {
        var development = builder.Environment.IsDevelopment();
        var bff = BffOptions.Load(builder.Configuration);
        var auth = AuthOptions.Load(builder.Configuration, development)
            ?? throw new InvalidOperationException(
                $"La configurazione '{AuthOptions.SectionName}' e obbligatoria ('{AuthOptions.SectionName}:{nameof(AuthOptions.Issuer)}' e " +
                $"'{AuthOptions.SectionName}:{nameof(AuthOptions.BackchannelAddress)}').");

        var services = builder.Services;
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(bff);
        services.AddSingleton(auth);

        // Un solo gestore delle chiavi, con il suo client HTTP (niente IHttpClientFactory: registrerebbe gli indirizzi nei log).
        services.AddSingleton(provider => new JwksConfigurationManager(
            auth,
            JwksConfigurationManager.CreateHttpClient(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILoggerFactory>().CreateLogger<JwksConfigurationManager>(),
            disposeHttpClient: true));
        services.AddSingleton(provider => new BffOidcConfigurationManager(auth, provider.GetRequiredService<JwksConfigurationManager>()));
        services.AddSingleton(provider => new SessionStore(bff, provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton(provider => new OidcBackchannel(
            bff,
            provider.GetRequiredService<BffOidcConfigurationManager>(),
            OidcBackchannel.CreateClient(auth),
            provider.GetRequiredService<ILoggerFactory>().CreateLogger<OidcBackchannel>()));
        services.AddSingleton<ISessionTokenProvider>(provider => new SessionTokenProvider(
            provider.GetRequiredService<SessionStore>(),
            provider.GetRequiredService<OidcBackchannel>(),
            bff,
            provider.GetRequiredService<TimeProvider>()));

        var publicOriginIsHttps = new Uri(bff.PublicOrigin!).Scheme == Uri.UriSchemeHttps;

        if (!development && !publicOriginIsHttps)
        {
            services.AddHostedService<InsecurePublicOriginWarning>();
        }

        services.AddAuthentication(options =>
            {
                options.DefaultScheme = CookieScheme;
                options.DefaultChallengeScheme = CookieScheme;
            })
            .AddCookie(CookieScheme, options =>
            {
                options.Cookie = new BffCookieBuilder(publicOriginIsHttps)
                {
                    Name = SessionCookieName,
                    HttpOnly = true,
                    SameSite = SameSiteMode.Lax,
                    SecurePolicy = CookieSecurePolicy.SameAsRequest,
                    Path = "/",
                    IsEssential = true,
                    MaxAge = TimeSpan.FromDays(bff.Session.AbsoluteDays),
                };
                options.ExpireTimeSpan = TimeSpan.FromDays(bff.Session.AbsoluteDays);
                options.SlidingExpiration = false; // scadenza assoluta (DEC-010)
                options.TicketDataFormat = new SessionIdDataFormat();

                // Mai un redirect verso una pagina di accesso del gateway: senza sessione l'API risponde 401/403 (T09).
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
            .AddOpenIdConnect(OidcScheme, options =>
            {
                options.SignInScheme = CookieScheme;
                options.ClientId = bff.ClientId;
                options.ClientSecret = bff.ClientSecret;
                options.ResponseType = OpenIdConnectResponseType.Code;
                options.ResponseMode = OpenIdConnectResponseMode.Query;
                options.UsePkce = true;
                options.SaveTokens = true; // verso lo store: SessionStore li sposta in SessionTokens
                options.GetClaimsFromUserInfoEndpoint = false;
                options.MapInboundClaims = false;
                options.DisableTelemetry = true;
                options.CallbackPath = BffOptions.CallbackPath;
                options.Scope.Clear();
                foreach (var scope in Scopes.Split(' '))
                {
                    options.Scope.Add(scope);
                }

                options.TokenValidationParameters = new TokenValidationParameters
                {
                    NameClaimType = "name",
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                    RequireSignedTokens = true,
                };

                // DEC-017: SameSite=Lax e Secure secondo la richiesta (i predefiniti SameSite=None sono scartati da http://localhost).
                options.CorrelationCookie = new BffCookieBuilder(publicOriginIsHttps)
                {
                    Name = ".AspNetCore.Correlation." + OidcScheme + ".",
                    MaxAge = options.RemoteAuthenticationTimeout,
                    SameSite = SameSiteMode.Lax,
                    HttpOnly = true,
                    SecurePolicy = CookieSecurePolicy.SameAsRequest,
                    IsEssential = true,
                };
                options.NonceCookie = new BffCookieBuilder(publicOriginIsHttps)
                {
                    Name = ".AspNetCore.OpenIdConnect.Nonce.",
                    MaxAge = options.RemoteAuthenticationTimeout,
                    SameSite = SameSiteMode.Lax,
                    HttpOnly = true,
                    SecurePolicy = CookieSecurePolicy.SameAsRequest,
                    IsEssential = true,
                };

                options.Events.OnRedirectToIdentityProvider = context =>
                {
                    // DEC-017: il redirect_uri viene dalla configurazione, mai dall'Host della richiesta.
                    context.ProtocolMessage.RedirectUri = bff.RedirectUri;
                    return Task.CompletedTask;
                };
                options.Events.OnTicketReceived = context =>
                {
                    // In sessione restano solo `sub` (UUID, come lo vogliono i servizi) e `name`: il resto dell'id_token no.
                    var sub = context.Principal?.FindFirst("sub")?.Value;
                    if (!Guid.TryParse(sub, out var userId) || userId == Guid.Empty)
                    {
                        // Fail() non basta: il gestore remoto lo ignora e apre comunque la sessione con il principal originale.
                        // Si chiude la risposta qui, senza sessione, con lo stesso esito di ogni altro rifiuto.
                        context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                            .CreateLogger("Metrica.Gateway.Bff")
                            .LogWarning("Accesso OIDC non riuscito ({ErrorType}).", "SubjectNotValid");
                        context.HandleResponse();
                        context.Response.Redirect("/");
                        return Task.CompletedTask;
                    }

                    // Solo dopo la validazione di `sub` (un id_token difettoso non deve toccare la sessione esistente): un cookie di sessione preesistente (login ripetuto) non resta orfano: la vecchia sessione si rimuove, l'id e' nuovo.
                    // Il suo refresh token NON si revoca (vedi README).
                    if (SessionKey.TryParse(context.Request.Cookies[SessionCookieName], out var previous))
                    {
                        context.HttpContext.RequestServices.GetRequiredService<SessionStore>().Remove(previous);
                    }

                    var identity = new ClaimsIdentity(OidcScheme, "name", ClaimsIdentity.DefaultRoleClaimType);
                    identity.AddClaim(new Claim("sub", userId.ToString()));
                    identity.AddClaim(new Claim("name", context.Principal!.FindFirst("name")?.Value ?? string.Empty));
                    context.Principal = new ClaimsPrincipal(identity);
                    return Task.CompletedTask;
                };
                options.Events.OnRemoteFailure = context =>
                {
                    // Nessun dettaglio nei log (potrebbe riportare parametri della risposta) e nessuna pagina d'errore con eccezioni.
                    context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                        .CreateLogger("Metrica.Gateway.Bff")
                        .LogWarning("Accesso OIDC non riuscito ({ErrorType}).", context.Failure?.GetType().Name ?? "sconosciuto");
                    context.HandleResponse();
                    context.Response.Redirect("/");
                    return Task.CompletedTask;
                };
            });

        services.AddAuthorization(options => options.AddPolicy(
            SessionPolicy,
            policy => policy.AddAuthenticationSchemes(CookieScheme).RequireAuthenticatedUser()));

        services.AddOptions<CookieAuthenticationOptions>(CookieScheme)
            .Configure<SessionStore, TimeProvider>((options, store, time) =>
            {
                options.SessionStore = store;
                options.TimeProvider = time;
            });
        services.AddOptions<OpenIdConnectOptions>(OidcScheme)
            .Configure<BffOidcConfigurationManager, TimeProvider>((options, configuration, time) =>
            {
                options.ConfigurationManager = configuration;
                options.TimeProvider = time;
                options.BackchannelHttpHandler = OidcBackchannel.CreateHandler(auth);
            });

        return builder;
    }

    /// <summary>Endpoint del BFF. Il ritorno <c>/api/bff/signin-oidc</c> e' gestito dal middleware di autenticazione.</summary>
    public static IEndpointRouteBuilder MapBff(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/bff/login", async (HttpContext context, string? next) =>
        {
            var target = string.IsNullOrEmpty(next) ? "/" : next;
            if (!LocalPath.IsValid(target))
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Percorso di ritorno non valido.",
                    type: ProblemTypeInvalidNext);
            }

            await context.ChallengeAsync(OidcScheme, new AuthenticationProperties { RedirectUri = target });
            return Results.Empty;
        }).ExcludeFromDescription();

        app.MapGet("/api/bff/session", async (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var result = await context.AuthenticateAsync(CookieScheme);
            var sub = result.Principal?.FindFirst("sub")?.Value;
            if (!result.Succeeded || sub is null)
            {
                return Results.StatusCode(StatusCodes.Status401Unauthorized);
            }

            return Results.Json(new SessionInfo(sub, result.Principal!.FindFirst("name")?.Value ?? string.Empty));
        }).ExcludeFromDescription();

        app.MapPost("/api/bff/logout", async (HttpContext context, SessionStore sessions, OidcBackchannel backchannel) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (SessionKey.TryParse(context.Request.Cookies[SessionCookieName], out var key) && sessions.Find(key) is { } entry)
            {
                // Il logout non dipende da RequestAborted: se il client abortisce a meta' la sessione va rimossa comunque. Se un rinnovo
                // e' in corso si attende (al massimo il suo timeout): il refresh token da revocare e' l'ultimo emesso.
                var acquired = await entry.RefreshGate.WaitAsync(TimeSpan.FromSeconds(15), CancellationToken.None);
                if (!acquired)
                {
                    // Nessun dato: il refresh token non viene revocato (resta valido fino alla scadenza), la sessione si rimuove comunque.
                    context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Metrica.Gateway.Bff")
                        .LogWarning("Logout senza revoca: rinnovo in corso oltre l'attesa massima.");
                }

                try
                {
                    if (acquired && entry.Tokens.RefreshToken is { } refresh)
                    {
                        await backchannel.RevokeAsync(refresh); // un errore e' tollerato e registrato senza dati
                    }
                }
                finally
                {
                    sessions.Remove(key);
                    if (acquired)
                    {
                        entry.RefreshGate.Release();
                    }
                }
            }

            await context.SignOutAsync(CookieScheme); // cancella il cookie
            return Results.NoContent();
        }).ExcludeFromDescription();

        return app;
    }

    internal sealed record SessionInfo(string UserId, string DisplayName);
}

/// <summary>Avviso all'avvio: fuori da Development con `Bff:PublicOrigin` http il cookie di sessione non e' Secure (salvo richieste https o `X-Forwarded-Proto` da loopback). Nessun valore nel messaggio.</summary>
internal sealed class InsecurePublicOriginWarning(ILoggerFactory loggers) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        loggers.CreateLogger("Metrica.Gateway.Bff").LogWarning(
            "'{Key}' non e' https fuori da Development: il cookie di sessione non sara' Secure (salvo richieste https o X-Forwarded-Proto da loopback).",
            "Bff:PublicOrigin");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Percorsi di ritorno ammessi: solo locali (nessun redirect verso un altro sito).</summary>
internal static class LocalPath
{
    private const int MaxLength = 2048;

    public static bool IsValid(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength || value[0] != '/')
        {
            return false;
        }

        // "//host" e "/\host" sono URL relativi allo schema; i caratteri di controllo (tab, a capo) li toglie il browser
        // e trasformerebbero "/<tab>/host" in "//host".
        if (value.Length > 1 && (value[1] == '/' || value[1] == '\\'))
        {
            return false;
        }

        return !value.Any(char.IsControl);
    }
}
