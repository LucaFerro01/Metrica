using Microsoft.AspNetCore.Http;

namespace Metrica.TrainingPlan;

/// <summary>Errore su un campo: nome del campo come nel JSON e codice stabile (<c>type</c> con prefisso <c>urn:metrica:problem:</c>). Mai testo libero ne' valori.</summary>
/// <param name="Field">Nome del campo come nel JSON.</param>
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
    public const string InternalError = "internal-error";

    // Template.
    public const string TemplateNotFound = "template-not-found";
    public const string VersionConflict = "version-conflict";
    public const string PreconditionRequired = "precondition-required";
    public const string InvalidIfMatch = "invalid-if-match";
    public const string LimitExceeded = "limit-exceeded";
    public const string StoredDocumentInvalid = "stored-document-invalid";

    // Calendario.
    public const string EntryNotFound = "entry-not-found";
    public const string InvalidRange = "invalid-range";
    public const string RangeTooLarge = "range-too-large";

    // Piani.
    public const string PlanNotFound = "plan-not-found";
    public const string PlanNotApplied = "plan-not-applied";

    // Codici dei campi (come in analytics; i codici del documento vengono dal Core).
    public const string Required = "required";
    public const string InvalidType = "invalid-type";
    public const string OutOfRange = "out-of-range";
    public const string UnknownValue = "unknown-value";
    public const string UnknownField = "unknown-field";
    public const string SportMismatch = "sport-mismatch";
    public const string InvalidFormat = "invalid-format";

    /// <summary>Campi che non si possono dare insieme (<c>templateId</c> con <c>sport</c> o <c>document</c>).</summary>
    public const string ExclusiveFields = "exclusive-fields";

    /// <summary>Il documento non e' leggibile dal lettore stretto del Core (proprieta', discriminatori o enumerazioni sconosciuti, tipi errati).</summary>
    public const string InvalidDocument = "invalid-document";
}

/// <summary>Risposte di errore dell'API: <c>type</c> e <c>title</c> stabili, <c>detail</c> fisso, mai un valore del piano o un identificativo.</summary>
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

    /// <summary>400 per un parametro di query enumerato: il <c>detail</c> elenca i valori ammessi, mai quello ricevuto.</summary>
    public static IResult InvalidQuery(string parameter, string allowed) =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.InvalidQuery),
            title: "Parametro non valido",
            statusCode: StatusCodes.Status400BadRequest,
            detail: $"Il parametro '{parameter}' deve essere uno tra: {allowed}; indicato una sola volta.");

    /// <summary>404 identico per un template inesistente e per uno di un altro utente (REQ-039).</summary>
    public static IResult TemplateNotFound() =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.TemplateNotFound),
            title: "Template non trovato",
            statusCode: StatusCodes.Status404NotFound,
            detail: "Il template richiesto non esiste.");

    public static IResult PreconditionRequired() =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.PreconditionRequired),
            title: "Versione richiesta",
            statusCode: StatusCodes.Status428PreconditionRequired,
            detail: "La richiesta deve indicare la versione letta nell'intestazione If-Match (l'ETag ricevuto).");

    public static IResult InvalidIfMatch() =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.InvalidIfMatch),
            title: "If-Match non valido",
            statusCode: StatusCodes.Status400BadRequest,
            detail: "If-Match deve contenere un solo ETag forte tra virgolette, come quello ricevuto (ad esempio \"3\"); '*' non è accettato.");

    public static IResult VersionConflict() =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.VersionConflict),
            title: "Versione superata",
            statusCode: StatusCodes.Status409Conflict,
            detail: "Il template è cambiato dopo l'ultima lettura: rileggilo e riprova.");

    /// <summary>409: l'utente ha raggiunto il tetto di template (testo fisso: non dice quanti ne ha).</summary>
    public static IResult LimitExceeded() =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.LimitExceeded),
            title: "Troppi template",
            statusCode: StatusCodes.Status409Conflict,
            detail: "Hai già il numero massimo di template: cancellane qualcuno prima di crearne altri.");

    /// <summary>500: un documento salvato non e' leggibile dal Core. Testo fisso, nessun dato del documento.</summary>
    public static IResult StoredDocumentInvalid() =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.StoredDocumentInvalid),
            title: "Dati salvati non utilizzabili",
            statusCode: StatusCodes.Status500InternalServerError,
            detail: "Il documento salvato non è utilizzabile.");

    // ---------- calendario ----------

    /// <summary>404 identico per una voce inesistente e per una di un altro utente (REQ-039).</summary>
    public static IResult EntryNotFound() =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.EntryNotFound),
            title: "Voce non trovata",
            statusCode: StatusCodes.Status404NotFound,
            detail: "La voce di calendario richiesta non esiste.");

    /// <summary>409: la voce e' cambiata dopo l'ultima lettura (stesso <c>type</c> dei template, testo della voce).</summary>
    public static IResult EntryVersionConflict() =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.VersionConflict),
            title: "Versione superata",
            statusCode: StatusCodes.Status409Conflict,
            detail: "La voce è cambiata dopo l'ultima lettura: rileggila e riprova.");

    /// <summary>409: l'utente ha raggiunto il tetto di voci di calendario (testo fisso: non dice quante ne ha).</summary>
    public static IResult EntryLimitExceeded() =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.LimitExceeded),
            title: "Troppe voci di calendario",
            statusCode: StatusCodes.Status409Conflict,
            detail: "Hai già il numero massimo di voci di calendario: cancellane qualcuna prima di aggiungerne altre.");

    /// <summary>400 per una data di query mancante, ripetuta o non <c>yyyy-MM-dd</c>: il <c>detail</c> nomina il parametro, mai il valore ricevuto (come analytics).</summary>
    public static IResult InvalidDateQuery(string parameter) =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.InvalidQuery),
            title: "Parametro non valido",
            statusCode: StatusCodes.Status400BadRequest,
            detail: $"Il parametro '{parameter}' deve essere una data nel formato yyyy-MM-dd, indicata una sola volta.");

    /// <summary>400: <c>from</c> segue <c>to</c> (a differenza di analytics, <c>to</c> puo' stare nel futuro: il calendario pianifica).</summary>
    public static IResult InvalidRange() =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.InvalidRange),
            title: "Intervallo non valido",
            statusCode: StatusCodes.Status400BadRequest,
            detail: "L'intervallo non è valido: 'from' non può seguire 'to'.");

    // ---------- piani ----------

    /// <summary>404 identico per un piano inesistente e per uno di un altro utente (REQ-039).</summary>
    public static IResult PlanNotFound() =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.PlanNotFound),
            title: "Piano non trovato",
            statusCode: StatusCodes.Status404NotFound,
            detail: "Il piano richiesto non esiste.");

    /// <summary>409: il piano e' cambiato dopo l'ultima lettura (stesso <c>type</c> di template e voci, testo del piano).</summary>
    public static IResult PlanVersionConflict() =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.VersionConflict),
            title: "Versione superata",
            statusCode: StatusCodes.Status409Conflict,
            detail: "Il piano � cambiato dopo l'ultima lettura (o le sue voci di calendario sono cambiate durante l'operazione): rileggilo e riprova.");

    /// <summary>409: l'utente ha raggiunto il tetto di piani (testo fisso: non dice quanti ne ha).</summary>
    public static IResult PlanLimitExceeded() =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.LimitExceeded),
            title: "Troppi piani",
            statusCode: StatusCodes.Status409Conflict,
            detail: "Hai gi� il numero massimo di piani: cancellane qualcuno prima di crearne altri.");

    /// <summary>400: il confronto richiede un piano con la data di inizio (applicato o con <c>startDate</c> nel documento).</summary>
    public static IResult PlanNotApplied() =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.PlanNotApplied),
            title: "Piano senza data di inizio",
            statusCode: StatusCodes.Status400BadRequest,
            detail: "Il piano non ha una data di inizio: applicalo al calendario (apply) prima di confrontarlo.");

    /// <summary>400: oltre <see cref="CalendarService.MaxRangeDays"/> giorni con gli estremi.</summary>
    public static IResult RangeTooLarge() =>
        Results.Problem(
            type: TypeOf(ApiErrorCodes.RangeTooLarge),
            title: "Intervallo troppo ampio",
            statusCode: StatusCodes.Status400BadRequest,
            detail: $"L'intervallo supera il massimo di {CalendarService.MaxRangeDays} giorni.");
}
