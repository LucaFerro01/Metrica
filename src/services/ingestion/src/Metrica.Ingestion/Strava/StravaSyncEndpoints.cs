using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Metrica.ServiceDefaults;

namespace Metrica.Ingestion.Strava;

/// <summary>
/// <c>GET /strava/sync</c> (stato) e <c>POST /strava/sync</c> (risincronizzazione) per l'utente della sessione (REQ-013, REQ-014, DEC-015), raggiungibili dal
/// web come <c>/api/ingestion/strava/sync</c>. L'utente viene SOLO dal token (mai da percorso, query o corpo): lo stato e' leggibile solo dal proprietario.
/// Le risposte non contengono token, scope, id di atleta ne' testo del server; gli errori sono <c>ProblemDetails</c> con <c>type</c> stabile.
/// </summary>
/// <remarks>
/// <para><c>POST</c>: 202 con lo stato (sincronizzazione avviata); 409 <c>sync-in-progress</c> se lo stato e' <c>running</c>; 404 <c>not-linked</c> se lo
/// stato e' <c>revoked</c> oppure, per chi non ha riga di stato o e' <c>not_started</c> (anche i collegati prima della feature), se <c>identity</c> risponde che
/// Strava non e' collegato; 503 <c>service-unavailable</c> se <c>identity</c> non e' raggiungibile. Uno stato <c>error</c> puo' ripartire (e' il rimedio).
/// Un token da ricollegare non blocca l'avvio: la prima pagina porta lo stato a <c>error</c>/<c>reauth-required</c>.</para>
/// </remarks>
internal static class StravaSyncEndpoints
{
    public const string Route = "/strava/sync";
    public const string GetOperationName = "GetStravaSync";
    public const string StartOperationName = "StartStravaSync";

    public static IEndpointRouteBuilder MapStravaSyncEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet(Route, GetAsync)
            .RequireAuthorization()
            .WithName(GetOperationName)
            .WithSummary("Stato della sincronizzazione Strava dell'utente.")
            .Produces<StravaSyncResponse>(StatusCodes.Status200OK);

        routes.MapPost(Route, StartAsync)
            .RequireAuthorization()
            .WithName(StartOperationName)
            .WithSummary("Avvia una risincronizzazione degli ultimi 12 mesi di Strava.")
            .Produces<StravaSyncResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return routes;
    }

    private static async Task<IResult> GetAsync(ClaimsPrincipal user, StravaSyncReader reader, CancellationToken cancellationToken)
    {
        if (!TryGetUser(user, out var userId))
        {
            return Results.Unauthorized();
        }

        try
        {
            return Results.Ok(await reader.ReadAsync(userId, cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
    }

    private static async Task<IResult> StartAsync(
        ClaimsPrincipal user,
        IngestionDbContext db,
        IIdentityTokenClient identity,
        StravaSyncStarter starter,
        StravaSyncReader reader,
        CancellationToken cancellationToken)
    {
        if (!TryGetUser(user, out var userId))
        {
            return Results.Unauthorized();
        }

        try
        {
            var status = await db.StravaSyncStates.AsNoTracking()
                .Where(s => s.UserId == userId)
                .Select(s => s.Status)
                .SingleOrDefaultAsync(cancellationToken);
            if (status == StravaSyncStatus.Revoked)
            {
                return SyncProblems.NotLinked();
            }

            if (status is null or StravaSyncStatus.NotStarted)
            {
                // Chi non ha mai sincronizzato (anche i collegati prima della feature): il collegamento lo sa solo identity.
                try
                {
                    if (await identity.GetStravaTokenAsync(userId, cancellationToken) is IdentityTokenResult.NotLinked)
                    {
                        return SyncProblems.NotLinked();
                    }
                }
                catch (IdentityClientException)
                {
                    return SyncProblems.Unavailable();
                }
            }

            var result = await starter.StartAsync(userId, cancellationToken: cancellationToken);
            return result.Outcome switch
            {
                SyncStartOutcome.Started => Results.Accepted(null, await reader.ReadAsync(userId, cancellationToken)),
                SyncStartOutcome.AlreadyRunning => SyncProblems.InProgress(),
                _ => SyncProblems.NotLinked(),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
    }

    private static bool TryGetUser(ClaimsPrincipal user, out Guid userId)
    {
        try
        {
            userId = user.GetUserId();
            return true;
        }
        catch (InvalidOperationException)
        {
            userId = Guid.Empty;
            return false;
        }
    }
}

/// <summary>Errori di <c>/strava/sync</c> come <c>ProblemDetails</c>: <c>type</c> <c>urn:metrica:problem:&lt;codice&gt;</c> stabile, testo fisso (mai dati di identity o di Strava).</summary>
internal static class SyncProblems
{
    private const string TypePrefix = "urn:metrica:problem:";

    public const string SyncInProgress = "sync-in-progress";
    public const string NotLinkedCode = "not-linked";
    public const string ServiceUnavailable = "service-unavailable";

    public static IResult InProgress() =>
        Problem(SyncInProgress, StatusCodes.Status409Conflict, "Sincronizzazione in corso", "Una sincronizzazione è già in corso.");

    public static IResult NotLinked() =>
        Problem(NotLinkedCode, StatusCodes.Status404NotFound, "Strava non collegato", "Strava non è collegato a questo account.");

    public static IResult Unavailable() =>
        Problem(ServiceUnavailable, StatusCodes.Status503ServiceUnavailable, "Servizio non disponibile", "Il collegamento con Strava non è al momento verificabile. Riprova più tardi.");

    private static IResult Problem(string code, int status, string title, string detail) =>
        Results.Problem(detail: detail, statusCode: status, title: title, type: TypePrefix + code);
}
