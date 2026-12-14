using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Metrica.Analytics;

/// <summary>
/// <c>GET /status</c> (<c>GetStatus</c>; REQ-021; dietro al gateway <c>/api/analytics</c>): stato del ricalcolo dell'utente del token.
/// Autenticazione e identita' come in <see cref="ProfileEndpoints"/>: l'utente viene SOLO dal token e la risposta non contiene dati personali.
/// </summary>
public static class StatusEndpoints
{
    public const string GetStatusOperation = "GetStatus";

    public static IEndpointRouteBuilder MapStatusEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/status", GetStatusAsync)
            .RequireAuthorization()
            .WithName(GetStatusOperation)
            .WithTags("Status")
            .WithSummary("Stato del ricalcolo in background dei risultati dell'utente.")
            .WithDescription(
                "state e' 'recomputing' finche' l'utente ha lavori di ricalcolo in coda o in corso (openJobs), altrimenti 'idle'. "
                + "algorithmVersion e' la versione dell'algoritmo con cui si calcolano i risultati. Nessun dato personale.")
            .Produces<StatusResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized);

        return routes;
    }

    private static async Task<IResult> GetStatusAsync(ClaimsPrincipal user, [FromServices] IRecomputeStatus status, CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        return TypedResults.Ok(await status.GetAsync(userId, ct));
    }
}
