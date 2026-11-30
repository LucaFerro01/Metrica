using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Metrica.Identity;

/// <summary>
/// Registrazione di ASP.NET Core Identity (senza ruoli), del cookie di sessione di <c>identity</c> e della limitazione delle
/// richieste degli endpoint degli account (T05).
/// </summary>
internal static class AccountServiceCollectionExtensions
{
    /// <summary>Nome del cookie di sessione di identity (DEC-003, DEC-010).</summary>
    internal const string CookieName = "metrica.identity";

    /// <summary>Durata scorrevole del cookie e della sessione di identity (DEC-010).</summary>
    internal static readonly TimeSpan CookieLifetime = TimeSpan.FromDays(14);

    internal const string RegisterRateLimitPolicy = "register";
    internal const string LoginRateLimitPolicy = "login";

    /// <summary>Politica di <c>POST /account/password</c> e <c>POST /account/credentials</c>: un contatore proprio, condiviso dai due.</summary>
    internal const string PasswordRateLimitPolicy = "password";

    private static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(1);

    /// <summary>
    /// <c>AddIdentityCore&lt;AppUser&gt;</c> con password 12-128 senza regole di composizione, unicita' dell'email garantita
    /// dall'applicazione e dall'indice (<c>RequireUniqueEmail</c> falso: altrimenti lo <c>UserValidator</c> rifiuterebbe l'email
    /// nulla degli account nati da Strava, DEC-013), blocco da <c>Identity:Lockout</c>, hasher predefinito, nessun invio di
    /// email; cookie <c>metrica.identity</c>; limitazione per indirizzo e per endpoint; <see cref="ITokenRevocation"/> vuota.
    /// </summary>
    internal static IServiceCollection AddAccounts(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);

        services.AddIdentityCore<AppUser>(options =>
            {
                options.Password.RequiredLength = PasswordPolicy.MinLength;
                options.Password.RequireDigit = false;
                options.Password.RequireLowercase = false;
                options.Password.RequireUppercase = false;
                options.Password.RequireNonAlphanumeric = false;
                options.Password.RequiredUniqueChars = 1;

                options.User.RequireUniqueEmail = false;
                options.Lockout.AllowedForNewUsers = true;
                options.SignIn.RequireConfirmedEmail = false;
                options.SignIn.RequireConfirmedAccount = false;
            })
            .AddEntityFrameworkStores<IdentityDbContext>()
            .AddSignInManager()
            .AddPasswordValidator<MaxLengthPasswordValidator>();

        // Soglia e durata del blocco da `Identity:Lockout` (letti alla prima risoluzione, come le altre opzioni).
        services.AddOptions<IdentityOptions>()
            .Configure<IOptions<IdentityServiceOptions>>((identity, service) =>
            {
                identity.Lockout.MaxFailedAccessAttempts = service.Value.Lockout.MaxFailedAttempts;
                identity.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(service.Value.Lockout.Minutes);
            });

        services.AddAuthentication(IdentityConstants.ApplicationScheme)
            .AddCookie(IdentityConstants.ApplicationScheme, ConfigureCookie);
        services.AddAuthorization();

        // Gli errori di binding del corpo (JSON non valido, tipo di contenuto errato) diventano eccezioni e non risposte vuote:
        // li trasforma in `malformed-request` ProblemExceptionMiddleware.
        services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);

        services.TryAddScoped<ITokenRevocation, NoOpTokenRevocation>();

        services.AddSingleton<LoginTimingEqualizer>();
        services.AddHostedService<LoginTimingWarmup>();

        services.AddRateLimiter(ConfigureRateLimiter);
        return services;
    }

    private static void ConfigureCookie(CookieAuthenticationOptions options)
    {
        options.Cookie.Name = CookieName;
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;   // Secure se la richiesta e' HTTPS (anche via X-Forwarded-Proto fidato)
        options.Cookie.Path = "/";
        options.ExpireTimeSpan = CookieLifetime;
        options.SlidingExpiration = true;

        // Nessun reindirizzamento: e' un'API JSON. Niente percorsi di accesso/uscita che farebbero redirigere il gestore.
        options.LoginPath = PathString.Empty;
        options.LogoutPath = PathString.Empty;
        options.AccessDeniedPath = PathString.Empty;
        options.Events.OnValidatePrincipal = ValidateSecurityStampAsync;
        options.Events.OnRedirectToLogin = context => AccountProblems.Unauthenticated().ExecuteAsync(context.HttpContext);
        options.Events.OnRedirectToAccessDenied = context => AccountProblems.Unauthenticated().ExecuteAsync(context.HttpContext);
    }

    /// <summary>
    /// Lo security_stamp si verifica a OGNI richiesta autenticata (il validatore di Identity lo fa ogni 30 minuti): dopo un
    /// cambio password nessun cookie emesso prima resta valido, nemmeno per qualche minuto (REQ-006); un utente cancellato
    /// perde subito la sessione. Non si usa <c>SecurityStampValidator</c> perche' alla bocciatura chiama
    /// <c>SignInManager.SignOutAsync</c>, che chiude anche gli schemi esterno e a due fattori che qui non esistono.
    /// </summary>
    private static async Task ValidateSecurityStampAsync(CookieValidatePrincipalContext context)
    {
        var signIn = context.HttpContext.RequestServices.GetRequiredService<SignInManager<AppUser>>();
        if (await signIn.ValidateSecurityStampAsync(context.Principal) is null)
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
        }
    }

    private static void ConfigureRateLimiter(RateLimiterOptions options)
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.OnRejected = async (context, _) =>
        {
            var seconds = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
                ? Math.Clamp((int)Math.Ceiling(retryAfter.TotalSeconds), 1, (int)RateLimitWindow.TotalSeconds)
                : (int)RateLimitWindow.TotalSeconds;
            context.HttpContext.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
            await AccountProblems.RateLimited().ExecuteAsync(context.HttpContext);
        };

        // Una politica per endpoint: ogni politica ha i propri contatori, quindi registrazione e accesso non condividono il
        // limite di uno stesso indirizzo (DEC-015). La partizione e' l'indirizzo DOPO UseForwardedHeaders.
        options.AddPolicy(RegisterRateLimitPolicy, Partition);
        options.AddPolicy(LoginRateLimitPolicy, Partition);
        options.AddPolicy(PasswordRateLimitPolicy, Partition);
    }

    private static RateLimitPartition<string> Partition(HttpContext context) =>
        RateLimitPartition.GetFixedWindowLimiter(
            ClientKey(context.Connection.RemoteIpAddress),
            _ => new FixedWindowRateLimiterOptions
            {
                // Letto quando nasce la partizione, non alla registrazione: rispetta gli override della configurazione.
                PermitLimit = context.RequestServices.GetRequiredService<IOptions<IdentityServiceOptions>>().Value.RateLimit.PermitPerMinute,
                Window = RateLimitWindow,
                QueueLimit = 0,
                AutoReplenishment = true,
            });

    /// <summary>
    /// Chiave di partizione: l'indirizzo IPv4, oppure la rete /64 per IPv6 (chi ha un indirizzo IPv6 ne controlla di norma
    /// un'intera /64 e altrimenti aggirerebbe il limite cambiando indirizzo a ogni richiesta). L'indirizzo mancante (non
    /// accade con Kestrel) condivide una sola partizione.
    /// </summary>
    internal static string ClientKey(IPAddress? address)
    {
        if (address is null)
        {
            return "unknown";
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address.ToString();
        }

        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out _);
        bytes[8..].Clear();
        return new IPAddress(bytes) + "/64";
    }
}
