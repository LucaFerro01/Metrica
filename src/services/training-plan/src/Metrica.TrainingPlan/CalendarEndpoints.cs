using System.Security.Claims;
using Metrica.TrainingPlan.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Metrica.TrainingPlan;

/// <summary>
/// API del calendario (REQ-009..REQ-012, REQ-039, REQ-042, REQ-043; dietro al gateway <c>/api/training-plan</c>, percorsi senza prefisso):
/// <list type="bullet">
/// <item><c>GET /calendar?from=&amp;to=</c> (<c>ListCalendar</c>), <c>POST /calendar/entries</c> (<c>CreateCalendarEntry</c>);</item>
/// <item><c>GET|PUT|DELETE /calendar/entries/{id}</c> (<c>GetCalendarEntry</c>, <c>ReplaceCalendarEntry</c>, <c>DeleteCalendarEntry</c>);</item>
/// <item><c>POST /calendar/entries/{id}/move</c> (<c>MoveCalendarEntry</c>), <c>POST /calendar/entries/{id}/copy</c> (<c>CopyCalendarEntry</c>).</item>
/// </list>
/// </summary>
/// <remarks>
/// <para><b>Identita' e concorrenza</b> come per i template (<see cref="TemplateEndpoints"/>): l'utente viene SOLO dal token; una voce di un altro
/// utente da' lo stesso 404 (<c>entry-not-found</c>) di una inesistente; <c>PUT</c>, <c>DELETE</c>, <c>move</c> e <c>copy</c> richiedono
/// <c>If-Match</c> (428 se manca, 400 <c>invalid-if-match</c> se malformato, 409 <c>version-conflict</c> se superata). Ordine dei controlli:
/// If-Match, corpo, esistenza, versione. Tutta la logica delle modifiche e' in <see cref="CalendarService"/>.</para>
/// <para><b>Settimane.</b> Lunedi'-domenica UTC (come la dashboard, DEC-021). <b>Oggi</b> e' la data UTC dell'orologio del servizio.</para>
/// </remarks>
public static class CalendarEndpoints
{
    public const string ListOperation = "ListCalendar";
    public const string CreateOperation = "CreateCalendarEntry";
    public const string GetOperation = "GetCalendarEntry";
    public const string ReplaceOperation = "ReplaceCalendarEntry";
    public const string DeleteOperation = "DeleteCalendarEntry";
    public const string MoveOperation = "MoveCalendarEntry";
    public const string CopyOperation = "CopyCalendarEntry";

    private const string Json = "application/json";
    private const string Tag = "Calendar";

    public static IEndpointRouteBuilder MapCalendarEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/calendar", ListAsync)
            .RequireAuthorization()
            .WithName(ListOperation)
            .WithTags(Tag)
            .WithSummary("Voci del calendario di un intervallo con stato e carico pianificato.")
            .WithDescription(
                "Parametri 'from' e 'to' (yyyy-MM-dd, UTC, estremi inclusi, entrambi obbligatori; 'to' puo' stare nel futuro), al massimo 366 giorni. "
                + "Voci per giorno, poi creazione, poi id. Per voce: stato (planned; matched con un abbinamento automatico o manuale; missed per un giorno passato senza abbinamento; "
                + "notMatchable per il multisport), abbinamento, piano e fase se generata da un piano, carico pianificato (durata, distanza, TSS con i flag 'partial') e, per il multisport, i totali di ogni segmento. "
                + "Totali per giorno (solo con voci) e per settimana lunedi'-domenica UTC (tutte le settimane dell'intervallo; sommano solo le voci dell'intervallo). "
                + "Soglie e zone vengono da analytics con il token dell'utente, UNA volta per richiesta: se non risponde la lettura resta 200 con 'analytics.available' false e il motivo, e il carico e' parziale. "
                + "400: date mancanti o malformate (invalid-query), 'from' dopo 'to' (invalid-range), oltre 366 giorni (range-too-large). 500: un documento salvato non e' leggibile (stored-document-invalid).")
            .Produces<CalendarListResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        routes.MapPost("/calendar/entries", CreateAsync)
            .RequireAuthorization()
            .WithName(CreateOperation)
            .WithTags(Tag)
            .WithSummary("Pianifica un allenamento su un giorno.")
            .WithDescription(
                "Corpo: 'day' (yyyy-MM-dd UTC, dal 2000 al 2100) e o 'templateId' (copia del documento del template come snapshot, 'title' facoltativo, di default il nome del template; "
                + "'sport' e 'document' non si indicano) o 'title', 'sport' e 'document' (come per un template). Corpo al massimo 256 KiB. "
                + "Una voce non fa riferimento al template: modificarlo o cancellarlo non la cambia. Piu' voci nello stesso giorno sono ammesse. "
                + "201 con Location ('/calendar/entries/{id}', relativo al servizio), ETag e la voce. "
                + "400: corpo non valido (invalid-body) o campi non validi con un errore per campo (validation-failed). "
                + "404: template inesistente o di un altro utente (template-not-found). 409: l'utente ha gia' 5000 voci (limit-exceeded).")
            .Accepts<CalendarEntryCreateRequest>(Json)
            .Produces<CalendarEntryResponse>(StatusCodes.Status201Created)
            .Produces<ValidationProblem>(StatusCodes.Status400BadRequest, "application/problem+json")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        routes.MapGet("/calendar/entries/{id:guid}", GetAsync)
            .RequireAuthorization()
            .WithName(GetOperation)
            .WithTags(Tag)
            .WithSummary("Una voce del calendario con i target risolti e il carico pianificato.")
            .WithDescription(
                "Restituisce la voce con stato e abbinamento e, come per un template, per ogni step il target risolto, l'origine, il motivo se non risolto, durata, distanza, carico e metodo, "
                + "piu' i totali con i flag 'partial'. Se analytics non risponde la lettura resta 200 con 'analytics.available' false e il motivo. "
                + "Una voce di un altro utente o inesistente e' 404. 500: il documento salvato non e' leggibile (stored-document-invalid).")
            .Produces<CalendarEntryDetailResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        routes.MapPut("/calendar/entries/{id:guid}", ReplaceAsync)
            .RequireAuthorization()
            .WithName(ReplaceOperation)
            .WithTags(Tag)
            .WithSummary("Sostituisce titolo, sport e documento di una voce.")
            .WithDescription(
                "Corpo: 'title', 'sport' e 'document' (come per la creazione); il giorno cambia solo con 'move'. Richiede If-Match con l'ETag letto (un solo ETag forte, ad esempio \"3\"; '*' non e' accettato). "
                + "La voce risulta modificata a mano (editedByUser true) e la versione sale sempre. 200 con il nuovo ETag e la voce. "
                + "400: If-Match malformato (invalid-if-match), corpo non valido (invalid-body) o campi non validi (validation-failed). "
                + "404: voce inesistente o di un altro utente. 409: versione superata (version-conflict). 428: If-Match assente (precondition-required).")
            .Accepts<CalendarEntryReplaceRequest>(Json)
            .Produces<CalendarEntryResponse>(StatusCodes.Status200OK)
            .Produces<ValidationProblem>(StatusCodes.Status400BadRequest, "application/problem+json")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        routes.MapDelete("/calendar/entries/{id:guid}", DeleteAsync)
            .RequireAuthorization()
            .WithName(DeleteOperation)
            .WithTags(Tag)
            .WithSummary("Cancella una voce del calendario.")
            .WithDescription(
                "Richiede If-Match con l'ETag letto. Gli abbinamenti della voce sono cancellati con lei; le attivita' restano. "
                + "204 senza corpo. 400: If-Match malformato (invalid-if-match). 404: voce inesistente o di un altro utente. 409: versione superata (version-conflict). "
                + "428: If-Match assente (precondition-required).")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired);

        routes.MapPost("/calendar/entries/{id:guid}/move", MoveAsync)
            .RequireAuthorization()
            .WithName(MoveOperation)
            .WithTags(Tag)
            .WithSummary("Sposta una voce a un altro giorno.")
            .WithDescription(
                "Corpo: 'day' (yyyy-MM-dd UTC, dal 2000 al 2100). Richiede If-Match con l'ETag letto. Lo spostamento pone editedByUser e fa salire la versione; la voce conserva piano e fase. "
                + "Spostare sullo stesso giorno e' un successo senza scrittura: stessa versione, stesso ETag. 200 con l'ETag e la voce. "
                + "400: If-Match malformato (invalid-if-match), corpo non valido (invalid-body) o giorno non valido (validation-failed). "
                + "404: voce inesistente o di un altro utente. 409: versione superata (version-conflict). 428: If-Match assente (precondition-required).")
            .Accepts<CalendarDayRequest>(Json)
            .Produces<CalendarEntryResponse>(StatusCodes.Status200OK)
            .Produces<ValidationProblem>(StatusCodes.Status400BadRequest, "application/problem+json")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        routes.MapPost("/calendar/entries/{id:guid}/copy", CopyAsync)
            .RequireAuthorization()
            .WithName(CopyOperation)
            .WithTags(Tag)
            .WithSummary("Copia una voce in un altro giorno.")
            .WithDescription(
                "Corpo: 'day' (yyyy-MM-dd UTC, anche lo stesso giorno). Richiede If-Match con l'ETag letto della voce di origine, che non cambia. "
                + "Crea una NUOVA voce con un nuovo id e il documento copiato (snapshot), versione 1, editedByUser falso, senza piano ne' abbinamento; conta per il limite di 5000. "
                + "201 con Location, ETag della nuova voce e la voce. "
                + "400: If-Match malformato (invalid-if-match), corpo non valido (invalid-body) o giorno non valido (validation-failed). "
                + "404: voce inesistente o di un altro utente. 409: versione superata (version-conflict) o 5000 voci (limit-exceeded). 428: If-Match assente (precondition-required).")
            .Accepts<CalendarDayRequest>(Json)
            .Produces<CalendarEntryResponse>(StatusCodes.Status201Created)
            .Produces<ValidationProblem>(StatusCodes.Status400BadRequest, "application/problem+json")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        return routes;
    }

    /// <summary>Risposta di una scrittura riuscita (o l'errore corrispondente allo stato).</summary>
    private static IResult Respond(CalendarWriteResult result, HttpContext context, bool created)
    {
        switch (result.Status)
        {
            case CalendarWriteStatus.NotFound:
                return ApiProblems.EntryNotFound();
            case CalendarWriteStatus.TemplateNotFound:
                return ApiProblems.TemplateNotFound();
            case CalendarWriteStatus.Conflict:
                return ApiProblems.EntryVersionConflict();
            case CalendarWriteStatus.LimitExceeded:
                return ApiProblems.EntryLimitExceeded();
            case CalendarWriteStatus.StoredDocumentInvalid:
                return ApiProblems.StoredDocumentInvalid();
            default:
                var entry = result.Entry!;
                ApiETag.Set(context, entry.Version);
                var body = CalendarPlanning.ToResponse(entry, result.Document!);
                return created ? Results.Created($"/calendar/entries/{entry.Id}", body) : TypedResults.Ok(body);
        }
    }

    private static async Task<IResult> ListAsync(
        ClaimsPrincipal user,
        [FromQuery(Name = "from")] string? fromText,   // dichiarati per il documento OpenAPI; si leggono da request per distinguere assente, vuoto e ripetuto
        [FromQuery(Name = "to")] string? toText,
        HttpRequest request,
        [FromServices] CalendarService service,
        [FromServices] IAnalyticsGateway analytics,
        CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (!CalendarRequestParser.TryQueryDate(request, "from", out var from))
        {
            return ApiProblems.InvalidDateQuery("from");
        }

        if (!CalendarRequestParser.TryQueryDate(request, "to", out var to))
        {
            return ApiProblems.InvalidDateQuery("to");
        }

        if (from > to)
        {
            return ApiProblems.InvalidRange();
        }

        if (to.DayNumber - from.DayNumber + 1 > CalendarService.MaxRangeDays)
        {
            return ApiProblems.RangeTooLarge();
        }

        var rows = await service.ListAsync(userId, from, to, ct);

        // Soglie e zone con il token dell'utente (DEC-001): UNA lettura per richiesta, mai per voce; non dipendono l'una dall'altra.
        var thresholdsTask = analytics.GetThresholdsAsync(ct);
        var zonesTask = analytics.GetZonesAsync(ct);
        var thresholds = await thresholdsTask;
        var zones = await zonesTask;
        var reason = thresholds.Reason ?? zones.Reason;

        var response = CalendarPlanning.Build(
            rows,
            from,
            to,
            service.Today(),
            thresholds.IsAvailable ? thresholds.Value! : AthleteThresholds.Empty,
            zones.IsAvailable ? zones.Value! : AthleteZones.Empty,
            new AnalyticsStatus(reason is null, reason));
        return response is null ? ApiProblems.StoredDocumentInvalid() : TypedResults.Ok(response);
    }

    private static async Task<IResult> CreateAsync(
        ClaimsPrincipal user, HttpContext context, [FromServices] CalendarService service, CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (await ApiBody.ReadObjectAsync(context.Request, ct) is not { } body)
        {
            return ApiProblems.InvalidBody();
        }

        if (CalendarRequestParser.ParseCreate(body, out var errors) is not { } parsed)
        {
            return ApiProblems.Validation(errors);
        }

        return Respond(await service.CreateAsync(userId, parsed, ct), context, created: true);
    }

    private static async Task<IResult> GetAsync(
        Guid id,
        ClaimsPrincipal user,
        HttpContext context,
        [FromServices] CalendarService service,
        [FromServices] IAnalyticsGateway analytics,
        CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (await service.FindAsync(userId, id, ct) is not { } row)
        {
            return ApiProblems.EntryNotFound();
        }

        var entry = row.Entry;
        if (CalendarService.ReadDocument(entry) is not { } document)
        {
            return ApiProblems.StoredDocumentInvalid();
        }

        var thresholdsTask = analytics.GetThresholdsAsync(ct);
        var zonesTask = analytics.GetZonesAsync(ct);
        var thresholds = await thresholdsTask;
        var zones = await zonesTask;
        var reason = thresholds.Reason ?? zones.Reason;

        var totals = TemplateResolution.Totals(
            document,
            thresholds.IsAvailable ? thresholds.Value! : AthleteThresholds.Empty,
            zones.IsAvailable ? zones.Value! : AthleteZones.Empty,
            out var resolved);
        var match = CalendarPlanning.MatchOf(row);
        var state = CalendarPlanning.StateOf(entry, match is not null, service.Today(), out var notMatchableReason);

        ApiETag.Set(context, entry.Version);
        return TypedResults.Ok(new CalendarEntryDetailResponse(
            entry.Id,
            entry.Day,
            entry.Sport,
            entry.Title,
            entry.SchemaVersion,
            entry.Version,
            entry.PlanId,
            CalendarPlanning.PhaseOf(entry),
            entry.EditedByUser,
            entry.CreatedAt,
            entry.UpdatedAt,
            TemplateResolution.DocumentElement(document),
            state,
            notMatchableReason,
            match,
            new AnalyticsStatus(reason is null, reason),
            TemplateResolution.Map(resolved, totals)));
    }

    private static async Task<IResult> ReplaceAsync(
        Guid id, ClaimsPrincipal user, HttpContext context, [FromServices] CalendarService service, CancellationToken ct)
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

        if (CalendarRequestParser.ParseReplace(body, out var errors) is not { } parsed)
        {
            return ApiProblems.Validation(errors);
        }

        return Respond(await service.ReplaceAsync(userId, id, expected, parsed, ct), context, created: false);
    }

    private static async Task<IResult> DeleteAsync(
        Guid id, ClaimsPrincipal user, HttpContext context, [FromServices] CalendarService service, CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (!ApiETag.TryReadIfMatch(context.Request, out var expected, out var ifMatchError))
        {
            return ifMatchError!;
        }

        var result = await service.DeleteAsync(userId, id, expected, ct);
        return result.Status == CalendarWriteStatus.Done ? Results.NoContent() : Respond(result, context, created: false);
    }

    private static async Task<IResult> MoveAsync(
        Guid id, ClaimsPrincipal user, HttpContext context, [FromServices] CalendarService service, CancellationToken ct)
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

        if (CalendarRequestParser.ParseDayBody(body, out var errors) is not { } day)
        {
            return ApiProblems.Validation(errors);
        }

        return Respond(await service.MoveAsync(userId, id, expected, day, ct), context, created: false);
    }

    private static async Task<IResult> CopyAsync(
        Guid id, ClaimsPrincipal user, HttpContext context, [FromServices] CalendarService service, CancellationToken ct)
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

        if (CalendarRequestParser.ParseDayBody(body, out var errors) is not { } day)
        {
            return ApiProblems.Validation(errors);
        }

        return Respond(await service.CopyAsync(userId, id, expected, day, ct), context, created: true);
    }
}
