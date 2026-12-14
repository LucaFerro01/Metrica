using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Metrica.Analytics.Formulas;

namespace Metrica.Analytics;

/// <summary>
/// API di lettura dei risultati (REQ-011..REQ-018, REQ-023; dietro al gateway <c>/api/analytics</c>, percorsi senza prefisso):
/// <c>GET /activities/{activityId}/metrics</c> (<c>GetActivityMetrics</c>), <c>GET /activities/load</c> (<c>GetActivityLoadBatch</c>), <c>GET /load</c> (<c>GetLoad</c>), <c>GET /summaries</c>
/// (<c>GetSummaries</c>), <c>GET /records</c> (<c>GetRecords</c>), <c>GET /estimates</c> (<c>GetEstimates</c>) e <c>GET /compare</c>
/// (<c>GetComparison</c>). Identita' ed errori come in <see cref="ProfileEndpoints"/>: l'utente viene SOLO dal token, un'attivita' di un altro
/// utente da' lo stesso 404 di una sconosciuta, mai testo libero o valori nei messaggi.
/// </summary>
/// <remarks>
/// <para><b>Parametri.</b> Le date sono <c>yyyy-MM-dd</c> (giorni UTC), indicate una sola volta; <c>period</c> e' <c>week|month</c>; <c>sport</c> e'
/// <c>run|ride|swim|other</c>. Assenti (se obbligatori), vuoti, ripetuti o malformati: 400 <c>invalid-query</c>. Parametri sconosciuti ignorati.</para>
/// <para><b>Intervalli.</b> <c>from</c> non puo' seguire <c>to</c> e <c>to</c> non puo' essere nel futuro (oggi UTC): 400 <c>invalid-range</c>;
/// al massimo 1830 giorni (5 anni, estremi inclusi): 400 <c>range-too-large</c>. In un confronto il <c>detail</c> dice quale intervallo (A o B).
/// Costanti di carico o dati salvati non utilizzabili (non possibili se le scritture sono rispettate): 500 <c>invalid-constant</c> o <c>invalid-input</c>.</para>
/// <para><b>Aggiornamento.</b> Ogni risposta indica <c>recomputing</c> (l'utente ha un ricalcolo in coda o in corso) e la versione dell'algoritmo.</para>
/// </remarks>
public static class ReadEndpoints
{
    public const string GetActivityMetricsOperation = "GetActivityMetrics";
    public const string GetActivityLoadBatchOperation = "GetActivityLoadBatch";
    public const string GetLoadOperation = "GetLoad";
    public const string GetSummariesOperation = "GetSummaries";
    public const string GetRecordsOperation = "GetRecords";
    public const string GetEstimatesOperation = "GetEstimates";
    public const string GetComparisonOperation = "GetComparison";

    public static IEndpointRouteBuilder MapReadEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/activities/{activityId:guid}/metrics", GetActivityMetricsAsync)
            .RequireAuthorization()
            .WithName(GetActivityMetricsOperation)
            .WithTags("Metrics")
            .WithSummary("Metriche di un'attivita': carico, NP, IF, zone, record, campioni di stima, omissioni e anomalie.")
            .WithDescription(
                "activityId e' l'identificativo dell'attivita' in 'activities'. Restituisce i risultati salvati (mai lo stream ne' valori del profilo): il carico con il metodo, "
                + "potenza normalizzata (W), fattore di intensita', ritmo ogni 100 m (s), il tempo nelle zone per metrica (limiti in bpm, W o m/s), i record dell'attivita', "
                + "i campioni di VO2max (ml/kg/min) e di energia netta (kJ) con il metodo, le metriche omesse con il motivo come codice e le anomalie come codici con conteggi. "
                + "algorithmVersion e' la versione con cui i risultati sono stati calcolati; recomputing e' true se l'utente ha un ricalcolo in coda o in corso. "
                + "404 se l'attivita' non esiste, non e' dell'utente o non ha ancora risultati (stessa risposta).")
            .Produces<ActivityMetricsResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        // `/activities/load` (2 segmenti, letterale) non si sovrappone a `/activities/{activityId:guid}/metrics` (3 segmenti).
        routes.MapGet("/activities/load", GetActivityLoadBatchAsync)
            .RequireAuthorization()
            .WithName(GetActivityLoadBatchOperation)
            .WithTags("Metrics")
            .WithSummary("Carico (TSS) svolto di piu' attivita' in una sola richiesta.")
            .WithDescription(
                "ids: da 1 a 100 identificativi di attivita' (GUID nel formato canonico con trattini) separati da virgola, senza spazi ne' elementi vuoti, parametro indicato una sola volta. "
                + "Restituisce un array di {activityId, tss, method} (stesso valore e stesso metodo di 'load' in GET /activities/{activityId}/metrics) solo per le attivita' dell'utente che hanno un carico calcolato: "
                + "quelle sconosciute, di altri utenti o senza carico sono omesse (la risposta non distingue i casi). I doppioni sono restituiti una volta; l'ordine e' quello della prima comparsa in ids. "
                + "400: ids assente, ripetuto, vuoto, con piu' di 100 elementi, con un elemento vuoto o non valido (invalid-query).")
            .Produces<IReadOnlyList<ActivityLoadBatchEntry>>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        routes.MapGet("/load", GetLoadAsync)
            .RequireAuthorization()
            .WithName(GetLoadOperation)
            .WithTags("Load")
            .WithSummary("Carico giornaliero, CTL, ATL e TSB per ogni giorno dell'intervallo.")
            .WithDescription(
                "Per ogni giorno UTC di [from, to], anche senza attivita': il carico (somma dei TSS del giorno), CTL (forma), ATL (fatica) e TSB (CTL meno ATL del giorno precedente), "
                + "con le costanti dell'utente (ctlDays e atlDays, predefinite 42 e 7; PUT /load/settings). Le medie esponenziali (fattore 1/N) partono dal primo giorno con carico "
                + "dell'utente (seriesStart): lo stesso giorno ha lo stesso valore per qualsiasi from. Il parametro facoltativo sport considera solo le attivita' di quello sport. "
                + "400: parametri mancanti o malformati (invalid-query), intervallo invertito o con 'to' nel futuro (invalid-range), oltre 1830 giorni (range-too-large).")
            .Produces<LoadResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        routes.MapGet("/summaries", GetSummariesAsync)
            .RequireAuthorization()
            .WithName(GetSummariesOperation)
            .WithTags("Summaries")
            .WithSummary("Riepiloghi settimanali o mensili: volume, tempo in movimento, dislivello e carico.")
            .WithDescription(
                "Con period=week le settimane vanno dal lunedi' alla domenica (UTC), con period=month sono mesi di calendario (UTC). Ogni periodo che interseca [from, to] e' presente, "
                + "anche vuoto (con zeri), con start ed end di calendario; totali e per sport (solo gli sport con attivita'). Distanza in metri, tempo in secondi, dislivello in metri "
                + "(assente = 0), carico = somma dei TSS (le attivita' senza TSS contano 0). "
                + "400: parametri mancanti o malformati (invalid-query), intervallo invertito o con 'to' nel futuro (invalid-range), oltre 1830 giorni (range-too-large).")
            .Produces<SummariesResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        routes.MapGet("/records", GetRecordsAsync)
            .RequireAuthorization()
            .WithName(GetRecordsOperation)
            .WithTags("Records")
            .WithSummary("Record personali: potenza e tempi migliori per finestra.")
            .WithDescription(
                "Una voce per ogni finestra di ogni sport: corsa = miglior tempo (s) su 1 km, 5 km, 10 km, mezza e maratona; bici = potenza media migliore (W) su 5 s, 1, 5, 20 e 60 minuti; "
                + "nuoto = miglior tempo (s) su 100 m, 400 m e 1500 m. Il valore e' il migliore tra le attivita' dell'utente, con l'attivita' (id in 'activities') e il giorno UTC di provenienza. "
                + "Una finestra senza dati ha value, activityId e day nulli e omittedReason = insufficient-data.")
            .Produces<RecordsResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized);

        routes.MapGet("/estimates", GetEstimatesAsync)
            .RequireAuthorization()
            .WithName(GetEstimatesOperation)
            .WithTags("Estimates")
            .WithSummary("Stime indicative di VO2max, FTP e TDEE giornaliero.")
            .WithDescription(
                "Tre stime, ciascuna con valore, metodo, dati usati, confidenza, limiti (codici 'chiave=valore', mai testo libero), versione dell'algoritmo e indicative=true "
                + "(non sono consiglio medico ne' un test di laboratorio), oppure con omittedReason (insufficient-data, missing-threshold, ...). "
                + "VO2max: andamento dei campioni per attivita' con media mobile a 28 giorni, punti in [from, to]. FTP: 95% della migliore potenza media su 20 minuti nei 90 giorni fino a 'to'. "
                + "TDEE: per ogni giorno di [from, to] metabolismo basale (Mifflin-St Jeor, dal profilo in vigore) piu' energia netta delle attivita', in kJ; il profilo non compare nella risposta. "
                + "from e to sono facoltativi: 'to' e' oggi UTC e 'from' 29 giorni prima di 'to'. "
                + "400: date malformate (invalid-query), intervallo invertito o con 'to' nel futuro (invalid-range), oltre 1830 giorni (range-too-large).")
            .Produces<EstimatesResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized);

        routes.MapGet("/compare", GetComparisonAsync)
            .RequireAuthorization()
            .WithName(GetComparisonOperation)
            .WithTags("Summaries")
            .WithSummary("Confronto tra due intervalli di date.")
            .WithDescription(
                "Per ciascuna grandezza dei riepiloghi (distanza in m, tempo in movimento in s, dislivello in m, carico) e per sport: i valori dei due intervalli, la differenza assoluta B - A "
                + "e la percentuale rispetto ad A (nulla se A vale zero). Gli intervalli possono sovrapporsi. "
                + "400: parametri mancanti o malformati (invalid-query), intervallo invertito o con 'to' nel futuro (invalid-range), oltre 1830 giorni (range-too-large); il detail dice quale intervallo.")
            .Produces<CompareResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        return routes;
    }

    private static async Task<IResult> GetActivityMetricsAsync(
        Guid activityId, ClaimsPrincipal user, [FromServices] ActivityReadService service, CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        return await service.GetMetricsAsync(userId, activityId, ct) is { } metrics ? TypedResults.Ok(metrics) : ApiProblems.ActivityNotFound();
    }

    // Il parametro e' dichiarato (stringa) per il documento OpenAPI; si legge da request per distinguere assente, vuoto e ripetuto.
    private static async Task<IResult> GetActivityLoadBatchAsync(
        ClaimsPrincipal user,
        [FromQuery(Name = "ids")] string? idsText,
        HttpRequest request,
        [FromServices] ActivityReadService service,
        CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (!ReadQuery.TryRequiredGuidList(request, "ids", ReadQuery.MaxLoadIds, out var ids))
        {
            return ApiProblems.InvalidQueryList("ids", ReadQuery.MaxLoadIds);
        }

        return TypedResults.Ok(await service.GetLoadBatchAsync(userId, ids, ct));
    }

    // I parametri sono dichiarati (stringhe) per il documento OpenAPI; si leggono da request per distinguere assente, vuoto e ripetuto.
    private static async Task<IResult> GetLoadAsync(
        ClaimsPrincipal user,
        [FromQuery(Name = "from")] string? fromText,
        [FromQuery(Name = "to")] string? toText,
        [FromQuery(Name = "sport")] string? sportText,
        HttpRequest request,
        [FromServices] TimeProvider clock,
        [FromServices] PeriodReadService service,
        [FromServices] ILoggerFactory loggers,
        CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (!ReadQuery.TryRequiredDate(request, "from", out var from))
        {
            return ApiProblems.InvalidQuery("from");
        }

        if (!ReadQuery.TryRequiredDate(request, "to", out var to))
        {
            return ApiProblems.InvalidQuery("to");
        }

        if (!ReadQuery.TryOptionalSport(request, out var sport))
        {
            return ApiProblems.InvalidQuery("sport", string.Join(", ", ReadQuery.Sports));
        }

        if (ReadQuery.ValidateRange(from, to, Today(clock)) is { } rangeReason)
        {
            return ApiProblems.ReadFailure(rangeReason);
        }

        var result = await service.GetLoadAsync(userId, from, to, sport, ct);
        return result.Reason is { } reason ? StoredDataFailure(loggers, reason) : TypedResults.Ok(result.Value);
    }

    private static async Task<IResult> GetSummariesAsync(
        ClaimsPrincipal user,
        [FromQuery(Name = "period")] string? periodText,
        [FromQuery(Name = "from")] string? fromText,
        [FromQuery(Name = "to")] string? toText,
        HttpRequest request,
        [FromServices] TimeProvider clock,
        [FromServices] PeriodReadService service,
        [FromServices] ILoggerFactory loggers,
        CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (!ReadQuery.TryPeriod(request, out var period))
        {
            return ApiProblems.InvalidQuery("period", string.Join(", ", ReadQuery.Periods));
        }

        if (!ReadQuery.TryRequiredDate(request, "from", out var from))
        {
            return ApiProblems.InvalidQuery("from");
        }

        if (!ReadQuery.TryRequiredDate(request, "to", out var to))
        {
            return ApiProblems.InvalidQuery("to");
        }

        if (ReadQuery.ValidateRange(from, to, Today(clock)) is { } rangeReason)
        {
            return ApiProblems.ReadFailure(rangeReason);
        }

        var result = await service.GetSummariesAsync(userId, period, from, to, ct);
        return result.Reason is { } reason ? StoredDataFailure(loggers, reason) : TypedResults.Ok(result.Value);
    }

    private static async Task<IResult> GetRecordsAsync(ClaimsPrincipal user, [FromServices] ActivityReadService service, CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        return TypedResults.Ok(await service.GetRecordsAsync(userId, ct));
    }

    private static async Task<IResult> GetEstimatesAsync(
        ClaimsPrincipal user,
        [FromQuery(Name = "from")] string? fromText,
        [FromQuery(Name = "to")] string? toText,
        HttpRequest request,
        [FromServices] TimeProvider clock,
        [FromServices] EstimatesReadService service,
        CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (!ReadQuery.TryOptionalDate(request, "from", out var fromParameter))
        {
            return ApiProblems.InvalidQuery("from");
        }

        if (!ReadQuery.TryOptionalDate(request, "to", out var toParameter))
        {
            return ApiProblems.InvalidQuery("to");
        }

        // Predefinito: `to` = oggi UTC e `from` 29 giorni prima di `to` (30 giorni, estremi inclusi).
        var today = Today(clock);
        var to = toParameter ?? today;
        var from = fromParameter ?? ReadQuery.Before(to, EstimatesReadService.DefaultDays - 1);
        if (ReadQuery.ValidateRange(from, to, today) is { } rangeReason)
        {
            return ApiProblems.ReadFailure(rangeReason);
        }

        return TypedResults.Ok(await service.GetAsync(userId, from, to, ct));
    }

    private static async Task<IResult> GetComparisonAsync(
        ClaimsPrincipal user,
        [FromQuery(Name = "aFrom")] string? aFromText,
        [FromQuery(Name = "aTo")] string? aToText,
        [FromQuery(Name = "bFrom")] string? bFromText,
        [FromQuery(Name = "bTo")] string? bToText,
        HttpRequest request,
        [FromServices] TimeProvider clock,
        [FromServices] PeriodReadService service,
        [FromServices] ILoggerFactory loggers,
        CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (!ReadQuery.TryRequiredDate(request, "aFrom", out var aFrom))
        {
            return ApiProblems.InvalidQuery("aFrom");
        }

        if (!ReadQuery.TryRequiredDate(request, "aTo", out var aTo))
        {
            return ApiProblems.InvalidQuery("aTo");
        }

        if (!ReadQuery.TryRequiredDate(request, "bFrom", out var bFrom))
        {
            return ApiProblems.InvalidQuery("bFrom");
        }

        if (!ReadQuery.TryRequiredDate(request, "bTo", out var bTo))
        {
            return ApiProblems.InvalidQuery("bTo");
        }

        var today = Today(clock);
        if (ReadQuery.ValidateRange(aFrom, aTo, today) is { } aReason)
        {
            return ApiProblems.ReadFailure(aReason, "A");
        }

        if (ReadQuery.ValidateRange(bFrom, bTo, today) is { } bReason)
        {
            return ApiProblems.ReadFailure(bReason, "B");
        }

        var result = await service.CompareAsync(userId, aFrom, aTo, bFrom, bTo, ct);
        return result.Reason is { } reason ? StoredDataFailure(loggers, reason) : TypedResults.Ok(result.Value);
    }

    /// <summary>
    /// Errore dovuto ai dati salvati (500): lo si segnala nel log con il solo codice, cosi' chi gestisce il servizio lo vede; mai dati, valori
    /// o identificativi dell'utente.
    /// </summary>
    private static IResult StoredDataFailure(ILoggerFactory loggers, string reason)
    {
        loggers.CreateLogger("Metrica.Analytics.Read").LogWarning("Lettura non riuscita per dati salvati non utilizzabili: {Code}", reason);
        return ApiProblems.ReadFailure(reason);
    }

    private static DateOnly Today(TimeProvider clock) => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
}
