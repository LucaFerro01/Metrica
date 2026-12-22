using Microsoft.AspNetCore.Http;

namespace Metrica.TrainingPlan;

/// <summary>
/// Codici stabili degli errori GLOBALI (suffisso di <c>type</c>), validi per ogni endpoint: li produce <see cref="UnhandledErrorMiddleware"/> per le
/// richieste che il servizio non puo' nemmeno leggere. Gli errori specifici di un endpoint (<c>invalid-body</c>, <c>validation-failed</c>, ...) restano quelli di
/// <see cref="ApiErrorCodes"/>: il gestore globale non li tocca. <c>internal-error</c> (500) e' <see cref="ApiErrorCodes.InternalError"/>.
/// </summary>
public static class GlobalErrorCodes
{
    /// <summary>400: richiesta HTTP malformata (corpo troncato, intestazioni non valide), rifiutata dal server prima o durante la lettura.</summary>
    public const string BadRequest = "bad-request";

    /// <summary>408: il client non ha completato la richiesta nel tempo concesso.</summary>
    public const string RequestTimeout = "request-timeout";

    /// <summary>413: il corpo supera il limite del server.</summary>
    public const string PayloadTooLarge = "payload-too-large";

    /// <summary>415: un corpo e' presente ma non e' <c>application/json</c>.</summary>
    public const string UnsupportedMediaType = "unsupported-media-type";
}

/// <summary>
/// Risposte di errore globali: <c>type</c> e <c>title</c> stabili, <c>detail</c> fisso. Mai il messaggio di un'eccezione, un valore ricevuto o un identificativo.
/// Nessun valore di <c>detail</c> dipende dalla richiesta.
/// </summary>
internal static class GlobalProblems
{
    /// <summary>Problema per l'errore del client con lo stato dato (400, 408, 413, 415); ogni altro stato 4xx e' una richiesta non valida generica con quello stato.</summary>
    public static IResult ClientError(HttpContext context, int status) => status switch
    {
        StatusCodes.Status408RequestTimeout => Build(context, GlobalErrorCodes.RequestTimeout, "Richiesta scaduta", status, "La richiesta non e' stata completata nel tempo concesso."),
        StatusCodes.Status413PayloadTooLarge => Build(context, GlobalErrorCodes.PayloadTooLarge, "Corpo troppo grande", status, "Il corpo della richiesta supera la dimensione massima."),
        StatusCodes.Status415UnsupportedMediaType => Build(context, GlobalErrorCodes.UnsupportedMediaType, "Tipo di contenuto non supportato", status, "Il corpo deve essere application/json."),
        >= 400 and < 500 => Build(context, GlobalErrorCodes.BadRequest, "Richiesta non valida", status, "La richiesta non e' ben formata."),
        _ => Build(context, GlobalErrorCodes.BadRequest, "Richiesta non valida", StatusCodes.Status400BadRequest, "La richiesta non e' ben formata."),
    };

    /// <summary>Errore interno: sempre lo stesso problema, con il solo <c>traceId</c> (il filo per ritrovare la richiesta nei log).</summary>
    public static IResult InternalError(HttpContext context) =>
        Build(context, ApiErrorCodes.InternalError, "Errore interno", StatusCodes.Status500InternalServerError, "Il servizio non e' riuscito a completare la richiesta.");

    private static IResult Build(HttpContext context, string code, string title, int status, string detail) =>
        Results.Problem(
            type: ApiProblems.TypeOf(code),
            title: title,
            statusCode: status,
            detail: detail,
            extensions: new Dictionary<string, object?> { ["traceId"] = System.Diagnostics.Activity.Current?.Id ?? context.TraceIdentifier });
}
