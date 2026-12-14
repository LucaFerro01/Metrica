namespace Metrica.TrainingPlan.Core;

/// <summary>Sport di un'attivita' svolta come lo vede il matching; <see cref="Other"/> non si abbina mai in automatico.</summary>
public enum ActivitySport
{
    Run,
    Ride,
    Swim,
    Other,
}

/// <summary>
/// Fatti di un allenamento pianificato utili al matching. I valori pianificati sono calcolati senza soglie dai soli step a tempo o a distanza
/// (<c>null</c> se non calcolabili). Gli id si confrontano in modo ordinale; il giorno e' il giorno UTC della voce di calendario.
/// </summary>
public sealed record PlannedWorkoutFacts(string Id, DateOnly Day, WorkoutSport Sport, double? PlannedDurationSeconds, double? PlannedDistanceMeters);

/// <summary>Fatti di un'attivita' svolta utili al matching: giorno UTC, inizio (solo per l'ordine stabile), durata in movimento e distanza.</summary>
public sealed record ActivityFacts(string Id, DateOnly Day, DateTimeOffset StartedAt, ActivitySport Sport, double? MovingSeconds, double? DistanceMeters);

/// <summary>Stato di un abbinamento (REQ-025): automatico, manuale (scelto o confermato dall'atleta) o sciolto (mai riproposto).</summary>
public enum MatchState
{
    Automatic,
    Manual,
    Dissolved,
}

/// <summary>Una coppia allenamento-attivita' con il suo stato; <see cref="DissolvedReason"/> (un codice di <see cref="MatchReasons"/>) solo se sciolta.</summary>
public sealed record ExistingMatch(string WorkoutId, string ActivityId, MatchState State, string? DissolvedReason);

/// <summary>Il criterio che ha deciso un abbinamento automatico: lo scarto relativo minore.</summary>
public enum MatchCriterion
{
    Duration,
    Distance,
}

/// <summary>Tracciato di un abbinamento automatico (REQ-029): regola, punteggio, tolleranza usata, criterio decisivo e valori confrontati.</summary>
public sealed record MatchExplanation(
    string RuleId,
    double Score,
    double Tolerance,
    MatchCriterion Criterion,
    double PlannedValue,
    double ActualValue,
    double RelativeGap);

/// <summary>Abbinamento automatico proposto da <see cref="Matcher.Solve"/>.</summary>
public sealed record AutoMatch(string WorkoutId, string ActivityId, MatchExplanation Explanation);

/// <summary>Allenamento non abbinabile in automatico, con il motivo (<see cref="MatchReasons.Multisport"/> o <see cref="MatchReasons.NoPlannedValues"/>).</summary>
public sealed record NotMatchable(string WorkoutId, string Reason);

/// <summary>Esito di <see cref="Matcher.Solve"/>: abbinamenti automatici (ordinati per id allenamento e attivita') e allenamenti non abbinabili.</summary>
public sealed record MatchSolution(IReadOnlyList<AutoMatch> Matches, IReadOnlyList<NotMatchable> NotMatchable);

/// <summary>Codici stabili dei motivi di scioglimento, rimozione e non abbinabilita'.</summary>
public static class MatchReasons
{
    /// <summary>Allenamento multisport: mai abbinato (REQ-027).</summary>
    public const string Multisport = "multisport";

    /// <summary>Nessuna durata ne' distanza pianificata calcolabile: non abbinabile in automatico, ma a mano si'.</summary>
    public const string NoPlannedValues = "no-planned-values";

    /// <summary>Sciolta dall'atleta.</summary>
    public const string AthleteDissolved = "athlete-dissolved";

    /// <summary>La coppia precedente dell'allenamento e' stata sostituita da un abbinamento manuale (DEC-020).</summary>
    public const string ManualReplaced = "manual-replaced";

    /// <summary>L'attivita' e' stata abbinata a mano a un'altra voce (DEC-020).</summary>
    public const string ActivityReassigned = "activity-reassigned";

    /// <summary>La voce e' stata spostata oltre +-3 giorni UTC dall'attivita' (DEC-020).</summary>
    public const string EntryMoved = "entry-moved";

    /// <summary>Lo sport della voce e' cambiato (o e' diventata multisport) (DEC-020).</summary>
    public const string SportChanged = "sport-changed";

    /// <summary>L'attivita' e' stata rimossa: la coppia decade (REQ-026).</summary>
    public const string ActivityRemoved = "activity-removed";

    /// <summary>Un abbinamento automatico non e' piu' proposto dopo il ricalcolo.</summary>
    public const string Reevaluated = "reevaluated";

    /// <summary>Abbinamento automatico creato dal ricalcolo.</summary>
    public const string AutomaticCreated = "automatic";

    /// <summary>Abbinamento manuale creato dall'atleta.</summary>
    public const string ManualCreated = "manual";

    /// <summary>Abbinamento automatico confermato dall'atleta.</summary>
    public const string Confirmed = "confirmed";
}
