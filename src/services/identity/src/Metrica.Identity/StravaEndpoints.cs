using System.Globalization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Metrica.Identity;

/// <summary>
/// Endpoint sotto <c>/external</c> (T07): disponibilita' dei provider, avvio dell'accesso o del collegamento con Strava e
/// scollegamento. Il ritorno da Strava (<c>/external/strava/callback</c>) NON e' un endpoint: lo gestisce il gestore OAuth
/// (<see cref="StravaOAuthHandler"/>). I GET non hanno un controllo CSRF proprio: reggono <c>SameSite=Lax</c> sui cookie e
/// l'assenza di effetti prima del consenso (lo <c>start</c> e il <c>link</c> reindirizzano e basta; lo stato cambia solo al
/// ritorno, con uno <c>state</c> legato al cookie di correlazione del browser che ha iniziato il flusso). I token di Strava
/// non compaiono in nessuna risposta.
/// </summary>
internal static class StravaEndpoints
{
    public static IEndpointRouteBuilder MapStravaEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var group = app.MapGroup("/external").WithTags("External");

        group.MapGet("/providers", Providers)
            .WithName("GetExternalProviders")
            .Produces<ExternalProvidersResponse>();

        // Navigazioni del browser (reindirizzamenti), non API JSON: fuori dal documento OpenAPI del web.
        group.MapGet("/strava/start", (Delegate)StartAsync).ExcludeFromDescription();
        group.MapGet("/strava/link", (Delegate)LinkAsync).RequireAuthorization().ExcludeFromDescription();

        group.MapDelete("/strava", UnlinkAsync)
            .WithName("UnlinkStrava")
            .RequireAuthorization()
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return app;
    }

    private static IResult Providers(IOptions<StravaOptions> strava) =>
        Results.Ok(new ExternalProvidersResponse(strava.Value.IsConfigured));

    private static IResult StartAsync(HttpContext http, IOptions<StravaOptions> strava) =>
        Begin(http, strava.Value, StravaOAuthEvents.LoginMode, userId: null);

    private static IResult LinkAsync(
        System.Security.Claims.ClaimsPrincipal principal, HttpContext http, IOptions<StravaOptions> strava, UserManager<AppUser> users) =>
        Begin(http, strava.Value, StravaOAuthEvents.LinkMode, users.GetUserId(principal));

    /// <summary>Verifica disponibilita' e <c>returnUrl</c>, poi manda l'utente a Strava (il gestore OAuth scrive <c>state</c> e cookie di correlazione).</summary>
    private static IResult Begin(HttpContext http, StravaOptions strava, string mode, string? userId)
    {
        if (!strava.IsConfigured)
        {
            return AccountProblems.StravaUnavailable();
        }

        // Un parametro ripetuto ("a" e "b") non e' ne' l'uno ne' l'altro: rifiutato.
        var values = http.Request.Query["returnUrl"];
        if (values.Count > 1 || !ReturnUrls.TryNormalize(values.Count == 0 ? null : values[0], out var returnUrl))
        {
            return AccountProblems.InvalidReturnUrl();
        }

        var properties = new AuthenticationProperties { RedirectUri = returnUrl };
        properties.Items[StravaOAuthEvents.ModeKey] = mode;

        // Il collegamento e' dell'utente che l'ha avviato: se al ritorno la sessione e' di un altro, si rifiuta.
        if (userId is not null)
        {
            properties.Items[StravaOAuthEvents.UserKey] = userId;
        }

        return Results.Challenge(properties, [StravaServiceCollectionExtensions.Scheme]);
    }

    private static async Task<IResult> UnlinkAsync(
        System.Security.Claims.ClaimsPrincipal principal,
        HttpContext http,
        UserManager<AppUser> users,
        StravaAccounts accounts,
        CancellationToken ct)
    {
        if (!Guid.TryParse(users.GetUserId(principal), CultureInfo.InvariantCulture, out var userId))
        {
            return await RejectSessionAsync(http);
        }

        switch (await accounts.UnlinkAsync(userId, StravaAccounts.RequireCorrelationId(http), ct))
        {
            case StravaUnlinkOutcome.NoUser:
                return await RejectSessionAsync(http);
            case StravaUnlinkOutcome.LastLogin:
                return AccountProblems.StravaLastLogin();
            default:
                return Results.NoContent();
        }
    }

    /// <summary>Cookie valido ma utente cancellato: la sessione non vale piu'.</summary>
    private static async Task<IResult> RejectSessionAsync(HttpContext http)
    {
        await http.SignOutAsync(IdentityConstants.ApplicationScheme);
        return AccountProblems.Unauthenticated();
    }
}
