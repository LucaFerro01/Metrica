namespace Metrica.TrainingPlan.Core;

/// <summary>Sport di un template o di un allenamento (DEC-007: <c>ride</c>, non <c>bike</c>). <see cref="Multisport"/> vale solo per il documento intero.</summary>
public enum WorkoutSport
{
    Run,
    Ride,
    Swim,
    Multisport,
}

/// <summary>Tipo di uno step (REQ-002).</summary>
public enum StepKind
{
    Warmup,
    Work,
    Recovery,
    Cooldown,
    Other,
}

/// <summary>Come termina uno step.</summary>
public enum DurationKind
{
    /// <summary>Durata in secondi.</summary>
    Time,

    /// <summary>Distanza in metri.</summary>
    Distance,

    /// <summary>Fine decisa dall'atleta.</summary>
    Open,
}

/// <summary>Durata di uno step: tempo (secondi), distanza (metri) o aperta. Il valore e' obbligatorio per tempo e distanza, assente se aperta.</summary>
public sealed record StepDuration(DurationKind Kind, double? Value)
{
    public static StepDuration Time(double seconds) => new(DurationKind.Time, seconds);

    public static StepDuration Distance(double meters) => new(DurationKind.Distance, meters);

    public static StepDuration Open() => new(DurationKind.Open, null);
}

/// <summary>Unita' di un target assoluto; il nome nel JSON e' quello del contratto (<c>watt</c>, <c>bpm</c>, <c>s/km</c>, <c>s/100m</c>, <c>m/s</c>).</summary>
public enum TargetUnit
{
    Watt,
    Bpm,
    SecondsPerKm,
    SecondsPer100m,
    MetersPerSecond,
}

/// <summary>Grandezza di un target relativo: FC, potenza, ritmo di corsa, ritmo di nuoto (JSON: <c>hr</c>, <c>power</c>, <c>run_pace</c>, <c>swim_pace</c>).</summary>
public enum ZoneMetric
{
    Hr,
    Power,
    RunPace,
    SwimPace,
}

/// <summary>Soglia dell'atleta a cui si riferisce una percentuale (JSON: <c>hr_max</c>, <c>ftp</c>, <c>run_threshold_pace</c>, <c>css</c>).</summary>
public enum ThresholdKind
{
    HrMax,
    Ftp,
    RunThresholdPace,
    Css,
}

/// <summary>Target di intensita' di uno step: relativo (zona o percentuale di soglia) o assoluto (intervallo con unita').</summary>
public abstract record StepTarget
{
    private protected StepTarget()
    {
    }
}

/// <summary>
/// Target relativo: una zona (<see cref="Zone"/>) oppure una percentuale della soglia della grandezza (<see cref="PercentMin"/>–<see cref="PercentMax"/>,
/// con minimo uguale al massimo per il valore singolo). Zona e percentuale si escludono.
/// </summary>
public sealed record RelativeTarget(ZoneMetric Metric, int? Zone, double? PercentMin, double? PercentMax) : StepTarget
{
    public static RelativeTarget InZone(ZoneMetric metric, int zone) => new(metric, zone, null, null);

    /// <summary>Percentuale della soglia: un intervallo, oppure un valore singolo se <paramref name="max"/> manca.</summary>
    public static RelativeTarget Percent(ZoneMetric metric, double min, double? max = null) => new(metric, null, min, max ?? min);

    /// <summary>Soglia a cui si applica la percentuale, derivata dalla grandezza.</summary>
    public ThresholdKind? Threshold => Metric switch
    {
        ZoneMetric.Hr => ThresholdKind.HrMax,
        ZoneMetric.Power => ThresholdKind.Ftp,
        ZoneMetric.RunPace => ThresholdKind.RunThresholdPace,
        ZoneMetric.SwimPace => ThresholdKind.Css,
        _ => null,
    };
}

/// <summary>Target assoluto: minimo e massimo (entrambi obbligatori, uguali per il valore singolo) con unita' esplicita. Per i ritmi sono solo limiti numerici.</summary>
public sealed record AbsoluteTarget(TargetUnit Unit, double? Min, double? Max) : StepTarget
{
    public static AbsoluteTarget Range(TargetUnit unit, double min, double max) => new(unit, min, max);

    public static AbsoluteTarget Single(TargetUnit unit, double value) => new(unit, value, value);
}

/// <summary>Nodo dell'albero degli step: uno step o un blocco ripetuto.</summary>
public abstract record WorkoutNode
{
    private protected WorkoutNode()
    {
    }
}

/// <summary>Uno step. Puo' avere un target relativo e/o uno assoluto; <see cref="Label"/> e' una nota libera (massimo 200 caratteri).</summary>
public sealed record WorkoutStep(
    StepKind Kind,
    StepDuration? Duration,
    RelativeTarget? Relative = null,
    AbsoluteTarget? Absolute = null,
    string? Label = null) : WorkoutNode;

/// <summary>Blocco ripetuto da 2 a 99 volte; i blocchi si annidano fino a 2 livelli.</summary>
public sealed record RepeatBlock(int Repetitions, IReadOnlyList<WorkoutNode> Children) : WorkoutNode;

/// <summary>Segmento di un documento multisport.</summary>
public abstract record WorkoutSegment
{
    private protected WorkoutSegment()
    {
    }
}

/// <summary>Segmento di uno sport (corsa, bici o nuoto) con i propri nodi.</summary>
public sealed record SportSegment(WorkoutSport Sport, IReadOnlyList<WorkoutNode> Nodes) : WorkoutSegment;

/// <summary>Transizione a durata fissa, in secondi.</summary>
public sealed record TransitionSegment(double DurationSeconds) : WorkoutSegment;

/// <summary>
/// Struttura di un template o di un allenamento. Sport singolo: <see cref="Nodes"/>; multisport: <see cref="Segments"/> (mai entrambi).
/// Le liste non entrano nell'uguaglianza strutturale dei record: per confrontare due documenti si confrontano i JSON.
/// </summary>
public sealed record WorkoutDocument(int SchemaVersion, WorkoutSport Sport, IReadOnlyList<WorkoutNode>? Nodes, IReadOnlyList<WorkoutSegment>? Segments)
{
    /// <summary>Versione corrente dello schema del documento (DEC-004).</summary>
    public const int CurrentSchemaVersion = 1;

    public static WorkoutDocument Single(WorkoutSport sport, IReadOnlyList<WorkoutNode> nodes) =>
        new(CurrentSchemaVersion, sport, nodes, null);

    public static WorkoutDocument Multisport(IReadOnlyList<WorkoutSegment> segments) =>
        new(CurrentSchemaVersion, WorkoutSport.Multisport, null, segments);
}
