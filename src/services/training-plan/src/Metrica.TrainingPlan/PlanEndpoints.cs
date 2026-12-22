using System.Security.Claims;
using System.Text.Json;
using Metrica.TrainingPlan.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Metrica.TrainingPlan;

/// <summary>
/// API dei piani periodizzati (REQ-012..REQ-021, REQ-039, REQ-042, REQ-043; dietro al gateway <c>/api/training-plan</c>, percorsi senza prefisso):
/// <list type="bullet">
/// <item><c>GET /plans</c> (<c>ListPlans</c>), <c>POST /plans</c> (<c>CreatePlan</c>);</item>
/// <item><c>GET /plans/{id}</c> (<c>GetPlan</c>), <c>PUT /plans/{id}</c> (<c>ReplacePlan</c>), <c>DELETE /plans/{id}</c> (<c>DeletePlan</c>);</item>
/// <item><c>POST /plans/draft</c> (<c>DraftPlan</c>), <c>POST /plans/{id}/apply</c> (<c>ApplyPlan</c>), <c>GET /plans/{id}/comparison</c> (<c>GetPlanComparison</c>).</item>
/// </list>
/// </summary>
/// <remarks>
/// <para><b>Identita' e concorrenza</b> come per template e calendario: l'utente viene SOLO dal token; un piano di un altro utente da' lo stesso 404
/// (<c>plan-not-found</c>) di uno inesistente; <c>PUT</c>, <c>DELETE</c> e <c>apply</c> richiedono <c>If-Match</c> (428 se manca, 400 <c>invalid-if-match</c> se
/// malformato, 409 <c>version-conflict</c> se superata). Ordine dei controlli: If-Match, corpo, esistenza, versione.</para>
/// <para><b>Colonne derivate.</b> <c>goalName</c>, <c>goalDate</c> e <c>startDate</c> escono SEMPRE dal documento (<c>goal.name</c>, <c>goal.date</c>, <c>startDate</c>).</para>
/// </remarks>
public static class PlanEndpoints
{
    public const string ListOperation = "ListPlans";
    public const string CreateOperation = "CreatePlan";
    public const string GetOperation = "GetPlan";
    public const string ReplaceOperation = "ReplacePlan";
    public const string DeleteOperation = "DeletePlan";
    public const string DraftOperation = "DraftPlan";
    public const string ApplyOperation = "ApplyPlan";
    public const string ComparisonOperation = "GetPlanComparison";

    private const string Json = "application/json";
    private const string Tag = "Plans";

    public static IEndpointRouteBuilder MapPlanEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/plans", ListAsync)
            .RequireAuthorization()
            .WithName(ListOperation)
            .WithTags(Tag)
            .WithSummary("Piani periodizzati dell'utente.")
            .WithDescription(
                "Dal modificato piu' di recente (updatedAt decrescente, poi id), al massimo 50. Per piano: nome, sport, obiettivo (nome e data), data di inizio, numero di settimane e versione. "
                + "500: un documento salvato non e' leggibile (stored-document-invalid).")
            .Produces<PlanListResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        routes.MapPost("/plans", CreateAsync)
            .RequireAuthorization()
            .WithName(CreateOperation)
            .WithTags(Tag)
            .WithSummary("Crea un piano periodizzato.")
            .WithDescription(
                "Corpo: name (1-120 caratteri dopo il trim), sport (run, ride, swim, multisport: deve essere uguale a document.sport) e document (macrociclo: schemaVersion 1, sport, goal facoltativo con name, date e raceType, "
                + "startDate facoltativa, da 1 a 104 settimane in mesocicli da 1 a 6 microcicli). Corpo al massimo 256 KiB. "
                + "Le colonne goalName, goalDate e startDate derivano dal documento. Gli errori di coerenza (mesocicli con buchi o sovrapposizioni, taper che non termina alla gara, fasi fuori durata) bloccano il salvataggio; "
                + "gli avvisi (aumento oltre il 10%, piu' di 4 settimane senza scarico, taper sotto i 7 giorni, gara passata) sono convenzioni di allenamento e non soglie di sicurezza: "
                + "non bloccano e si restituiscono in 'warnings'. Date dal 2000 al 2100. "
                + "201 con Location ('/plans/{id}', relativo al servizio), ETag e il piano. "
                + "400: corpo non valido (invalid-body) o campi non validi con un errore per campo (validation-failed; i campi del documento iniziano con 'document.'). 409: l'utente ha gia' 50 piani (limit-exceeded).")
            .Accepts<PlanRequest>(Json)
            .Produces<PlanResponse>(StatusCodes.Status201Created)
            .Produces<ValidationProblem>(StatusCodes.Status400BadRequest, "application/problem+json")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        routes.MapPost("/plans/draft", DraftAsync)
            .RequireAuthorization()
            .WithName(DraftOperation)
            .WithTags(Tag)
            .WithSummary("Bozza di un piano (anteprima, non salvata).")
            .WithDescription(
                "Corpo: raceDate (yyyy-MM-dd UTC, ultimo giorno del piano), sport, weeklyHours (da 1 a 100), availableDays (almeno un giorno: nome inglese monday..sunday oppure numero 0..6 con 0 = domenica come DayOfWeek), "
                + "raceName, raceType e startDate facoltativi. Corpo al massimo 256 KiB. La bozza si ricava SOLO da questi dati, con regole deterministiche (stessa richiesta, stessa bozza): "
                + "non legge analytics, profilo o storico e non salva nulla. La risposta ha il piano (documento), l'elenco delle ipotesi usate e gli avvisi; "
                + "e' una convenzione di allenamento, non una prescrizione ne' un'indicazione medica. Per salvarla si invia il piano a POST /plans. "
                + "400: corpo non valido (invalid-body) o richiesta non valida con un errore per campo (validation-failed).")
            .Accepts<PlanDraftRequest>(Json)
            .Produces<PlanDraftResponse>(StatusCodes.Status200OK)
            .Produces<ValidationProblem>(StatusCodes.Status400BadRequest, "application/problem+json")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        routes.MapGet("/plans/{id:guid}", GetAsync)
            .RequireAuthorization()
            .WithName(GetOperation)
            .WithTags(Tag)
            .WithSummary("Un piano con il suo documento e gli avvisi.")
            .WithDescription(
                "Restituisce il piano con la gerarchia macrociclo, mesocicli e microcicli (carico per settimana) e gli avvisi di carico, valutati rispetto a oggi (UTC). "
                + "Un piano di un altro utente o inesistente e' 404. 500: il documento salvato non e' leggibile (stored-document-invalid).")
            .Produces<PlanResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        routes.MapPut("/plans/{id:guid}", ReplaceAsync)
            .RequireAuthorization()
            .WithName(ReplaceOperation)
            .WithTags(Tag)
            .WithSummary("Sostituisce un piano (nome, sport e documento).")
            .WithDescription(
                "Sostituzione completa con le stesse regole della creazione; le colonne goalName, goalDate e startDate si ricalcolano dal documento (senza startDate nel documento il piano non ha data di inizio; "
                + "le voci gia' generate non cambiano: solo apply le rigenera). Richiede If-Match con l'ETag letto (un solo ETag forte, ad esempio \"3\"; '*' non e' accettato). "
                + "200 con il nuovo ETag e il piano. 400: If-Match malformato (invalid-if-match), corpo non valido (invalid-body) o campi non validi (validation-failed). "
                + "404: piano inesistente o di un altro utente. 409: versione superata (version-conflict). 428: If-Match assente (precondition-required).")
            .Accepts<PlanRequest>(Json)
            .Produces<PlanResponse>(StatusCodes.Status200OK)
            .Produces<ValidationProblem>(StatusCodes.Status400BadRequest, "application/problem+json")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        routes.MapDelete("/plans/{id:guid}", DeleteAsync)
            .RequireAuthorization()
            .WithName(DeleteOperation)
            .WithTags(Tag)
            .WithSummary("Cancella un piano.")
            .WithDescription(
                "Richiede If-Match con l'ETag letto. Le voci di calendario generate dal piano restano, senza piano ne' fase. "
                + "204 senza corpo. 400: If-Match malformato (invalid-if-match). 404: piano inesistente o di un altro utente. 409: versione superata (version-conflict). "
                + "428: If-Match assente (precondition-required).")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired);

        routes.MapPost("/plans/{id:guid}/apply", ApplyAsync)
            .RequireAuthorization()
            .WithName(ApplyOperation)
            .WithTags(Tag)
            .WithSummary("Applica il piano al calendario a una data di inizio.")
            .WithDescription(
                "Corpo: startDate (yyyy-MM-dd UTC, dal 2000 al 2100: il primo giorno della prima settimana; le settimane sono finestre di 7 giorni da li'). Richiede If-Match con l'ETag letto. "
                + "In UNA transazione: imposta la data di inizio del piano (colonna startDate E startDate del documento, sempre uguali) e ne incrementa la versione; alla prima applicazione genera le voci di calendario "
                + "dagli allenamenti dei microcicli (snapshot del template dell'utente, con riferimento a piano e fase, non modificate a mano); riapplicando (anche con un'altra data) sostituisce SOLO le voci del piano "
                + "future (da oggi UTC), non abbinate e non modificate a mano, e conserva le altre (passate, abbinate, modificate); il passato non si tocca. Le voci gia' uguali al piano restano (idempotenza). "
                + "Le voci create dall'atleta o da altri piani non si toccano e non si elencano. I template non trovati (o di un altro utente) o di uno sport non ammesso rifiutano l'intera richiesta, senza scrivere nulla. "
                + "Al piu' 5000 voci per utente. Risposta: replaced, preserved con preservedEntries (id delle voci dell'utente e motivo past, matched o modified), added, unchanged, startDate e version (anche ETag). "
                + "400: If-Match malformato (invalid-if-match), corpo non valido (invalid-body), data non valida o piano che con quella data non e' piu' coerente (validation-failed), template non trovato (validation-failed, tipo template-not-found). "
                + "404: piano inesistente o di un altro utente. 409: versione superata o voci cambiate durante l'operazione (version-conflict), oltre 5000 voci (limit-exceeded). 428: If-Match assente (precondition-required).")
            .Accepts<PlanApplyRequest>(Json)
            .Produces<PlanApplyResponse>(StatusCodes.Status200OK)
            .Produces<ValidationProblem>(StatusCodes.Status400BadRequest, "application/problem+json")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        routes.MapGet("/plans/{id:guid}/comparison", ComparisonAsync)
            .RequireAuthorization()
            .WithName(ComparisonOperation)
            .WithTags(Tag)
            .WithSummary("Confronto settimanale tra pianificato e svolto.")
            .WithDescription(
                "Una riga per settimana del piano: finestre di 7 giorni dalla data di inizio del piano (non necessariamente lunedi'-domenica). Pianificato: l'obiettivo del microciclo (plannedTargetTss, plannedTargetHours) "
                + "E le voci generate dal piano nella settimana (plannedEntries*, con i flag 'partial'); plannedTss e plannedHours sono i valori usati per scostamento e aderenza (l'obiettivo, altrimenti le voci; la fonte e' in plannedTssSource e plannedHoursSource). "
                + "Svolto (TSS e ore) da analytics fino a oggi UTC: le settimane passate sono complete, quella in corso e' parziale (isPartial), le future hanno solo il pianificato (state future). "
                + "Scostamento (assoluto e in percentuale) e aderenza (svolto / pianificato, assente se il pianificato e' zero o assente). Se analytics non risponde la lettura resta 200 con 'analytics.available' false e il motivo, e solo i valori pianificati. "
                + "400: il piano non ha una data di inizio (plan-not-applied). 404: piano inesistente o di un altro utente. 500: un documento salvato non e' leggibile (stored-document-invalid).")
            .Produces<PlanComparisonResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        return routes;
    }

    private static JsonElement DocumentElement(string json)
    {
        using var parsed = JsonDocument.Parse(json);
        return parsed.RootElement.Clone();
    }

    private static PlanResponse ToResponse(Plan plan, PlanDocument document, DateOnly today) => new(
        plan.Id,
        plan.Name,
        plan.Sport,
        plan.GoalName,
        plan.GoalDate,
        plan.StartDate,
        plan.SchemaVersion,
        plan.Version,
        plan.CreatedAt,
        plan.UpdatedAt,
        new PlanDocumentPayload(DocumentElement(PlanDocumentJson.Serialize(document))),
        PlanWarnings.Evaluate(document, today));

    private static async Task<IResult> ListAsync(ClaimsPrincipal user, [FromServices] PlanService service, CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        var plans = await service.ListAsync(userId, ct);
        var items = new List<PlanSummary>(plans.Count);
        foreach (var plan in plans)
        {
            if (PlanService.ReadDocument(plan) is not { } document)
            {
                return ApiProblems.StoredDocumentInvalid();
            }

            items.Add(new PlanSummary(
                plan.Id, plan.Name, plan.Sport, plan.GoalName, plan.GoalDate, plan.StartDate, PlanService.WeeksOf(document), plan.Version, plan.CreatedAt, plan.UpdatedAt));
        }

        return TypedResults.Ok(new PlanListResponse(items, PlanService.MaxPlansPerUser));
    }

    private static async Task<IResult> CreateAsync(
        ClaimsPrincipal user, HttpContext context, [FromServices] PlanService service, CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (await ApiBody.ReadObjectAsync(context.Request, ct) is not { } body)
        {
            return ApiProblems.InvalidBody();
        }

        if (PlanRequestParser.Parse(body, out var errors) is not { } parsed)
        {
            return ApiProblems.Validation(errors);
        }

        var plan = await service.CreateAsync(userId, parsed, ct);
        if (plan is null)
        {
            return ApiProblems.PlanLimitExceeded();
        }

        ApiETag.Set(context, plan.Version);
        return Results.Created($"/plans/{plan.Id}", ToResponse(plan, parsed.Document, service.Today()));
    }

    private static async Task<IResult> DraftAsync(ClaimsPrincipal user, HttpContext context, [FromServices] PlanService service, CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out _))
        {
            return Results.Unauthorized();
        }

        if (await ApiBody.ReadObjectAsync(context.Request, ct) is not { } body)
        {
            return ApiProblems.InvalidBody();
        }

        if (PlanRequestParser.ParseDraft(body, out var errors) is not { } request)
        {
            return ApiProblems.Validation(errors);
        }

        // Solo i dati della richiesta: nessuna lettura di analytics ne' del database. "Oggi" serve solo agli avvisi (gara passata), non al generatore.
        var result = DraftGenerator.Generate(request);
        if (result.Plan is null)
        {
            return ApiProblems.Validation([.. result.Errors.Select(e => ApiProblems.Field(e.Field, e.Type))]);
        }

        var problems = new List<FieldError>(result.Errors.Select(e => ApiProblems.Field("plan." + e.Field, e.Type)));
        if (problems.Count == 0 && PlanValidator.ResolveStartDate(result.Plan) is { } start)
        {
            // La bozza deve stare nel calendario del servizio (2000..2100): la gara troppo vicina al 2000 o la data di inizio fuori dall'intervallo sono richieste non valide.
            var lastDay = (long)start.DayNumber + (long)PlanService.WeeksOf(result.Plan) * PlanLimits.DaysPerMicrocycle - 1;
            if (start < CalendarService.MinDay || lastDay > CalendarService.MaxDay.DayNumber)
            {
                problems.Add(ApiProblems.Field("raceDate", ApiErrorCodes.OutOfRange));
            }
        }

        if (problems.Count > 0)
        {
            return ApiProblems.Validation(problems);
        }

        return TypedResults.Ok(new PlanDraftResponse(
            new PlanDocumentPayload(DocumentElement(PlanDocumentJson.Serialize(result.Plan))),
            result.Assumptions,
            PlanWarnings.Evaluate(result.Plan, service.Today())));
    }

    private static async Task<IResult> GetAsync(
        Guid id, ClaimsPrincipal user, HttpContext context, [FromServices] PlanService service, CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (await service.FindAsync(userId, id, ct) is not { } plan)
        {
            return ApiProblems.PlanNotFound();
        }

        if (PlanService.ReadDocument(plan) is not { } document)
        {
            return ApiProblems.StoredDocumentInvalid();
        }

        ApiETag.Set(context, plan.Version);
        return TypedResults.Ok(ToResponse(plan, document, service.Today()));
    }

    private static async Task<IResult> ReplaceAsync(
        Guid id, ClaimsPrincipal user, HttpContext context, [FromServices] PlanService service, CancellationToken ct)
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

        if (PlanRequestParser.Parse(body, out var errors) is not { } parsed)
        {
            return ApiProblems.Validation(errors);
        }

        var (status, plan) = await service.ReplaceAsync(userId, id, expected, parsed, ct);
        switch (status)
        {
            case WriteStatus.NotFound:
                return ApiProblems.PlanNotFound();
            case WriteStatus.Conflict:
                return ApiProblems.PlanVersionConflict();
            default:
                ApiETag.Set(context, plan!.Version);
                return TypedResults.Ok(ToResponse(plan, parsed.Document, service.Today()));
        }
    }

    private static async Task<IResult> DeleteAsync(
        Guid id, ClaimsPrincipal user, HttpContext context, [FromServices] PlanService service, CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (!ApiETag.TryReadIfMatch(context.Request, out var expected, out var ifMatchError))
        {
            return ifMatchError!;
        }

        return await service.DeleteAsync(userId, id, expected, ct) switch
        {
            WriteStatus.Done => Results.NoContent(),
            WriteStatus.Conflict => ApiProblems.PlanVersionConflict(),
            _ => ApiProblems.PlanNotFound(),
        };
    }

    private static async Task<IResult> ApplyAsync(
        Guid id, ClaimsPrincipal user, HttpContext context, [FromServices] PlanService service, CancellationToken ct)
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

        if (PlanRequestParser.ParseApply(body, out var errors) is not { } startDate)
        {
            return ApiProblems.Validation(errors);
        }

        var outcome = await service.ApplyAsync(userId, id, expected, startDate, ct);
        switch (outcome.Status)
        {
            case PlanApplyStatus.NotFound:
                return ApiProblems.PlanNotFound();
            case PlanApplyStatus.Conflict:
                return ApiProblems.PlanVersionConflict();
            case PlanApplyStatus.ValidationFailed:
                return ApiProblems.Validation(outcome.Errors!);
            case PlanApplyStatus.LimitExceeded:
                return ApiProblems.EntryLimitExceeded();
            case PlanApplyStatus.StoredDocumentInvalid:
                return ApiProblems.StoredDocumentInvalid();
            default:
                var reapply = outcome.Reapply!;
                ApiETag.Set(context, outcome.Version);
                return TypedResults.Ok(new PlanApplyResponse(
                    reapply.Replaced,
                    reapply.Preserved,
                    [.. reapply.PreservedEntries.Select(p => new PlanPreservedEntry(Guid.ParseExact(p.EntryId, "D"), p.Reason))],
                    outcome.Added,
                    reapply.Unchanged,
                    outcome.StartDate,
                    outcome.Version));
        }
    }

    private static async Task<IResult> ComparisonAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] PlanService service,
        [FromServices] PlanComparisonService comparison,
        CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (await service.FindAsync(userId, id, ct) is not { } plan)
        {
            return ApiProblems.PlanNotFound();
        }

        if (plan.StartDate is null)
        {
            return ApiProblems.PlanNotApplied();
        }

        return await comparison.CompareAsync(userId, plan, ct) is { } result
            ? TypedResults.Ok(result)
            : ApiProblems.StoredDocumentInvalid();
    }
}
