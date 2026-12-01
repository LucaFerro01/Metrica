using Microsoft.AspNetCore.Http;

namespace Metrica.Identity;

/// <summary>
/// Errori degli endpoint interni (<c>/internal/*</c>) come <c>ProblemDetails</c> (<c>urn:metrica:problem:&lt;codice&gt;</c>), con testi
/// FISSI: mai l'id utente, l'id dell'atleta, il token, il corpo ricevuto o il motivo di un rifiuto. <c>not-found</c> e'
/// uguale per atleta sconosciuto e per atleta di cui non si deve dire altro. I rifiuti di corpo non valido riusano
/// <see cref="AccountProblems.Malformed"/> e quelli di frequenza <see cref="AccountProblems.RateLimited"/>.
/// </summary>
internal static class InternalProblems
{
    private const string TypePrefix = "urn:metrica:problem:";

    public static IResult Unauthorized() =>
        Problem("unauthorized-caller", StatusCodes.Status401Unauthorized, "Chiamante non autorizzato", "Serve il token del servizio chiamante.");

    public static IResult InvalidRequest() =>
        Problem("invalid-request", StatusCodes.Status400BadRequest, "Richiesta non valida", "I dati della richiesta non sono validi.");

    public static IResult NotLinked() =>
        Problem("not-linked", StatusCodes.Status404NotFound, "Strava non collegato", "L'utente non ha un collegamento Strava.");

    public static IResult NotFound() =>
        Problem("not-found", StatusCodes.Status404NotFound, "Non trovato", "Risorsa non trovata.");

    public static IResult ReauthRequired() =>
        Problem("reauth-required", StatusCodes.Status409Conflict, "Collegamento da rifare", "Il collegamento Strava va rifatto dall'utente.");

    public static IResult TemporarilyUnavailable() =>
        Problem("temporarily-unavailable", StatusCodes.Status503ServiceUnavailable, "Temporaneamente non disponibile", "Riprova tra poco.");

    private static IResult Problem(string code, int status, string title, string detail) =>
        Results.Problem(detail: detail, statusCode: status, title: title, type: TypePrefix + code);
}
