using System.Security.Claims;
using Metrica.TrainingPlan.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Metrica.TrainingPlan;

/// <summary>
/// Esportazione ICS del calendario (REQ-032; AC-021; dietro al gateway <c>/api/training-plan</c>, percorso senza prefisso):
/// <c>GET /calendar/export.ics?from=&amp;to=</c> (<c>ExportCalendarIcs</c>).
/// </summary>
/// <remarks>
/// <para><b>Contratto.</b> Utente solo dal <c>sub</c>; intervallo come <c>GET /calendar</c> (<see cref="CalendarRangeQuery"/>: stessi codici <c>invalid-query</c>,
/// <c>invalid-range</c>, <c>range-too-large</c>, massimo 366 giorni con gli estremi). Risposta <c>text/calendar; charset=utf-8</c> con
/// <c>Content-Disposition: attachment; filename="metrica-calendario.ics"</c> (nome FISSO: nessun testo dell'utente nelle intestazioni), <c>Cache-Control: no-store</c>
/// e <c>X-Content-Type-Options: nosniff</c>; nessun <c>ETag</c> (il file riunisce piu' voci con versioni proprie).</para>
/// <para><b>Contenuto.</b> Un evento di giorno intero per voce, costruito SOLO da <see cref="IcsWriter"/> (T09: sanificazione di titolo e note contro l'iniezione di righe e
/// proprieta', escape, ripiegamento a 75 ottetti, UID da SHA-256 dell'id della voce, <c>DTSTAMP</c> dai dati): stesse voci, stessi byte, stessi UID. La descrizione ha sport, durata,
/// distanza e carico pianificato (TSS). I totali sono quelli del calendario (<see cref="TemplateResolution.Totals"/> con soglie e zone di analytics lette UNA volta con il token
/// dell'utente; se analytics non risponde, soglie vuote): un totale PARZIALE (<c>partial</c>) o non calcolabile e' OMESSO dalla descrizione, mai presentato come completo.</para>
/// <para><b>Limiti e memoria.</b> Il tetto di 5000 voci per utente (REQ-042) e il massimo di 366 giorni limitano il lavoro. Le voci si leggono in FLUSSO, una alla volta, e di ognuna si
/// tiene solo l'evento (poche cifre e il titolo, al massimo <see cref="IcsWriter.MaxTitleLength"/> caratteri): la memoria non cresce con i documenti (fino a ~60 KiB l'uno), ma
/// solo con gli eventi (al massimo 5000, circa 1 KiB ciascuno nel file: pochi MiB). Il file si costruisce in memoria e si invia con la lunghezza.</para>
/// <para><b>Un documento illeggibile.</b> Come per <c>GET /calendar</c>: 500 <c>stored-document-invalid</c> per l'intera esportazione (un file con voci mancanti in silenzio sarebbe peggio),
/// senza alcun dato della voce.</para>
/// </remarks>
public static class IcsExportEndpoints
{
    public const string Operation = "ExportCalendarIcs";

    /// <summary>Nome fisso del file scaricato.</summary>
    public const string FileName = "metrica-calendario.ics";

    /// <summary><c>PRODID</c> del calendario esportato (ASCII, validato da <see cref="IcsWriter"/>).</summary>
    public const string ProductId = "-//Metrica//training-plan//IT";

    public const string ContentType = "text/calendar; charset=utf-8";

    private const string Tag = "Export";

    public static IEndpointRouteBuilder MapIcsExportEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/calendar/export.ics", ExportAsync)
            .RequireAuthorization()
            .WithName(Operation)
            .WithTags(Tag)
            .WithSummary("Esporta le voci di un intervallo del calendario come file ICS.")
            .WithDescription(
                "Parametri 'from' e 'to' (yyyy-MM-dd, UTC, estremi inclusi, entrambi obbligatori), al massimo 366 giorni, come GET /calendar. "
                + "File text/calendar (UTF-8, righe CRLF) con un evento di giorno intero per voce: titolo, descrizione (sport, durata, distanza, carico pianificato) e UID stabile "
                + "(stessa voce, stesso UID; stesse voci, stessi byte). I testi dell'utente sono sanificati contro l'iniezione di righe e proprieta' ICS. "
                + "Il carico e i totali sono quelli del calendario, con soglie e zone di analytics lette con il token dell'utente; se analytics non risponde, o un totale e' parziale, "
                + "quel valore e' omesso dalla descrizione. Intestazioni: Content-Disposition (attachment, nome fisso metrica-calendario.ics), Cache-Control no-store, X-Content-Type-Options nosniff. "
                + "400: date mancanti o malformate (invalid-query), 'from' dopo 'to' (invalid-range), oltre 366 giorni (range-too-large). "
                + "500: un documento salvato non e' leggibile (stored-document-invalid), per l'intera esportazione.")
            .Produces(StatusCodes.Status200OK, typeof(byte[]), "text/calendar")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        return routes;
    }

    private static async Task<IResult> ExportAsync(
        ClaimsPrincipal user,
        [FromQuery(Name = "from")] string? fromText,   // dichiarati per il documento OpenAPI; si leggono da request per distinguere assente, vuoto e ripetuto
        [FromQuery(Name = "to")] string? toText,
        HttpContext context,
        [FromServices] CalendarService service,
        [FromServices] IAnalyticsGateway analytics,
        CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (!CalendarRangeQuery.TryRead(context.Request, out var from, out var to, out var problem))
        {
            return problem!;
        }

        // Soglie e zone con il token dell'utente (DEC-001): UNA lettura per richiesta; se analytics non risponde, soglie vuote (carico non calcolabile, quindi omesso).
        var thresholdsTask = analytics.GetThresholdsAsync(ct);
        var zonesTask = analytics.GetZonesAsync(ct);
        var thresholds = await thresholdsTask;
        var zones = await zonesTask;
        var athleteThresholds = thresholds.IsAvailable ? thresholds.Value! : AthleteThresholds.Empty;
        var athleteZones = zones.IsAvailable ? zones.Value! : AthleteZones.Empty;

        var events = new List<IcsEvent>();
        await foreach (var entry in service.StreamAsync(userId, from, to).WithCancellation(ct))
        {
            if (CalendarService.ReadDocument(entry) is not { } document)
            {
                return ApiProblems.StoredDocumentInvalid();
            }

            events.Add(ToEvent(entry, TemplateResolution.Totals(document, athleteThresholds, athleteZones, out _)));
        }

        var content = IcsWriter.Write(events, ProductId);

        var headers = context.Response.Headers;
        headers.ContentDisposition = $"attachment; filename=\"{FileName}\"";
        headers.CacheControl = "no-store";
        headers.XContentTypeOptions = "nosniff";
        return Results.Bytes(content, ContentType);
    }

    /// <summary>
    /// L'evento di una voce: i totali PARZIALI o non calcolabili diventano <c>null</c> (omessi dalla descrizione); lo sport e' quello della voce.
    /// Il testo dell'utente (titolo) passa cosi' com'e': lo sanifica <see cref="IcsWriter"/>.
    /// </summary>
    private static IcsEvent ToEvent(CalendarEntry entry, PlannedTotals totals) => new(
        entry.Id.ToString("D"),
        entry.Day,
        entry.Title,
        SportOf(entry.Sport),
        Complete(totals.DurationSeconds, totals.DurationPartial),
        Complete(totals.DistanceMeters, totals.DistancePartial),
        Complete(totals.LoadTss, totals.LoadPartial));

    private static double? Complete(double? value, bool partial) => !partial && value is { } v && double.IsFinite(v) ? v : null;

    private static WorkoutSport? SportOf(string sport) => sport switch
    {
        "run" => WorkoutSport.Run,
        "ride" => WorkoutSport.Ride,
        "swim" => WorkoutSport.Swim,
        "multisport" => WorkoutSport.Multisport,
        _ => null,
    };
}
