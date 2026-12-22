using System.Security.Claims;
using Metrica.TrainingPlan.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Metrica.TrainingPlan;

/// <summary>
/// API di abbinamento (REQ-011, REQ-025, REQ-028, REQ-029, REQ-039, REQ-043; DEC-012, DEC-020; dietro al gateway <c>/api/training-plan</c>, percorsi senza prefisso):
/// <c>GET|PUT|DELETE /calendar/entries/{id}/match</c> (<c>GetEntryMatch</c>, <c>PutEntryMatch</c>, <c>DeleteEntryMatch</c>) e <c>GET /activities/{activityId}/match</c>
/// (<c>GetActivityMatch</c>).
/// </summary>
/// <remarks>
/// <para><b>Identita', 404 e concorrenza</b> come per il calendario (<see cref="CalendarEndpoints"/>): l'utente viene SOLO dal token; una voce o un'attivita' di un altro
/// utente da' lo stesso 404 di una inesistente (<c>entry-not-found</c>, <c>activity-not-found</c>); le modifiche richiedono <c>If-Match</c> con la versione della voce
/// (428 se manca, 400 <c>invalid-if-match</c> se malformato, 409 <c>version-conflict</c> se superata). Ordine dei controlli: If-Match, corpo, esistenza della voce, versione,
/// attivita', candidatura. L'ETag di ogni risposta e' la versione FINALE della voce (quella che una lettura successiva restituisce).</para>
/// <para><b>Risposte di modifica.</b> <c>PUT</c> e <c>DELETE</c> rispondono 200 con lo stesso corpo e lo stesso ETag di <c>GET</c> (la risorsa "abbinamento" resta: dopo lo
/// scioglimento ha stato <c>dissolved</c>, a differenza della voce che con <c>DELETE</c> sparisce e risponde 204). Il carico dell'aderenza si calcola dopo il commit.</para>
/// </remarks>
public static class MatchEndpoints
{
    public const string GetOperation = "GetEntryMatch";
    public const string PutOperation = "PutEntryMatch";
    public const string DeleteOperation = "DeleteEntryMatch";
    public const string ActivityOperation = "GetActivityMatch";

    private const string Json = "application/json";
    private const string Tag = "Match";

    private const string StatesDoc =
        "state: none (nessun abbinamento), automatic, manual (scelto o confermato dall'atleta), dissolved (con dissolvedReason) o notMatchable (multisport, notMatchableReason multisport). ";

    public static IEndpointRouteBuilder MapMatchEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/calendar/entries/{id:guid}/match", GetAsync)
            .RequireAuthorization()
            .WithName(GetOperation)
            .WithTags(Tag)
            .WithSummary("Abbinamento di una voce: stato, spiegazione e aderenza.")
            .WithDescription(
                StatesDoc
                + "activityId e' l'identificativo dell'attivita' come lo conosce il client (mai un id interno): quella in vigore o, se sciolto, quella dell'ultimo scioglimento. "
                + "explanation dice quale regola ha dato l'esito (REQ-029): rule e' auto-same-day-tolerance (automatico: score e criterion duration o distance, tolleranze 0,30 = 30% su durata e distanza, windowDays 0 = stesso giorno UTC), "
                + "athlete-choice (manuale, windowDays 3), il motivo dello scioglimento (athlete-dissolved, manual-replaced, activity-reassigned, entry-moved, sport-changed), multisport o no-match. "
                + "adherence solo con un abbinamento in vigore (altrimenti null): volume (durationRatio e distanceRatio = svolto/pianificato, 1,0 = 100%, null se il pianificato e' ignoto, parziale o zero) sempre; "
                + "load (performedTss da analytics con il token dell'utente, plannedTss con le sue soglie, ratio, null se plannedTss e' zero) solo se calcolabile, altrimenti load e' null e loadUnavailableReason e' "
                + "thresholds-missing (soglie o zone mancanti), planned-load-unavailable (TSS pianificato non calcolabile o parziale), not-computed (analytics non ha ancora il TSS dell'attivita') "
                + "o un motivo di analytics: timeout, network, unauthorized, server-error, bad-request, not-found, invalid-response, no-token. Un guasto di analytics non da' mai un errore: 200 con il volume. "
                + "ETag = versione della voce. Esempio (dati sintetici): state manual, explanation.rule athlete-choice, adherence.volume.durationRatio 0,5. "
                + "404: voce inesistente o di un altro utente (entry-not-found). 500: documento salvato non leggibile (stored-document-invalid).")
            .Produces<EntryMatchResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        routes.MapPut("/calendar/entries/{id:guid}/match", PutAsync)
            .RequireAuthorization()
            .WithName(PutOperation)
            .WithTags(Tag)
            .WithSummary("Abbina a mano un'attivita' a una voce.")
            .WithDescription(
                "Corpo: 'activityId' (testo di 36 caratteri, forma canonica con i trattini), nessun altro campo (body=unknown-field), massimo 256 KiB. Richiede If-Match con l'ETag letto. "
                + "Lo stato diventa manual: se l'attivita' e' gia' abbinata in automatico a questa voce la coppia e' confermata, altrimenti sostituisce; la coppia precedente della voce passa a dissolved (manual-replaced) "
                + "e, se l'attivita' era abbinata a un'altra voce, anche quella voce la perde (activity-reassigned, DEC-020). La versione di ogni voce toccata sale una volta; ripetere la stessa coppia manuale non cambia nulla. "
                + "200 con lo stesso corpo di GET e l'ETag finale (compresa l'aderenza). "
                + "400: If-Match malformato (invalid-if-match), corpo non valido (invalid-body) o campo non valido (validation-failed: required, invalid-type, invalid-format, unknown-field). "
                + "404: voce inesistente o di un altro utente (entry-not-found); attivita' inesistente, di un altro utente o rimossa (activity-not-found), indistinguibili. "
                + "409: versione superata (version-conflict). 422: attivita' non abbinabile (activity-not-candidate, con 'reason': sport-mismatch, outside-window oltre 3 giorni UTC, multisport). "
                + "428: If-Match assente (precondition-required).")
            .Accepts<ActivityMatchRequest>(Json)
            .Produces<EntryMatchResponse>(StatusCodes.Status200OK)
            .Produces<ValidationProblem>(StatusCodes.Status400BadRequest, "application/problem+json")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        routes.MapDelete("/calendar/entries/{id:guid}/match", DeleteAsync)
            .RequireAuthorization()
            .WithName(DeleteOperation)
            .WithTags(Tag)
            .WithSummary("Scioglie l'abbinamento di una voce.")
            .WithDescription(
                "Richiede If-Match con l'ETag letto. L'abbinamento in vigore (automatico o manuale) passa a dissolved con motivo athlete-dissolved e non e' piu' riproposto in automatico; "
                + "la versione della voce sale una volta. 200 con lo stesso corpo di GET (state dissolved) e il nuovo ETag. "
                + "400: If-Match malformato (invalid-if-match). 404: voce inesistente o di un altro utente (entry-not-found). "
                + "409: versione superata (version-conflict) oppure nessun abbinamento in vigore da sciogliere (no-active-match). 428: If-Match assente (precondition-required).")
            .Produces<EntryMatchResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        routes.MapGet("/activities/{activityId:guid}/match", GetActivityAsync)
            .RequireAuthorization()
            .WithName(ActivityOperation)
            .WithTags(Tag)
            .WithSummary("Abbinamento corrente di un'attivita' e voci candidate.")
            .WithDescription(
                "match e' l'abbinamento in vigore dell'attivita' (entryId, state automatic o manual, score, version della voce, la stessa dell'ETag) o null. "
                + "candidates: le voci dell'utente dello stesso sport, entro 3 giorni UTC dall'attivita', non multisport, comprese quella corrente (isCurrent true); al massimo 50, per score decrescente "
                + "(solo per le voci dello stesso giorno entro la tolleranza, le altre null in coda), poi giorno, poi id. matchState e' l'abbinamento in vigore della voce con una QUALUNQUE attivita' "
                + "(none, automatic, manual); version e' la versione della voce. Nessun dato oltre a quelli che la voce espone gia'. "
                + "404: attivita' inesistente, di un altro utente o rimossa (activity-not-found).")
            .Produces<ActivityMatchResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return routes;
    }

    private static async Task<IResult> GetAsync(
        Guid id,
        ClaimsPrincipal user,
        HttpContext context,
        [FromServices] MatchApiService service,
        [FromServices] IAnalyticsGateway analytics,
        CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        return await service.ReadAsync(userId, id, ct) is not { } snapshot
            ? ApiProblems.EntryNotFound()
            : await RespondAsync(snapshot, context, analytics, ct);
    }

    private static async Task<IResult> PutAsync(
        Guid id,
        ClaimsPrincipal user,
        HttpContext context,
        [FromServices] MatchApiService service,
        [FromServices] IAnalyticsGateway analytics,
        CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (!ApiETag.TryReadIfMatch(context.Request, out var expected, out var ifMatchError))
        {
            return ifMatchError!;
        }

        if (await ApiBody.ReadObjectAsync(context.Request, ct) is not { } body)
        {
            return ApiProblems.InvalidBody();
        }

        if (MatchRequestParser.ParseActivity(body, out var errors) is not { } activityId)
        {
            return ApiProblems.Validation(errors);
        }

        return await RespondAsync(await service.PutAsync(userId, id, expected, activityId, ct), context, analytics, ct);
    }

    private static async Task<IResult> DeleteAsync(
        Guid id,
        ClaimsPrincipal user,
        HttpContext context,
        [FromServices] MatchApiService service,
        [FromServices] IAnalyticsGateway analytics,
        CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (!ApiETag.TryReadIfMatch(context.Request, out var expected, out var ifMatchError))
        {
            return ifMatchError!;
        }

        return await RespondAsync(await service.DissolveAsync(userId, id, expected, ct), context, analytics, ct);
    }

    private static async Task<IResult> GetActivityAsync(
        Guid activityId, ClaimsPrincipal user, [FromServices] MatchApiService service, CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        return await service.ReadActivityAsync(userId, activityId, ct) is { } response
            ? TypedResults.Ok(response)
            : MatchApiProblems.ActivityNotFound();
    }

    private static async Task<IResult> RespondAsync(MatchWriteResult result, HttpContext context, IAnalyticsGateway analytics, CancellationToken ct) =>
        result.Status switch
        {
            MatchWriteStatus.EntryNotFound => ApiProblems.EntryNotFound(),
            MatchWriteStatus.ActivityNotFound => MatchApiProblems.ActivityNotFound(),
            MatchWriteStatus.VersionConflict => ApiProblems.EntryVersionConflict(),
            MatchWriteStatus.NotCandidate => MatchApiProblems.ActivityNotCandidate(result.Reason ?? NotCandidateReasons.SportMismatch),
            MatchWriteStatus.NoActiveMatch => MatchApiProblems.NoActiveMatch(),
            _ => await RespondAsync(result.Snapshot!, context, analytics, ct),
        };

    /// <summary>Corpo e ETag dallo stato letto; il carico dell'aderenza da analytics (fuori da ogni transazione), con ripiego sul solo volume.</summary>
    private static async Task<IResult> RespondAsync(EntryMatchSnapshot snapshot, HttpContext context, IAnalyticsGateway analytics, CancellationToken ct)
    {
        MatchAdherence? adherence = null;
        PlannedTotals? planned = null;
        if (snapshot.Active is { } active)
        {
            if (CalendarService.ReadDocument(snapshot.Entry) is not { } document)
            {
                return ApiProblems.StoredDocumentInvalid();
            }

            planned = AdherenceCalculator.PlannedWithoutThresholds(document);
            var volume = AdherenceCalculator.Volume(planned, active.MovingSeconds, active.DistanceMeters);
            var (load, reason) = await AdherenceCalculator.LoadAsync(analytics, document, active.ActivityId, ct);
            adherence = new MatchAdherence(volume, load, reason);
        }

        ApiETag.Set(context, snapshot.Entry.Version);
        return TypedResults.Ok(MatchResponses.Entry(snapshot, adherence, planned));
    }
}
