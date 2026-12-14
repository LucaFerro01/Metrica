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
}
