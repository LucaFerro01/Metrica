using System.Collections.Immutable;
using System.Security.Claims;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;
using Metrica.Contracts;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Metrica.Identity;

/// <summary>
/// Gestori di <c>/connect/authorize</c>, <c>/connect/token</c> e <c>/connect/logout</c> (T06). OpenIddict valida le richieste
/// (client, URI di reindirizzamento, PKCE, scope, codice, refresh token) PRIMA di passarle qui (passthrough): questi gestori
/// decidono solo CHI e' l'utente e QUALI claim emettere. Discovery, JWKS e revoca sono interamente di OpenIddict.
/// Nessun consenso (client di prima parte). Nessun log: ne' codici, ne' token, ne' segreti passano da qui.
/// </summary>
internal static class OidcEndpoints
{
    /// <summary>Pagina di accesso del web (T13); il percorso di ritorno e' solo un percorso locale, mai un URL assoluto.</summary>
    internal const string LoginPagePath = "/accedi";

    public static IEndpointRouteBuilder MapOidcEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Fuori dal documento OpenAPI del web: non sono API JSON per il client generato.
        app.MapMethods("/connect/authorize", ["GET", "POST"], (Delegate)AuthorizeAsync).ExcludeFromDescription();
        app.MapPost("/connect/token", (Delegate)TokenAsync).ExcludeFromDescription();
        app.MapMethods("/connect/logout", ["GET", "POST"], (Delegate)LogoutAsync).ExcludeFromDescription();
        return app;
    }

    // ------------------------------------------------------------------------------------------ authorize

    private static async Task<IResult> AuthorizeAsync(
        HttpContext http,
        OidcSettings settings,
        UserManager<AppUser> users,
        IOpenIddictApplicationManager applications,
        IOpenIddictAuthorizationManager authorizations)
    {
        var request = http.GetOpenIddictServerRequest()
            ?? throw new InvalidOperationException("La richiesta OpenID Connect non e' disponibile.");

        // prompt=login: si richiede una nuova autenticazione anche se il cookie c'e'.
        var user = request.HasPromptValue(PromptValues.Login) ? null : await GetSessionUserAsync(http, users);
        if (user is null)
        {
            // prompt=none: il client vuole una risposta senza interazione.
            return request.HasPromptValue(PromptValues.None)
                ? Reject(Errors.LoginRequired, "Serve una sessione di accesso.")
                : Results.Redirect(LoginRedirect(http.Request, settings));
        }

        if (await users.IsLockedOutAsync(user))
        {
            return Reject(Errors.AccessDenied, "L'account non puo' accedere.");
        }

        var application = await applications.FindByClientIdAsync(request.ClientId!)
            ?? throw new InvalidOperationException("Il client della richiesta non e' registrato.");

        var subject = user.Id.ToString("D");
        var scopes = request.GetScopes();
        var identity = new ClaimsIdentity(
            authenticationType: "Metrica.Identity", nameType: Claims.Name, roleType: Claims.Role);
        identity.SetClaim(Claims.Subject, subject);
        identity.SetClaim(Claims.Name, user.DisplayName);   // nessuna email: ne' nel token di accesso ne' nell'id_token
        identity.SetScopes(scopes);
        identity.SetResources(ResourcesOf(scopes));

        // Una autorizzazione PERMANENTE NUOVA per ogni accesso: ogni sessione del gateway ha la sua catena di refresh token
        // e il riuso rilevato su una non revoca le altre sessioni dello stesso utente (REQ-005, REQ-014).
        var authorization = await authorizations.CreateAsync(
            identity, subject, (await applications.GetIdAsync(application))!, AuthorizationTypes.Permanent, [.. scopes]);
        identity.SetAuthorizationId(await authorizations.GetIdAsync(authorization));

        return SignIn(new ClaimsPrincipal(identity));
    }

    /// <summary>L'utente della sessione di identity (cookie <c>metrica.identity</c>), oppure <c>null</c>.</summary>
    private static async Task<AppUser?> GetSessionUserAsync(HttpContext http, UserManager<AppUser> users)
    {
        var result = await http.AuthenticateAsync(IdentityConstants.ApplicationScheme);
        return result is { Succeeded: true, Principal: { } principal } ? await users.GetUserAsync(principal) : null;
    }

    /// <summary>
    /// <c>/accedi?returnUrl=&lt;percorso&gt;</c>: il percorso e' SOLO la parte path dell'issuer (<c>Auth:Issuer</c>) piu'
    /// <c>/connect/authorize</c> e la query originale (senza <c>prompt=login</c>, altrimenti dopo l'accesso si
    /// richiederebbe di nuovo l'accesso): mai un URL assoluto, mai un indirizzo preso dalla richiesta.
    /// </summary>
    internal static string LoginRedirect(HttpRequest request, OidcSettings settings)
    {
        IEnumerable<KeyValuePair<string, StringValues>> parameters = request.HasFormContentType
            ? request.Form
            : request.Query;

        var query = new List<KeyValuePair<string, string?>>();
        foreach (var (name, values) in parameters)
        {
            foreach (var value in values)
            {
                if (name == Parameters.Prompt)
                {
                    var kept = string.Join(' ', (value ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .Where(prompt => prompt != PromptValues.Login));
                    if (kept.Length == 0)
                    {
                        continue;
                    }

                    query.Add(new(name, kept));
                }
                else
                {
                    query.Add(new(name, value));
                }
            }
        }

        var returnUrl = settings.IssuerPath + "/connect/authorize" + QueryString.Create(query);
        return QueryHelpers.AddQueryString(LoginPagePath, "returnUrl", returnUrl);
    }

    // ------------------------------------------------------------------------------------------ token

    private static async Task<IResult> TokenAsync(HttpContext http, UserManager<AppUser> users)
    {
        var request = http.GetOpenIddictServerRequest()
            ?? throw new InvalidOperationException("La richiesta OpenID Connect non e' disponibile.");

        // Canale interno (strava-sync T03): il client riservato `metrica-ingestion` chiede un token di SERVIZIO. Client, segreto, grant e
        // scope li ha gia' validati OpenIddict (permessi del client).
        if (request.IsClientCredentialsGrantType())
        {
            return ClientCredentials(request);
        }

        if (!request.IsAuthorizationCodeGrantType() && !request.IsRefreshTokenGrantType())
        {
            return Reject(Errors.UnsupportedGrantType, "Il tipo di concessione non e' supportato.");
        }

        // Codice o refresh token gia' validati da OpenIddict (firma, scadenza, stato, autorizzazione, client, PKCE).
        var result = await http.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        if (result.Principal is not { } principal)
        {
            return Reject(Errors.InvalidGrant, "Il token non e' piu' valido.");
        }

        // Utente inesistente o bloccato: nessun nuovo token. NON si confronta lo security_stamp (DEC-021): il cambio password
        // revoca esplicitamente i token (ITokenRevocation) e `credentials` non deve chiudere le sessioni.
        var user = await users.FindByIdAsync(principal.GetClaim(Claims.Subject) ?? string.Empty);
        if (user is null || await users.IsLockedOutAsync(user))
        {
            return Reject(Errors.InvalidGrant, "Il token non e' piu' valido.");
        }

        // Il parametro `scope` del rinnovo (RFC 6749, 6) puo' solo RESTRINGERE quanto concesso: scope e audience del nuovo
        // access token seguono la richiesta; uno scope non concesso e' un errore. `offline_access` resta se era concesso,
        // altrimenti il rinnovo non emetterebbe il refresh token successivo e chiuderebbe la catena.
        if (request.IsRefreshTokenGrantType() && request.GetScopes() is { Length: > 0 } requested)
        {
            var granted = principal.GetScopes();
            if (requested.Any(scope => !granted.Contains(scope)))
            {
                return Reject(Errors.InvalidScope, "Lo scope richiesto supera quello concesso.");
            }

            principal.SetScopes(granted.Contains(Scopes.OfflineAccess) ? requested.Add(Scopes.OfflineAccess).Distinct().ToImmutableArray() : requested);
            principal.SetResources(ResourcesOf(requested));
        }

        // Al rinnovo il nome visualizzato e' quello attuale (puo' essere cambiato dal profilo).
        principal.SetClaim(Claims.Name, user.DisplayName);
        return SignIn(principal);
    }

    /// <summary>
    /// Token di servizio (<c>client_credentials</c>): scope SEMPRE e solo <see cref="OidcSettings.InternalScope"/> e risorsa
    /// <see cref="ApiAudiences.Identity"/> (qualunque scope sia stato chiesto, entro i permessi del client). <c>sub</c> e
    /// <c>client_id</c> sono l'identificativo del client: nessun nome, nessun utente, nessun id token ne' refresh token. Un client
    /// diverso da quello di ingestion non ottiene mai questo token (cintura e bretelle: i permessi lo escludono gia').
    /// </summary>
    private static IResult ClientCredentials(OpenIddictRequest request)
    {
        if (!string.Equals(request.ClientId, OidcSettings.IngestionClientId, StringComparison.Ordinal))
        {
            return Reject(Errors.UnauthorizedClient, "Il client non puo' usare questo tipo di concessione.");
        }

        // OpenIddict non controlla i permessi di `openid` e `offline_access` (scope di protocollo): qui si chiede solo il canale interno.
        if (request.GetScopes().Any(scope => !string.Equals(scope, OidcSettings.InternalScope, StringComparison.Ordinal)))
        {
            return Reject(Errors.InvalidScope, "Lo scope richiesto non e' permesso al client.");
        }

        var identity = new ClaimsIdentity(
            authenticationType: "Metrica.Identity", nameType: Claims.Name, roleType: Claims.Role);
        identity.SetClaim(Claims.Subject, OidcSettings.IngestionClientId);
        identity.SetClaim(Claims.ClientId, OidcSettings.IngestionClientId);
        identity.SetScopes(OidcSettings.InternalScope);
        identity.SetResources(ApiAudiences.Identity);
        return SignIn(new ClaimsPrincipal(identity));
    }

    // ------------------------------------------------------------------------------------------ logout

    /// <summary>
    /// Uscita OIDC (<c>end_session</c>): chiude la sessione di identity e completa la risposta di OpenIddict (reindirizzamento
    /// all'URI di uscita registrato se la richiesta ne indica uno valido). Non revoca i token (DEC-018).
    /// </summary>
    private static async Task<IResult> LogoutAsync(HttpContext http)
    {
        await http.SignOutAsync(IdentityConstants.ApplicationScheme);
        return Results.SignOut(properties: null, [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);
    }

    // ------------------------------------------------------------------------------------------ comuni

    private static IResult SignIn(ClaimsPrincipal principal)
    {
        foreach (var claim in principal.Claims)
        {
            claim.SetDestinations(DestinationsOf(claim));
        }

        return Results.SignIn(principal, properties: null, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    /// <summary>
    /// Solo <c>sub</c> e <c>name</c>, e solo nell'access token e nell'id_token; <c>client_id</c> (solo il token di servizio) solo
    /// nell'access token: nessun altro claim esce.
    /// </summary>
    private static ImmutableArray<string> DestinationsOf(Claim claim) =>
        claim.Type switch
        {
            Claims.Subject or Claims.Name => [Destinations.AccessToken, Destinations.IdentityToken],
            Claims.ClientId => [Destinations.AccessToken],
            _ => [],
        };

    private static IEnumerable<string> ResourcesOf(ImmutableArray<string> scopes) =>
        scopes.Where(OidcServiceCollectionExtensions.ScopeResources.ContainsKey)
            .Select(scope => OidcServiceCollectionExtensions.ScopeResources[scope]);

    private static IResult Reject(string error, string description) =>
        Results.Forbid(
            new AuthenticationProperties(new Dictionary<string, string?>
            {
                [OpenIddictServerAspNetCoreConstants.Properties.Error] = error,
                [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = description,
            }),
            [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);
}
