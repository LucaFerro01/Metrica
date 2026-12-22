using Microsoft.AspNetCore.Http;

namespace Metrica.TrainingPlan;

/// <summary>Codici stabili degli errori dell'API di abbinamento (suffisso di <c>type</c>), oltre a quelli di <see cref="ApiErrorCodes"/>.</summary>
public static class MatchApiErrorCodes
{
    /// <summary>404 identico per un'attivita' inesistente, di un altro utente o rimossa.</summary>
    public const string ActivityNotFound = "activity-not-found";

    /// <summary>422: l'attivita' non puo' essere abbinata alla voce (sport, finestra di +-3 giorni, multisport).</summary>
    public const string ActivityNotCandidate = "activity-not-candidate";

    /// <summary>409: la voce non ha un abbinamento in vigore da sciogliere.</summary>
    public const string NoActiveMatch = "no-active-match";
}

/// <summary>Motivi (campo <c>reason</c>) di <see cref="MatchApiErrorCodes.ActivityNotCandidate"/>.</summary>
internal static class NotCandidateReasons
{
    public const string Multisport = "multisport";
    public const string SportMismatch = "sport-mismatch";
    public const string OutsideWindow = "outside-window";
}

/// <summary>Risposte di errore dell'API di abbinamento: testi fissi, mai un valore ricevuto o un identificativo.</summary>
internal static class MatchApiProblems
{
    public static IResult ActivityNotFound() =>
        Results.Problem(
            type: ApiProblems.TypeOf(MatchApiErrorCodes.ActivityNotFound),
            title: "Attività non trovata",
            statusCode: StatusCodes.Status404NotFound,
            detail: "L'attività richiesta non esiste.");

    public static IResult ActivityNotCandidate(string reason) =>
        Results.Problem(
            type: ApiProblems.TypeOf(MatchApiErrorCodes.ActivityNotCandidate),
            title: "Attività non abbinabile",
            statusCode: StatusCodes.Status422UnprocessableEntity,
            detail: "L'attività non può essere abbinata a questa voce: stesso sport singolo e al massimo 3 giorni UTC di distanza.",
            extensions: new Dictionary<string, object?> { ["reason"] = reason });

    public static IResult NoActiveMatch() =>
        Results.Problem(
            type: ApiProblems.TypeOf(MatchApiErrorCodes.NoActiveMatch),
            title: "Nessun abbinamento da sciogliere",
            statusCode: StatusCodes.Status409Conflict,
            detail: "La voce non ha un abbinamento in vigore.");
}
