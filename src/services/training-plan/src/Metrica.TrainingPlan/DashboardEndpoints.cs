using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Metrica.TrainingPlan;

/// <summary>
/// API della Dashboard (DEC-021; REQ-036; dietro al gateway <c>/api/training-plan</c>, percorso senza prefisso): <c>GET /dashboard</c> (<c>GetDashboard</c>).
/// L'utente viene SOLO dal token; nessun parametro di percorso, query o corpo (eventuali parametri di query sono ignorati, come per le altre letture).
/// </summary>
public static class DashboardEndpoints
{
    public const string GetOperation = "GetDashboard";

    public static IEndpointRouteBuilder MapDashboardEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/dashboard", GetAsync)
            .RequireAuthorization()
            .WithName(GetOperation)
            .WithTags("Dashboard")
            .WithSummary("Settimana corrente, carico, aderenza, prossimi allenamenti e piano attivo.")
            .WithDescription(
                "Nessun parametro: l'utente e' quello del token. 'today' e' la data UTC del servizio (autorevole); 'week' e' la settimana lunedi'-domenica UTC che la contiene. "
                + "'entries': le voci della settimana (giorno, creazione, id) con la stessa forma di GET /calendar (stato, matchState, dissolvedReason, adherence di volume). "
                + "'plannedLoad': entryCount, 'week' (durata, distanza e TSS pianificati dell'intera settimana, con i flag 'partial' come nel calendario: un totale null non ha nessun valore noto, "
                + "loadPartial dice che il TSS somma solo le voci calcolabili) e 'days' (totali dei giorni con voci). "
                + "'performedLoad': TSS, secondi in movimento, distanza e numero di attivita' (tutte, abbinate o no) dal lunedi' a oggi, letti con UNA chiamata a analytics summaries con il token dell'utente; "
                + "se analytics non risponde e' null e 'performedLoadUnavailableReason' dice perche' (timeout, network, unauthorized, server-error, bad-request, not-found, invalid-response). "
                + "'analytics' e' lo stato di soglie e zone usate per il TSS pianificato (chiamate solo se ci sono voci). "
                + "'adherence': 'volume' e' durata e distanza svolte su pianificate sommando le voci abbinate della settimana ('matchedEntryCount'; null se una parte e' ignota o zero); "
                + "'load' e' il TSS svolto fino a oggi su quello pianificato dell'intera settimana (come il confronto dei piani, settimana in corso parziale; ratio null se il pianificato e' zero), "
                + "oppure null con 'loadUnavailableReason': thresholds-missing, planned-load-unavailable, il motivo di analytics o quello di performedLoadUnavailableReason. "
                + "'upcoming': al massimo 5 allenamenti da oggi (incluso) entro 90 giorni, anche oltre la settimana, senza un abbinamento in vigore (giorno, creazione, id); un multisport e' incluso con state notMatchable. "
                + "'activePlan': il piano con start_date impostata la cui finestra [start_date, start_date + 7 x settimane) contiene oggi; con piu' candidati la start_date piu' recente, poi la creazione piu' recente, poi l'id; "
                + "weekNumber da 1, endDate e' l'ultimo giorno incluso, currentPhase la fase della settimana corrente; null se non c'e' (un piano il cui documento non e' leggibile non e' mai attivo). "
                + "Nessun CTL, ATL o TSB: il web li legge da analytics. Risposta sempre no-store (dati personali). Comandi SQL costanti e al massimo tre chiamate a analytics, in parallelo. "
                + "200 anche con analytics non disponibile. 500: il documento salvato di una voce mostrata non e' leggibile (stored-document-invalid).")
            .Produces<DashboardResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        return routes;
    }

    private static async Task<IResult> GetAsync(
        ClaimsPrincipal user, HttpContext context, [FromServices] DashboardService service, CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        context.Response.Headers.CacheControl = "no-store";   // dati personali: mai in una cache
        var response = await service.ReadAsync(userId, ct);
        return response is null ? ApiProblems.StoredDocumentInvalid() : TypedResults.Ok(response);
    }
}
