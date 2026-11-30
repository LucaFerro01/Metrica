using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace Metrica.ServiceDefaults;

public static class ServiceAuthenticationExtensions
{
    private const string RequiredAlgorithm = SecurityAlgorithms.RsaSha256;

    // RFC 9068: gli access token JWT portano `typ: at+jwt` (OpenIddict li emette cosi'); un altro JWT dello stesso issuer
    // con `aud` coincidente non vale come access token (DEC-020).
    private const string RequiredTokenType = "at+jwt";

    /// <summary>
    /// Registra l'autenticazione predefinita del servizio (DEC-007, DEC-008). CONFINE DI SICUREZZA, in ordine:
    /// <list type="number">
    /// <item>Solo in <c>Development</c> e solo se <c>Dev:UserId</c> e' configurato (UUID valido) ogni richiesta e'
    /// autenticata come quell'utente (schema <c>DevelopmentIdentity</c>). Fuori da <c>Development</c> <c>Dev:UserId</c> e'
    /// ignorato del tutto, anche se configurato o non valido.</item>
    /// <item>Altrimenti, con la sezione <c>Auth</c> valida, valgono i token JWT firmati da <c>identity</c> (JwtBearer: solo RS256,
    /// issuer e <paramref name="audience"/> esatti, <c>typ</c> <c>at+jwt</c>, scadenza obbligatoria con la tolleranza di
    /// <c>Auth:ClockSkewSeconds</c>). Fuori da <c>Development</c> <c>Auth:BackchannelAddress</c> deve essere https o di loopback.</item>
    /// <item>Fuori da <c>Development</c> senza sezione <c>Auth</c> lo schema predefinito e' <c>Deny</c>: sempre 401, mai accesso
    /// per una configurazione mancante (con un Warning all'avvio). In <c>Development</c> senza <c>Dev:UserId</c> e senza <c>Auth</c> l'avvio fallisce.</item>
    /// </list>
    /// Una sezione <c>Auth</c> presente ma non valida (chiave sconosciuta, URI non valido, tolleranza fuori intervallo) fa
    /// fallire l'avvio in ogni ambiente.
    /// </summary>
    /// <param name="audience">Audience che i token devono avere per questo servizio (<c>ApiAudiences</c>).</param>
    public static IHostApplicationBuilder AddServiceAuthentication(this IHostApplicationBuilder builder, string audience)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(audience);

        builder.Services.AddAuthorization();

        var development = builder.Environment.IsDevelopment();
        var fixedUserConfigured = development
            && !string.IsNullOrEmpty(builder.Configuration[DevelopmentIdentityExtensions.UserIdConfigurationKey]);
        if (fixedUserConfigured)
        {
            // Se e' configurato deve essere valido: un valore sbagliato non ripiega in silenzio su altro.
            DevelopmentIdentityExtensions.AddDevelopmentScheme(
                builder.Services, DevelopmentIdentityExtensions.ReadDevelopmentUserId(builder.Configuration));
            return builder;
        }

        var auth = AuthOptions.Load(builder.Configuration, development);
        if (auth is null)
        {
            if (development)
            {
                throw new InvalidOperationException(
                    $"In Development serve '{DevelopmentIdentityExtensions.UserIdConfigurationKey}' (identita fissa) oppure la sezione " +
                    $"'{AuthOptions.SectionName}' con '{AuthOptions.SectionName}:{nameof(AuthOptions.Issuer)}' e " +
                    $"'{AuthOptions.SectionName}:{nameof(AuthOptions.BackchannelAddress)}' (token firmati da identity).");
            }

            DevelopmentIdentityExtensions.AddDenyScheme(builder.Services);
            builder.Services.AddHostedService<DenyAuthenticationWarning>();
            return builder;
        }

        AddJwtBearer(builder, auth, audience);
        return builder;
    }

    private static void AddJwtBearer(IHostApplicationBuilder builder, AuthOptions auth, string audience)
    {
        var services = builder.Services;
        services.TryAddSingleton(TimeProvider.System);

        // Un solo gestore delle chiavi per servizio, con il suo client HTTP: niente IHttpClientFactory, che registrerebbe
        // nei log l'indirizzo della richiesta (e le sue eventuali credenziali).
        services.AddSingleton(provider => new JwksConfigurationManager(
            auth,
            JwksConfigurationManager.CreateHttpClient(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILoggerFactory>().CreateLogger<JwksConfigurationManager>(),
            disposeHttpClient: true));

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                options.MapInboundClaims = false; // `sub` resta `sub`: GetUserId() legge solo quello
                options.SaveToken = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = auth.Issuer,
                    ValidateAudience = true,
                    ValidAudience = audience,
                    ValidateLifetime = true,
                    RequireExpirationTime = true,
                    ValidateIssuerSigningKey = true,
                    RequireSignedTokens = true,
                    ValidAlgorithms = [RequiredAlgorithm],
                    ValidTypes = [RequiredTokenType],
                    ClockSkew = TimeSpan.FromSeconds(auth.ClockSkewSeconds),
                };
                options.Events = new JwtBearerEvents
                {
                    // Risposta opaca: il motivo del rifiuto (scadenza, firma, audience, issuer...) resta nei log del servizio e non
                    // va al chiamante, che con `error_description` potrebbe sondare la configurazione.
                    OnChallenge = context =>
                    {
                        context.HandleResponse();
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        context.Response.Headers.WWWAuthenticate =
                            context.AuthenticateFailure is null ? "Bearer" : "Bearer error=\"invalid_token\"";
                        return Task.CompletedTask;
                    },

                    // Un token firmato bene ma con `sub` assente, duplicato o non UUID non e' un utente: 401, non un errore
                    // 500 piu' avanti quando un endpoint chiama GetUserId().
                    OnTokenValidated = context =>
                    {
                        try
                        {
                            _ = context.Principal!.GetUserId();
                        }
                        catch (InvalidOperationException)
                        {
                            context.Fail("Il claim 'sub' del token manca, e duplicato o non e un UUID valido.");
                        }

                        return Task.CompletedTask;
                    },
                };
            });

        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<JwksConfigurationManager>((options, keys) => options.ConfigurationManager = keys);
    }
}

/// <summary>Avviso all'avvio quando lo schema e' <c>Deny</c> perche' la sezione <c>Auth</c> manca: il servizio risponde sempre 401.</summary>
internal sealed class DenyAuthenticationWarning(ILoggerFactory loggers) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        loggers.CreateLogger("Metrica.ServiceDefaults.ServiceAuthentication").LogWarning(
            "Autenticazione non configurata ('{Issuer}' e '{Backchannel}' assenti): ogni richiesta protetta ricevera 401.",
            "Auth:Issuer",
            "Auth:BackchannelAddress");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
