using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace Metrica.Identity;

/// <summary>Corpo di <c>POST /internal/strava/tokens</c>. Campi sconosciuti rifiutati; <c>null</c> = assente.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record InternalTokensRequest(Guid? UserId);

/// <summary>Risposta di <c>POST /internal/strava/tokens</c>: l'access token e' IN CHIARO, mai in un log (nemmeno da <c>ToString</c>).</summary>
internal sealed record InternalTokensResponse(string AccessToken, long AthleteId, string Scope, DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(InternalTokensResponse);
}

/// <summary>Risposta di <c>GET /internal/strava/athletes/{athleteId}</c>: solo l'id utente, nient'altro.</summary>
internal sealed record InternalAthleteResponse(Guid UserId);

/// <summary>Corpo di <c>POST /internal/strava/deauthorized</c>. Campi sconosciuti rifiutati.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record InternalDeauthorizedRequest(long? AthleteId);

/// <summary>
/// Endpoint SOLO interni sotto <c>/internal/strava</c> (strava-sync T03; REQ-001, REQ-003, REQ-005; DEC-001, DEC-002, DEC-004, DEC-019),
/// per <c>ingestion</c>. Ogni rotta richiede lo schema <c>ServiceCaller</c> (token di servizio del solo client
/// <c>metrica-ingestion</c>; utenti, cookie e anonimi: 401) ed e' limitata per chiamante. Fuori dal documento OpenAPI del web. Questa e'
/// l'UNICA eccezione a REQ-012 di identity (i token Strava non escono mai): l'access token in chiaro viaggia sul canale interno e
/// non finisce in log, eventi, errori o metriche. Nessun log nasce da qui: ne' il corpo, ne' i token, ne' il legame utente-atleta;
/// <c>Cache-Control: no-store</c> arriva dal middleware dell'host. Le richieste con corpo non valido sono <c>malformed-request</c>
/// (<see cref="ProblemExceptionMiddleware"/>) o <c>invalid-request</c>.
/// </summary>
internal static class StravaInternalEndpoints
{
    public static IEndpointRouteBuilder MapStravaInternalEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var group = app.MapGroup("/internal/strava")
            .RequireAuthorization(ServiceCallerAuthentication.PolicyName)
            .AddEndpointFilter(InternalCallerLimiter.FilterAsync)
            .ExcludeFromDescription();

        group.MapPost("/tokens", TokensAsync);
        group.MapGet("/athletes/{athleteId}", AthleteAsync);
        group.MapPost("/deauthorized", DeauthorizedAsync);
        return app;
    }

    private static async Task<IResult> TokensAsync(InternalTokensRequest body, StravaTokenService tokens)
    {
        if (body.UserId is not { } userId || userId == Guid.Empty)
        {
            return InternalProblems.InvalidRequest();
        }

        // Senza il token della richiesta: se il chiamante si disconnette a meta' di un rinnovo, Strava ha gia' ruotato il refresh
        // token e perderne il risultato lascerebbe l'utente senza collegamento (la chiamata a Strava ha il suo tetto di 10 s).
        var result = await tokens.GetValidAccessTokenAsync(userId, CancellationToken.None);
        return result switch
        {
            StravaTokenResult.Success success => Results.Ok(new InternalTokensResponse(success.AccessToken, success.AthleteId, success.Scope, success.ExpiresAt)),
            StravaTokenResult.NotLinked => InternalProblems.NotLinked(),
            StravaTokenResult.ReauthRequired => InternalProblems.ReauthRequired(),
            _ => InternalProblems.TemporarilyUnavailable(),
        };
    }

    private static async Task<IResult> AthleteAsync(string athleteId, IdentityDbContext db, CancellationToken ct)
    {
        // Solo cifre (niente segno, spazi, decimali): e' un identificativo, non un numero qualunque.
        if (!long.TryParse(athleteId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
        {
            return InternalProblems.InvalidRequest();
        }

        var userId = await db.StravaConnections.AsNoTracking()
            .Where(c => c.AthleteId == id)
            .Select(c => (Guid?)c.UserId)
            .SingleOrDefaultAsync(ct);
        return userId is { } found ? Results.Ok(new InternalAthleteResponse(found)) : InternalProblems.NotFound();
    }

    private static async Task<IResult> DeauthorizedAsync(InternalDeauthorizedRequest body, StravaTokenService tokens, CancellationToken ct)
    {
        if (body.AthleteId is not { } athleteId || athleteId <= 0)
        {
            return InternalProblems.InvalidRequest();
        }

        return await tokens.DeauthorizeAsync(athleteId, ct) ? Results.NoContent() : InternalProblems.NotFound();
    }
}
