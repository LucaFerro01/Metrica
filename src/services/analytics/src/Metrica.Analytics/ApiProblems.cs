using Microsoft.AspNetCore.Http;

namespace Metrica.Analytics;

/// <summary>Errore su un campo: nome del campo come nel JSON e codice stabile (<c>type</c> con prefisso <c>urn:metrica:problem:</c>). Mai testo libero ne' valori.</summary>
/// <param name="Field">Nome del campo (<c>kind</c>, <c>validFrom</c>, <c>value</c>, <c>limits</c>, <c>ctlDays</c>, <c>atlDays</c>, <c>metric</c> o <c>body</c>).</param>
/// <param name="Type">Codice dell'errore come URN, ad esempio <c>urn:metrica:problem:out-of-range</c>.</param>
public sealed record FieldError(string Field, string Type);

/// <summary>
/// Corpo delle risposte 400 per dati non validi (<c>application/problem+json</c>): i campi di un <c>ProblemDetails</c> piu' l'elenco
/// degli errori per campo. Il <c>detail</c> e' un testo fisso: non riporta mai il valore ricevuto.
/// </summary>
/// <param name="Type"><c>urn:metrica:problem:validation-failed</c>.</param>
/// <param name="Title">Titolo fisso.</param>
/// <param name="Status">400.</param>
/// <param name="Detail">Testo fisso.</param>
/// <param name="Errors">Un errore per campo non valido.</param>
public sealed record ValidationProblem(string Type, string Title, int Status, string Detail, IReadOnlyList<FieldError> Errors);

/// <summary>Codici stabili degli errori (suffisso di <c>type</c>). Ogni codice descrive il tipo di problema, mai il dato.</summary>
public static class ApiErrorCodes
{
    public const string ValidationFailed = "validation-failed";
    public const string InvalidBody = "invalid-body";
    public const string InvalidQuery = "invalid-query";
    public const string ProfileValueNotFound = "profile-value-not-found";
    public const string ProposalNotFound = "proposal-not-found";
    public const string ProposalNotPending = "proposal-not-pending";
    public const string ProposalValueInvalid = "proposal-value-invalid";
    public const string ProfileValueLimit = "profile-value-limit";
    public const string ActivityNotFound = "activity-not-found";

    // Letture: motivi della libreria delle formule (OmissionReasons) che diventano codici di errore con lo stesso nome.
    public const string InvalidRange = "invalid-range";
    public const string RangeTooLarge = "range-too-large";
    public const string InvalidConstant = "invalid-constant";
    public const string InvalidInput = "invalid-input";

    // Codici dei campi.
    public const string Required = "required";
    public const string InvalidType = "invalid-type";
    public const string InvalidFormat = "invalid-format";
    public const string NotFinite = "not-finite";
    public const string OutOfRange = "out-of-range";
    public const string UnknownKind = "unknown-kind";
    public const string UnknownValue = "unknown-value";
    public const string UnknownField = "unknown-field";
    public const string UnknownMetric = "unknown-metric";
    public const string InvalidCount = "invalid-count";
    public const string NotMonotonic = "not-monotonic";

    /// <summary>La FC a riposo non e' inferiore alla FC massima in vigore alla stessa data.</summary>
    public const string RestNotBelowMax = "hr-rest-not-below-hr-max";
}

/// <summary>Risposte di errore dell'API: <c>type</c> e <c>title</c> stabili, <c>detail</c> fisso, mai un valore del profilo o un identificativo.</summary>
internal static class ApiProblems
{
    private const string TypePrefix = "urn:metrica:problem:";

    public static string TypeOf(string code) => TypePrefix + code;

    public static FieldError Field(string field, string code) => new(field, TypeOf(code));

    public static IResult Validation(IReadOnlyList<FieldError> errors) =>
        Results.Json(
            new ValidationProblem(
                TypeOf(ApiErrorCodes.ValidationFailed),
                "Dati non validi",
                StatusCodes.Status400BadRequest,
                "Uno o più campi non sono validi: vedi 'errors'.",
                errors),
            contentType: "application/problem+json",
            statusCode: StatusCodes.Status400BadRequest);

    public static IResult InvalidBody() =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.InvalidBody),
            title: "Corpo non valido",
            statusCode: StatusCodes.Status400BadRequest,
            detail: "Il corpo deve essere un oggetto JSON di dimensione contenuta.");

    /// <summary>400 per un parametro di query: il <c>detail</c> nomina il parametro, mai il valore ricevuto.</summary>
    public static IResult InvalidQuery(string parameter) =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.InvalidQuery),
            title: "Parametro non valido",
            statusCode: StatusCodes.Status400BadRequest,
            detail: $"Il parametro '{parameter}' deve essere una data nel formato yyyy-MM-dd, indicata una sola volta.");

    /// <summary>400 per un parametro di query enumerato (<c>period</c>, <c>sport</c>): il <c>detail</c> elenca i valori ammessi, mai quello ricevuto.</summary>
    public static IResult InvalidQuery(string parameter, string allowed) =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.InvalidQuery),
            title: "Parametro non valido",
            statusCode: StatusCodes.Status400BadRequest,
            detail: $"Il parametro '{parameter}' deve essere uno tra: {allowed}; indicato una sola volta.");

    /// <summary>
    /// 400 per un parametro di query che e' un elenco di GUID (<c>ids</c>): il <c>detail</c> dice il formato e il massimo, mai il valore
    /// ricevuto ne' quale elemento e' errato.
    /// </summary>
    public static IResult InvalidQueryList(string parameter, int max) =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.InvalidQuery),
            title: "Parametro non valido",
            statusCode: StatusCodes.Status400BadRequest,
            detail: $"Il parametro '{parameter}' deve contenere da 1 a {max} identificativi (GUID nel formato canonico) separati da virgola, senza spazi ne' elementi vuoti, indicato una sola volta.");

    public static IResult ActivityNotFound() =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.ActivityNotFound),
            title: "Attività non trovata",
            statusCode: StatusCodes.Status404NotFound,
            detail: "L'attività richiesta non esiste.");

    /// <summary>
    /// Errore di una lettura dal motivo della libreria: intervallo invertito o nel futuro (<c>invalid-range</c>) o troppo ampio
    /// (<c>range-too-large</c>), 400; costanti o dati salvati non utilizzabili (<c>invalid-constant</c>, <c>invalid-input</c>), 500 (non
    /// dipendono dalla richiesta: le scritture li impediscono). <paramref name="interval"/> nomina l'intervallo di un confronto (<c>A</c> o <c>B</c>).
    /// Testi fissi: mai le date o i valori ricevuti.
    /// </summary>
    public static IResult ReadFailure(string reason, string? interval = null)
    {
        var which = interval is null ? "L'intervallo" : $"L'intervallo {interval}";
        return reason switch
        {
            ApiErrorCodes.InvalidRange => Results.Problem(
                type: TypeOf(ApiErrorCodes.InvalidRange),
                title: "Intervallo non valido",
                statusCode: StatusCodes.Status400BadRequest,
                detail: $"{which} non è valido: 'from' non può seguire 'to' e 'to' non può essere nel futuro (oggi UTC)."),
            ApiErrorCodes.RangeTooLarge => Results.Problem(
                type: TypeOf(ApiErrorCodes.RangeTooLarge),
                title: "Intervallo troppo ampio",
                statusCode: StatusCodes.Status400BadRequest,
                detail: $"{which} supera il massimo di {Formulas.Fitness.MaxRangeDays} giorni."),
            ApiErrorCodes.InvalidConstant => Results.Problem(
                type: TypeOf(ApiErrorCodes.InvalidConstant),
                title: "Costanti di carico non valide",
                statusCode: StatusCodes.Status500InternalServerError,
                detail: "Le costanti di carico salvate non sono utilizzabili."),
            _ => Results.Problem(
                type: TypeOf(ApiErrorCodes.InvalidInput),
                title: "Dati salvati non utilizzabili",
                statusCode: StatusCodes.Status500InternalServerError,
                detail: "I dati salvati non sono utilizzabili per il calcolo."),
        };
    }

    public static IResult ValueNotFound() =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.ProfileValueNotFound),
            title: "Valore non trovato",
            statusCode: StatusCodes.Status404NotFound,
            detail: "Il valore del profilo richiesto non esiste.");

    public static IResult ProposalNotFound() =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.ProposalNotFound),
            title: "Proposta non trovata",
            statusCode: StatusCodes.Status404NotFound,
            detail: "La proposta richiesta non esiste.");

    public static IResult Conflict(string code, string title, string detail) =>
        Results.Problem(type: TypeOf(code), title: title, statusCode: StatusCodes.Status409Conflict, detail: detail);

    public static IResult ProposalNotPending() =>
        Conflict(ApiErrorCodes.ProposalNotPending, "Proposta già decisa", "La proposta non è più in attesa.");

    public static IResult ProposalValueInvalid() =>
        Conflict(ApiErrorCodes.ProposalValueInvalid, "Proposta non applicabile", "Il valore proposto non è accettabile per il profilo.");

    /// <summary>409: l'utente ha raggiunto il tetto di valori per quel tipo (testo fisso: non dice quale tipo ne' quanti).</summary>
    public static IResult ProfileValueLimit() =>
        Conflict(
            ApiErrorCodes.ProfileValueLimit,
            "Troppi valori",
            "Il profilo ha già il numero massimo di valori per questo tipo: cancellane qualcuno prima di aggiungerne altri.");

    public static IResult RestNotBelowMax() =>
        Conflict(
            ApiErrorCodes.RestNotBelowMax,
            "Profilo incoerente",
            "La modifica lascerebbe la frequenza a riposo non inferiore alla frequenza massima in vigore alla stessa data.");
}
