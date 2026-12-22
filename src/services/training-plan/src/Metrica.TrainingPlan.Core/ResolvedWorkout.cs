namespace Metrica.TrainingPlan.Core;

/// <summary>Codici dei motivi per cui uno step, una durata o un carico non si risolvono o non si calcolano.</summary>
public static class StepReasons
{
    /// <summary>Manca la soglia a cui si riferisce la percentuale (o la FC massima).</summary>
    public const string MissingThreshold = "missing-threshold";

    /// <summary>La soglia c'e' ma non e' utilizzabile (non finita, zero o negativa; per il carico anche FC massima non sopra quella a riposo).</summary>
    public const string InvalidThreshold = "invalid-threshold";

    /// <summary>Manca la zona: il set della grandezza e' assente o omesso, oppure non contiene il numero di zona.</summary>
    public const string MissingZone = "missing-zone";

    /// <summary>La fascia di zona o il set non sono utilizzabili (unita' non coerente, limiti non validi).</summary>
    public const string InvalidZone = "invalid-zone";

    /// <summary>Lo step non ha ne' target relativo ne' assoluto.</summary>
    public const string NoTarget = "no-target";

    /// <summary>Il target contiene valori non validi (non finiti, negativi, percentuale mancante).</summary>
    public const string InvalidTarget = "invalid-target";

    /// <summary>Lo step e' a fine libera: durata, distanza e carico non sono calcolabili.</summary>
    public const string OpenStep = "open-step";

    /// <summary>Il valore della durata dello step non e' valido.</summary>
    public const string InvalidDuration = "invalid-duration";

    /// <summary>Step a distanza senza una velocita' di target: la durata non si ricava.</summary>
    public const string DurationUnknown = "duration-unknown";

    /// <summary>Step a tempo senza una velocita' di target: la distanza non si ricava.</summary>
    public const string DistanceUnknown = "distance-unknown";

    /// <summary>Il target e' un intervallo con un estremo aperto (zona senza limite): non ha un punto medio.</summary>
    public const string OpenEndedTarget = "open-ended-target";

    /// <summary>Bici: manca un target di potenza per il metodo primario.</summary>
    public const string NoPowerTarget = "no-power-target";

    /// <summary>Corsa o nuoto: manca un target di ritmo o velocita' per il metodo primario.</summary>
    public const string NoSpeedTarget = "no-speed-target";

    /// <summary>Lo sport non ha un metodo di carico.</summary>
    public const string UnsupportedSport = "unsupported-sport";
}

/// <summary>Da dove viene il target usato: percentuale o zona (relativo), intervallo dello step (assoluto), nessuno.</summary>
public enum TargetOrigin
{
    None,
    Relative,
    Absolute,
}

/// <summary>Come e' stato ricavato un target relativo.</summary>
public enum RelativeBasis
{
    Zone,
    PercentOfThreshold,
}

/// <summary>
/// Target in valori assoluti. <see cref="Min"/> e <see cref="Max"/> sono ordinati numericamente (Min &lt;= Max) anche per i ritmi:
/// il limite piu' veloce e' il valore minore. Un estremo <c>null</c> e' aperto (zona senza limite).
/// </summary>
public sealed record ResolvedTarget(TargetUnit Unit, double? Min, double? Max)
{
    /// <summary>Punto medio aritmetico nell'unita' del target; <c>null</c> se un estremo e' aperto.</summary>
    public double? Midpoint => Min is { } min && Max is { } max ? (min + max) / 2 : null;
}

/// <summary>Stato di risoluzione di uno step.</summary>
public enum StepResolutionState
{
    Resolved,
    Unresolved,
}

/// <summary>Esito della risoluzione: <see cref="Resolved"/> oppure <see cref="Unresolved"/> con il codice del motivo (<see cref="StepReasons"/>) e un dettaglio facoltativo.</summary>
public sealed record StepStatus(StepResolutionState State, string? Reason = null, string? Detail = null)
{
    public static StepStatus Resolved { get; } = new(StepResolutionState.Resolved);

    public static StepStatus Unresolved(string reason, string? detail = null) => new(StepResolutionState.Unresolved, reason, detail);

    public bool IsResolved => State == StepResolutionState.Resolved;
}

/// <summary>
/// Step risolto. <see cref="Repetitions"/> e' il prodotto delle ripetizioni dei blocchi che lo contengono; i valori riguardano una sola esecuzione.
/// Durata e distanza sono quelle dichiarate o, dove possibile, ricavate dalla velocita' del target; altrimenti <c>null</c> con il motivo.
/// </summary>
public sealed record ResolvedStep(
    string Path,
    StepKind Kind,
    DurationKind? DurationKind,
    double? DurationSeconds,
    double? DistanceMeters,
    string? DurationUnknownReason,
    string? DistanceUnknownReason,
    ResolvedTarget? Target,
    TargetOrigin Origin,
    RelativeBasis? Basis,
    string? RelativeUnresolvedReason,
    double? TargetSpeedMetersPerSecond,
    StepStatus Status,
    long Repetitions);

/// <summary>Segmento risolto: sport con i suoi step, oppure transizione (<see cref="TransitionSeconds"/>, nessuno step).</summary>
public sealed record ResolvedSegment(string Path, WorkoutSport? Sport, double? TransitionSeconds, IReadOnlyList<ResolvedStep> Steps)
{
    public bool IsTransition => Sport is null;
}

/// <summary>Documento risolto: un segmento per lo sport singolo, uno per ogni segmento del multisport.</summary>
public sealed record ResolvedWorkout(WorkoutSport Sport, IReadOnlyList<ResolvedSegment> Segments)
{
    /// <summary>Tutti gli step, in ordine di documento (senza espandere le ripetizioni).</summary>
    public IEnumerable<ResolvedStep> Steps => Segments.SelectMany(s => s.Steps);
}
