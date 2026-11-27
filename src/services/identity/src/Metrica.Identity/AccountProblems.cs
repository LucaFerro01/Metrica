using Microsoft.AspNetCore.Http;

namespace Metrica.Identity;

/// <summary>
/// Errori degli endpoint degli account come <c>ProblemDetails</c> (RFC 7807, REQ-027). <c>type</c>
/// (<c>urn:metrica:problem:&lt;codice&gt;</c>), <c>title</c> e <c>status</c> sono stabili per ogni caso e il <c>detail</c> e' un
/// testo fisso: mai il valore ricevuto, l'email, l'esistenza di un account o il testo di un'eccezione. Gli stati sono
/// quelli dei vincoli globali del piano; <c>invalid-credentials</c> e' 400 e non 401 di proposito (il web non lo confonde con
/// una sessione scaduta).
/// </summary>
internal static class AccountProblems
{
    private const string TypePrefix = "urn:metrica:problem:";

    /// <summary>Il testo di <c>invalid-credentials</c> e' uguale per email sconosciuta, password errata e account bloccato.</summary>
    public static IResult InvalidCredentials() =>
        Problem("invalid-credentials", StatusCodes.Status400BadRequest, "Credenziali non valide", "Email o password non corretti.");

    public static IResult InvalidEmail() =>
        Problem("invalid-email", StatusCodes.Status400BadRequest, "Email non valida", "L'indirizzo email non è valido.");

    public static IResult InvalidDisplayName() =>
        Problem("invalid-display-name", StatusCodes.Status400BadRequest, "Nome non valido",
            $"Il nome deve avere da 1 a {AppUser.DisplayNameMaxLength} caratteri e nessun carattere di controllo.");

    public static IResult WeakPassword() =>
        Problem("weak-password", StatusCodes.Status400BadRequest, "Password non valida",
            $"La password deve avere da {PasswordPolicy.MinLength} a {PasswordPolicy.MaxLength} caratteri.");

    public static IResult CurrentPasswordWrong() =>
        Problem("current-password-wrong", StatusCodes.Status400BadRequest, "Password attuale errata", "La password attuale non è corretta.");

    public static IResult Malformed() =>
        Problem("malformed-request", StatusCodes.Status400BadRequest, "Richiesta non valida",
            "Il corpo della richiesta non è un JSON valido.");

    public static IResult Unauthenticated() =>
        Problem("unauthenticated", StatusCodes.Status401Unauthorized, "Sessione assente", "Serve una sessione valida.");

    public static IResult EmailInUse() =>
        Problem("email-in-use", StatusCodes.Status409Conflict, "Email già in uso", "Esiste già un account con questa email.");

    public static IResult AlreadyHasPassword() =>
        Problem("already-has-password", StatusCodes.Status409Conflict, "Password già impostata", "L'account ha già una password.");

    public static IResult InvalidReturnUrl() =>
        Problem("invalid-return-url", StatusCodes.Status400BadRequest, "Indirizzo di ritorno non valido",
            "L'indirizzo di ritorno deve essere un percorso locale.");

    public static IResult StravaUnavailable() =>
        Problem("strava-unavailable", StatusCodes.Status404NotFound, "Strava non disponibile", "L'accesso con Strava non è disponibile.");

    public static IResult StravaAlreadyLinked() =>
        Problem("strava-already-linked", StatusCodes.Status409Conflict, "Strava già collegato",
            "Questo atleta Strava, o questo account, ha già un collegamento Strava.");

    public static IResult StravaLastLogin() =>
        Problem("strava-last-login", StatusCodes.Status409Conflict, "Unico modo di accesso",
            "Strava è l'unico modo di accesso: imposta prima email e password.");

    public static IResult RateLimited() =>
        Problem("rate-limited", StatusCodes.Status429TooManyRequests, "Troppe richieste", "Troppe richieste: riprova tra poco.");

    public static IResult Internal() =>
        Problem("internal-error", StatusCodes.Status500InternalServerError, "Errore interno", "Errore interno.");

    private static IResult Problem(string code, int status, string title, string detail) =>
        Results.Problem(detail: detail, statusCode: status, title: title, type: TypePrefix + code);
}
