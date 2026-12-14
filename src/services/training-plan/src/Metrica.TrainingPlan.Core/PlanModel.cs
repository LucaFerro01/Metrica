namespace Metrica.TrainingPlan.Core;

/// <summary>Fase di un mesociclo (REQ-014). Nel JSON: <c>base</c>, <c>build</c>, <c>peak</c>, <c>taper</c>, <c>race</c>, <c>recovery</c>.</summary>
public enum PhaseKind
{
    /// <summary>Base (volume aerobico).</summary>
    Base,

    /// <summary>Sviluppo.</summary>
    Build,

    /// <summary>Picco.</summary>
    Peak,

    /// <summary>Taper: scarico pre-gara.</summary>
    Taper,

    /// <summary>Settimana di gara.</summary>
    Race,

    /// <summary>Recupero (per esempio dopo la gara).</summary>
    Recovery,
}

/// <summary>Obiettivo facoltativo del piano (REQ-013): nome, data e tipo di gara (testo libero fino a <see cref="PlanLimits.MaxRaceTypeLength"/> caratteri).</summary>
public sealed record PlanGoal(string? Name, DateOnly? Date, string? RaceType);

/// <summary>Allenamento pianificato in un giorno del microciclo: indice del giorno (0..6) e identificativo del template; <see cref="Sport"/> e' lo sport del template, se il chiamante lo conosce.</summary>
public sealed record PlannedDayWorkout(int DayIndex, string TemplateId, WorkoutSport? Sport = null);

/// <summary>
/// Microciclo: una settimana di 7 giorni con carico obiettivo (TSS settimanale e/o ore, almeno uno), flag di scarico e allenamenti per giorno (REQ-013, REQ-015).
/// </summary>
public sealed record Microcycle(double? TargetTss, double? TargetHours, bool IsRecovery, IReadOnlyList<PlannedDayWorkout> Workouts);

/// <summary>
/// Mesociclo: una fase con da 1 a 6 microcicli. <see cref="StartWeek"/> (1-based) e' facoltativa: se presente deve coincidere con la settimana in cui
/// il mesociclo inizia davvero (altrimenti buco o sovrapposizione, REQ-017). <see cref="TaperDays"/> e <see cref="TaperReductionPercent"/> valgono solo per il taper:
/// durata effettiva in giorni (assente = microcicli x 7) e riduzione del volume in percentuale (assente = default).
/// </summary>
public sealed record Mesocycle(
    PhaseKind Phase,
    string? Name,
    IReadOnlyList<Microcycle> Microcycles,
    int? StartWeek = null,
    int? TaperDays = null,
    double? TaperReductionPercent = null);

/// <summary>
/// Piano periodizzato (macrociclo): sport principale, obiettivo e data di inizio facoltativi e mesocicli in settimane relative (DEC-019). Il nome del piano e' del chiamante.
/// Le liste non entrano nell'uguaglianza dei record: per confrontare due piani si confrontano i JSON.
/// </summary>
public sealed record PlanDocument(int SchemaVersion, WorkoutSport Sport, PlanGoal? Goal, DateOnly? StartDate, IReadOnlyList<Mesocycle> Mesocycles)
{
    /// <summary>Versione corrente dello schema del documento (DEC-004).</summary>
    public const int CurrentSchemaVersion = 1;

    public static PlanDocument Create(WorkoutSport sport, IReadOnlyList<Mesocycle> mesocycles, PlanGoal? goal = null, DateOnly? startDate = null) =>
        new(CurrentSchemaVersion, sport, goal, startDate, mesocycles);
}
