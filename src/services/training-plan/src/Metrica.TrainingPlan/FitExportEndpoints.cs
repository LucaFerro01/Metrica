using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Metrica.TrainingPlan;

/// <summary>
/// Esportazione FIT workout (REQ-030, REQ-031; AC-019, AC-020; DEC-016; dietro al gateway <c>/api/training-plan</c>, percorsi senza prefisso):
/// <c>GET /templates/{id}/export.fit</c> (<c>ExportTemplateFit</c>) e <c>GET /calendar/entries/{id}/export.fit</c> (<c>ExportCalendarEntryFit</c>).
/// </summary>
/// <remarks>
/// <para>Autenticazione come le altre API, utente solo dal <c>sub</c>; un id altrui e' lo stesso 404 di uno inesistente (prima di ogni altro controllo).
/// La voce del calendario esporta il PROPRIO documento (snapshot, REQ-019), non il template da cui e' nata.</para>
/// <para>Risposta: <c>application/octet-stream</c> con <c>Content-Disposition</c> ripulito (vedi <see cref="FitDownload"/>), <c>Cache-Control: no-store</c>, <c>ETag</c> della
/// versione della risorsa sorgente (le soglie di oggi entrano nel file ma non nella versione: nessuna cache) e, se serve,
/// <c>X-Metrica-Export-Warnings</c> con SOLO codici (<c>unresolved-target</c>, <c>thresholds-missing</c>, <c>analytics-unavailable</c>). Analytics giu' o soglie mancanti: 200 con i
/// target aperti e gli avvisi, mai 500.</para>
/// </remarks>
public static class FitExportEndpoints
{
    public const string TemplateOperation = "ExportTemplateFit";
    public const string EntryOperation = "ExportCalendarEntryFit";

    private const string Tag = "Export";

    private const string Description =
        "File FIT workout (application/octet-stream) con step, ripetizioni (anche annidate) e durate a tempo, distanza o libere. I target relativi sono convertiti in valori assoluti con le soglie "
        + "e le zone ATTUALI dell'atleta (potenza in watt, frequenza cardiaca in bpm, ritmo come velocita'), lette da analytics con il token dell'utente; uno step il cui target non si risolve "
        + "e' esportato senza target (aperto). Un file per sport: un multisport si esporta un segmento di sport alla volta (le transizioni non sono segmenti), con 'segment' = indice da zero. "
        + "Intestazioni: Content-Disposition (attachment, nome ripulito: filename ASCII e filename* UTF-8), Cache-Control no-store, ETag (solo la versione della risorsa: il corpo dipende anche dalle soglie attuali dell'atleta, per questo la risposta e' no-store) e, se serve, "
        + "X-Metrica-Export-Warnings con i soli codici separati da virgola: unresolved-target (uno step con target e' esportato aperto), thresholds-missing (manca una soglia o una zona), "
        + "analytics-unavailable (analytics non risponde: si accompagna agli step non risolti); analytics non disponibile non e' un errore (200). "
        + "400: segment-required (multisport senza 'segment'), invalid-segment (non un intero da zero, ripetuto o fuori intervallo), segment-not-applicable (segment su uno sport singolo). "
        + "404: risorsa inesistente o di un altro utente. 422: too-many-steps (piu' di 250 messaggi di step nel file, ripetizioni comprese: e' un limite del servizio, non del formato FIT). Il nome dell'allenamento e' limitato a 15 byte UTF-8 e le note degli step a 49 (campi stringa FIT da 16 e 50 byte). Senza target relativi analytics non viene interpellato. 500: documento salvato non leggibile (stored-document-invalid). "
        + "La prova con un dispositivo reale non e' stata eseguita.";

    public static IEndpointRouteBuilder MapFitExportEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/templates/{id:guid}/export.fit", ExportTemplateAsync)
            .RequireAuthorization()
            .WithName(TemplateOperation)
            .WithTags(Tag)
            .WithSummary("Esporta un template come FIT workout.")
            .WithDescription("Esporta il template indicato. " + Description)
            .Produces(StatusCodes.Status200OK, typeof(byte[]), "application/octet-stream")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        routes.MapGet("/calendar/entries/{id:guid}/export.fit", ExportEntryAsync)
            .RequireAuthorization()
            .WithName(EntryOperation)
            .WithTags(Tag)
            .WithSummary("Esporta una voce del calendario come FIT workout.")
            .WithDescription("Esporta il documento della voce (la sua copia, non il template di origine). " + Description)
            .Produces(StatusCodes.Status200OK, typeof(byte[]), "application/octet-stream")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        return routes;
    }

    private static async Task<IResult> ExportTemplateAsync(
        Guid id,
        [FromQuery(Name = "segment")] string? segment,   // dichiarato per il documento OpenAPI; si legge da request per distinguere assente, vuoto e ripetuto
        ClaimsPrincipal user,
        HttpContext context,
        [FromServices] TemplateService service,
        [FromServices] IAnalyticsGateway analytics,
        [FromServices] TimeProvider clock,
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

        return TemplateService.ReadDocument(template) is not { } document
            ? ApiProblems.StoredDocumentInvalid()
            : await FitExport.ExportAsync(document, template.Name, template.Version, context, analytics, clock, ct);
    }

    private static async Task<IResult> ExportEntryAsync(
        Guid id,
        [FromQuery(Name = "segment")] string? segment,
        ClaimsPrincipal user,
        HttpContext context,
        [FromServices] CalendarService service,
        [FromServices] IAnalyticsGateway analytics,
        [FromServices] TimeProvider clock,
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
        return CalendarService.ReadDocument(entry) is not { } document
            ? ApiProblems.StoredDocumentInvalid()
            : await FitExport.ExportAsync(document, entry.Title, entry.Version, context, analytics, clock, ct);
    }
}
