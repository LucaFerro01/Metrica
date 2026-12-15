using System.Globalization;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Metrica.TrainingPlan.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;

namespace Metrica.TrainingPlan;

/// <summary>
/// API dei template di allenamento (REQ-001..REQ-008, REQ-039, REQ-042, REQ-043; dietro al gateway <c>/api/training-plan</c>, percorsi senza prefisso):
/// <list type="bullet">
/// <item><c>GET /templates?sport=</c> (<c>ListTemplates</c>), <c>POST /templates</c> (<c>CreateTemplate</c>);</item>
/// <item><c>GET /templates/{id}</c> (<c>GetTemplate</c>), <c>PUT /templates/{id}</c> (<c>ReplaceTemplate</c>), <c>DELETE /templates/{id}</c> (<c>DeleteTemplate</c>).</item>
/// </list>
/// </summary>
/// <remarks>
/// <para><b>Identita'.</b> Ogni endpoint richiede l'autenticazione (audience <c>metrica-training-plan</c>) e l'utente viene SOLO dal token. Un id di un
/// altro utente da' lo stesso 404 (<c>template-not-found</c>) di un id inesistente.</para>
/// <para><b>Concorrenza.</b> Le letture e le scritture riuscite portano <c>ETag: "&lt;versione&gt;"</c> (intero, forte). <c>PUT</c> e <c>DELETE</c> richiedono
/// <c>If-Match</c> con un solo ETag forte: assente = 428 <c>precondition-required</c>, malformato (compreso <c>*</c> e gli ETag deboli) = 400
/// <c>invalid-if-match</c>, versione superata = 409 <c>version-conflict</c>. Ordine dei controlli: If-Match, corpo, esistenza, versione.</para>
/// <para><b>Errori.</b> <c>ProblemDetails</c> con <c>type</c> <c>urn:metrica:problem:*</c> stabile e <c>detail</c> fisso; dati non validi sono
/// <c>validation-failed</c> con un errore per campo; un corpo che non e' un oggetto JSON di dimensione contenuta e' <c>invalid-body</c>. Mai
/// valori ricevuti, soglie o identificativi in un messaggio o in un log.</para>
/// </remarks>
public static partial class TemplateEndpoints
{
    public const string ListOperation = "ListTemplates";
    public const string CreateOperation = "CreateTemplate";
    public const string GetOperation = "GetTemplate";
    public const string ReplaceOperation = "ReplaceTemplate";
    public const string DeleteOperation = "DeleteTemplate";

    private const string Json = "application/json";

    /// <summary>ETag forte: un intero positivo senza zeri iniziali tra virgolette.</summary>
    [GeneratedRegex("^\"([1-9][0-9]{0,9})\"$")]
    private static partial Regex StrongETag();

    public static IEndpointRouteBuilder MapTemplateEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/templates", ListAsync)
            .RequireAuthorization()
            .WithName(ListOperation)
            .WithTags("Templates")
            .WithSummary("Template di allenamento dell'utente.")
            .WithDescription(
                "Dal modificato piu' di recente (updatedAt decrescente, poi id), al massimo 500. Filtro facoltativo 'sport' (run, ride, swim, multisport; un solo valore). "
                + "Durata e distanza sono calcolate senza soglie e senza chiamare analytics (leggere): i flag 'partial' dicono se il totale e' parziale. "
                + "Per i valori risolti con le soglie dell'atleta si legge il singolo template. 400: sport non valido (invalid-query).")
            .Produces<TemplateListResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        routes.MapPost("/templates", CreateAsync)
            .RequireAuthorization()
            .WithName(CreateOperation)
            .WithTags("Templates")
            .WithSummary("Crea un template di allenamento.")
            .WithDescription(
                "Corpo: name (1-120 caratteri dopo il trim), sport (run, ride, swim, multisport: deve essere uguale a document.sport), description facoltativa (al massimo 2000), "
                + "document (struttura degli step, schemaVersion 1; al massimo 200 step, 2 livelli di ripetizioni da 2 a 99). Corpo al massimo 256 KiB. "
                + "201 con Location ('/templates/{id}', relativo al servizio), ETag e il template. "
                + "400: corpo non valido (invalid-body) o campi non validi con un errore per campo (validation-failed; i campi del documento iniziano con 'document.'). "
                + "409: l'utente ha gia' 500 template (limit-exceeded).")
            .Accepts<TemplateRequest>(Json)
            .Produces<TemplateResponse>(StatusCodes.Status201Created)
            .Produces<ValidationProblem>(StatusCodes.Status400BadRequest, "application/problem+json")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        routes.MapGet("/templates/{id:guid}", GetAsync)
            .RequireAuthorization()
            .WithName(GetOperation)
            .WithTags("Templates")
            .WithSummary("Un template con i target risolti e il carico pianificato.")
            .WithDescription(
                "Restituisce il template e, per ogni step (percorso nel documento), il target risolto (unita' e limiti), l'origine (relative, absolute, none), il motivo se non risolto, "
                + "durata, distanza, carico (TSS) e metodo; piu' i totali del template con i flag 'partial' e i motivi. Zone e soglie vengono da analytics con il token dell'utente: "
                + "se non risponde la lettura resta 200 con 'analytics.available' false e il motivo, e i valori sono calcolati senza soglie (solo durate e distanze). "
                + "Un template di un altro utente o inesistente e' 404. 500: il documento salvato non e' leggibile (stored-document-invalid).")
            .Produces<TemplateDetailResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        routes.MapPut("/templates/{id:guid}", ReplaceAsync)
            .RequireAuthorization()
            .WithName(ReplaceOperation)
            .WithTags("Templates")
            .WithSummary("Sostituisce un template (nome, sport, descrizione e documento).")
            .WithDescription(
                "Sostituzione completa con le stesse regole della creazione. Richiede If-Match con l'ETag letto (un solo ETag forte, ad esempio \"3\"; '*' non e' accettato). "
                + "200 con il nuovo ETag e il template. 400: If-Match malformato (invalid-if-match), corpo non valido (invalid-body) o campi non validi (validation-failed). "
                + "404: template inesistente o di un altro utente. 409: versione superata (version-conflict). 428: If-Match assente (precondition-required).")
            .Accepts<TemplateRequest>(Json)
            .Produces<TemplateResponse>(StatusCodes.Status200OK)
            .Produces<ValidationProblem>(StatusCodes.Status400BadRequest, "application/problem+json")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired);

        routes.MapDelete("/templates/{id:guid}", DeleteAsync)
            .RequireAuthorization()
            .WithName(DeleteOperation)
            .WithTags("Templates")
            .WithSummary("Cancella un template.")
            .WithDescription(
                "Richiede If-Match con l'ETag letto. Le voci di calendario gia' create dal template sono copie (snapshot) e restano. "
                + "204 senza corpo. 400: If-Match malformato (invalid-if-match). 404: template inesistente o di un altro utente. 409: versione superata (version-conflict). "
                + "428: If-Match assente (precondition-required).")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired);

        return routes;
    }

    private static string ETagOf(int version) => "\"" + version.ToString(CultureInfo.InvariantCulture) + "\"";

    private static void SetETag(HttpContext context, int version) => context.Response.Headers.ETag = ETagOf(version);

    /// <summary>Esito della lettura di <c>If-Match</c>: versione attesa, oppure la risposta di errore da restituire.</summary>
    private static bool TryReadIfMatch(HttpRequest request, out int version, out IResult? error)
    {
        version = 0;
        error = null;
        if (!request.Headers.TryGetValue(HeaderNames.IfMatch, out var values) || values.Count == 0)
        {
            error = ApiProblems.PreconditionRequired();
            return false;
        }

        var match = values.Count == 1 ? StrongETag().Match(values[0] ?? string.Empty) : null;
        if (match is not { Success: true } || !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out version))
        {
            error = ApiProblems.InvalidIfMatch();
            return false;
        }

        return true;
    }

    private static TemplateResponse ToResponse(WorkoutTemplate template, WorkoutDocument document) => new(
        template.Id,
        template.Name,
        template.Sport,
        template.Description,
        template.SchemaVersion,
        template.Version,
        template.CreatedAt,
        template.UpdatedAt,
        TemplateResolution.DocumentElement(document));

    private static async Task<IResult> ListAsync(
        ClaimsPrincipal user,
        [FromQuery(Name = "sport")] string? sportText,   // dichiarato per il documento OpenAPI; si legge da request per distinguere assente, vuoto e ripetuto
        HttpRequest request,
        [FromServices] TemplateService service,
        CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        string? sport = null;
        if (request.Query.TryGetValue("sport", out var values))
        {
            if (values.Count != 1 || !TemplateRequestParser.Sports.Contains(values[0], StringComparer.Ordinal))
            {
                return ApiProblems.InvalidQuery("sport", string.Join(", ", TemplateRequestParser.Sports));
            }

            sport = values[0];
        }

        var templates = await service.ListAsync(userId, sport, ct);
        var items = new List<TemplateSummary>(templates.Count);
        foreach (var template in templates)
        {
            if (TemplateService.ReadDocument(template) is not { } document)
            {
                return ApiProblems.StoredDocumentInvalid();
            }

            // Lista leggera: soglie e zone vuote, nessuna chiamata ad analytics.
            var totals = TemplateResolution.Totals(document, AthleteThresholds.Empty, AthleteZones.Empty, out _);
            items.Add(new TemplateSummary(
                template.Id,
                template.Name,
                template.Sport,
                template.Description,
                template.SchemaVersion,
                template.Version,
                template.CreatedAt,
                template.UpdatedAt,
                totals.DurationSeconds is { } d && double.IsFinite(d) ? d : null,
                totals.DurationPartial,
                totals.DistanceMeters is { } m && double.IsFinite(m) ? m : null,
                totals.DistancePartial));
        }

        return TypedResults.Ok(new TemplateListResponse(items, TemplateService.MaxTemplatesPerUser));
    }

    private static async Task<IResult> CreateAsync(
        ClaimsPrincipal user, HttpContext context, [FromServices] TemplateService service, CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (await ApiBody.ReadObjectAsync(context.Request, ct) is not { } body)
        {
            return ApiProblems.InvalidBody();
        }

        if (TemplateRequestParser.Parse(body, out var errors) is not { } parsed)
        {
            return ApiProblems.Validation(errors);
        }

        var template = await service.CreateAsync(userId, parsed, ct);
        if (template is null)
        {
            return ApiProblems.LimitExceeded();
        }

        SetETag(context, template.Version);
        return Results.Created($"/templates/{template.Id}", ToResponse(template, parsed.Document));
    }

    private static async Task<IResult> GetAsync(
        Guid id,
        ClaimsPrincipal user,
        HttpContext context,
        [FromServices] TemplateService service,
        [FromServices] IAnalyticsGateway analytics,
        CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (await service.FindAsync(userId, id, ct) is not { } template)
        {
            return ApiProblems.TemplateNotFound();
        }

        if (TemplateService.ReadDocument(template) is not { } document)
        {
            return ApiProblems.StoredDocumentInvalid();
        }

        // Soglie e zone con il token dell'utente (DEC-001); le due letture non dipendono l'una dall'altra. Mai eccezioni: al piu' "non disponibile".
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

        SetETag(context, template.Version);
        return TypedResults.Ok(new TemplateDetailResponse(
            template.Id,
            template.Name,
            template.Sport,
            template.Description,
            template.SchemaVersion,
            template.Version,
            template.CreatedAt,
            template.UpdatedAt,
            TemplateResolution.DocumentElement(document),
            new AnalyticsStatus(reason is null, reason),
            TemplateResolution.Map(resolved, totals)));
    }

    private static async Task<IResult> ReplaceAsync(
        Guid id, ClaimsPrincipal user, HttpContext context, [FromServices] TemplateService service, CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (!TryReadIfMatch(context.Request, out var expected, out var ifMatchError))
        {
            return ifMatchError!;
        }

        if (await ApiBody.ReadObjectAsync(context.Request, ct) is not { } body)
        {
            return ApiProblems.InvalidBody();
        }

        if (TemplateRequestParser.Parse(body, out var errors) is not { } parsed)
        {
            return ApiProblems.Validation(errors);
        }

        var (status, template) = await service.ReplaceAsync(userId, id, expected, parsed, ct);
        switch (status)
        {
            case WriteStatus.NotFound:
                return ApiProblems.TemplateNotFound();
            case WriteStatus.Conflict:
                return ApiProblems.VersionConflict();
            default:
                SetETag(context, template!.Version);
                return TypedResults.Ok(ToResponse(template, parsed.Document));
        }
    }

    private static async Task<IResult> DeleteAsync(
        Guid id, ClaimsPrincipal user, HttpContext context, [FromServices] TemplateService service, CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (!TryReadIfMatch(context.Request, out var expected, out var ifMatchError))
        {
            return ifMatchError!;
        }

        return await service.DeleteAsync(userId, id, expected, ct) switch
        {
            WriteStatus.Done => Results.NoContent(),
            WriteStatus.Conflict => ApiProblems.VersionConflict(),
            _ => ApiProblems.TemplateNotFound(),
        };
    }
}
