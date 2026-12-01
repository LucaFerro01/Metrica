using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Metrica.Contracts;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Metrica.Identity;

/// <summary>
/// Schema <c>ServiceCaller</c> (strava-sync T03, DEC-001): il chiamante di servizio degli endpoint interni <c>/internal/*</c>. E' un
/// JwtBearer di identity su se stessa (NON <c>AddServiceAuthentication</c>, che respinge i token il cui <c>sub</c> non e' un utente):
/// firma con <see cref="OidcKeys.Signing"/> (nessun JWKS da scaricare), issuer di <see cref="OidcSettings"/>, audience
/// <see cref="ApiAudiences.Identity"/>, solo RS256, <c>typ</c> <c>at+jwt</c>, scadenza obbligatoria. In piu' accetta SOLO il token del
/// client <c>metrica-ingestion</c>: il claim <c>client_id</c> deve essere quello e il <c>sub</c> non deve essere un id utente, cosi'
/// un token utente (che non ha questa audience, e se la avesse non avrebbe questo client) non passa mai. Non e' lo schema
/// predefinito: gli endpoint lo richiedono con la politica <see cref="PolicyName"/>, senza conflitti con il cookie degli utenti.
/// Il rifiuto e' sempre un 401 opaco: il motivo (firma, scadenza, audience...) non va al chiamante.
/// </summary>
internal static class ServiceCallerAuthentication
{
    /// <summary>Nome dello schema di autenticazione.</summary>
    public const string Scheme = "ServiceCaller";

    /// <summary>Politica di autorizzazione che richiede lo schema <see cref="Scheme"/> (e solo quello).</summary>
    public const string PolicyName = "ServiceCaller";

    private const string RequiredTokenType = "at+jwt";

    private static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(30);

    internal static IServiceCollection AddServiceCallerAuthentication(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // Senza schema predefinito: quello di AddAccounts (il cookie) resta tale.
        services.AddAuthentication()
            .AddJwtBearer(Scheme, options =>
            {
                options.MapInboundClaims = false;   // `sub` e `client_id` restano tali
                options.SaveToken = false;
                options.Events = new JwtBearerEvents
                {
                    OnChallenge = async context =>
                    {
                        context.HandleResponse();
                        context.Response.Headers.WWWAuthenticate =
                            context.AuthenticateFailure is null ? "Bearer" : "Bearer error=\"invalid_token\"";
                        await InternalProblems.Unauthorized().ExecuteAsync(context.HttpContext);
                    },
                    OnTokenValidated = context =>
                    {
                        // Senza il client di ingestion configurato il canale e' chiuso: nessun token vale (nemmeno uno firmato bene).
                        if (context.HttpContext.RequestServices.GetRequiredService<OidcSettings>().IngestionClientSecret is null
                            || !IsIngestionServiceToken(context.Principal))
                        {
                            context.Fail("Il token non e' del client di servizio atteso.");
                        }

                        return Task.CompletedTask;
                    },
                };
            });

        // Chiavi e issuer si leggono alla prima risoluzione (come il resto del server OIDC), non alla registrazione.
        services.AddOptions<JwtBearerOptions>(Scheme)
            .Configure<OidcKeys, OidcSettings>((options, keys, settings) =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = settings.Issuer.AbsoluteUri,
                    ValidateAudience = true,
                    ValidAudience = ApiAudiences.Identity,
                    ValidateLifetime = true,
                    RequireExpirationTime = true,
                    ValidateIssuerSigningKey = true,
                    RequireSignedTokens = true,
                    IssuerSigningKey = keys.Signing,
                    ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                    ValidTypes = [RequiredTokenType],
                    ClockSkew = ClockSkew,
                    NameClaimType = Claims.ClientId,
                };
            });

        services.AddAuthorizationBuilder()
            .AddPolicy(PolicyName, policy => policy
                .AddAuthenticationSchemes(Scheme)
                .RequireAuthenticatedUser());

        services.AddSingleton<InternalCallerLimiter>();
        return services;
    }

    /// <summary>
    /// Il token e' quello del client di ingestion: UN solo <c>client_id</c>, uguale a <see cref="OidcSettings.IngestionClientId"/>, e il
    /// <c>sub</c> (se c'e') non e' l'id di un utente. Qualunque altra cosa (token utente, altro client, claim ripetuti) e' respinta.
    /// </summary>
    internal static bool IsIngestionServiceToken(ClaimsPrincipal? principal)
    {
        if (principal is null)
        {
            return false;
        }

        var clients = principal.FindAll(Claims.ClientId).ToList();
        if (clients.Count != 1 || !string.Equals(clients[0].Value, OidcSettings.IngestionClientId, StringComparison.Ordinal))
        {
            return false;
        }

        var scopes = principal.FindAll(Claims.Scope).SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (!scopes.Contains(OidcSettings.InternalScope, StringComparer.Ordinal))
        {
            return false;
        }

        return principal.FindAll(Claims.Subject).All(sub => !Guid.TryParse(sub.Value, out _));
    }
}
