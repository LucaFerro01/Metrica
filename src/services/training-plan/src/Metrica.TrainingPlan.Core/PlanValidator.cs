namespace Metrica.TrainingPlan.Core;

/// <summary>
/// Validatore del piano periodizzato (REQ-013..REQ-017, DEC-019): totale, raccoglie tutti gli errori senza lanciare eccezioni, con posizioni in stile JSON path
/// (<c>mesocycles[1].microcycles[0].targetTss</c>) e codici di <see cref="ValidationErrorTypes"/>. I calcoli sulle date usano i numeri di giorno (nessuna eccezione ai limiti).
/// </summary>
public static class PlanValidator
{
    private const int DaysPerWeek = PlanLimits.DaysPerMicrocycle;

    /// <summary>
    /// Valida il piano. <paramref name="knownDates"/> sono date di ancoraggio note al chiamante e non scritte nel documento (per esempio la <c>start_date</c> di
    /// <c>apply</c>): se il documento non ha <see cref="PlanDocument.StartDate"/>, la piu' vicina al passato tra esse e' la data di inizio. Il controllo
    /// «il taper termina il giorno della gara» usa le date solo se sono note la data dell'obiettivo e una data di inizio; senza date la validazione e' strutturale.
    /// </summary>
    public static IReadOnlyList<ValidationError> Validate(PlanDocument plan, IReadOnlyCollection<DateOnly>? knownDates = null)
    {
        var errors = new List<ValidationError>();
        if (plan is null)
        {
            errors.Add(new ValidationError("document", ValidationErrorTypes.Required));
            return errors;
        }

        if (plan.SchemaVersion != PlanDocument.CurrentSchemaVersion)
        {
            errors.Add(new ValidationError("schemaVersion", ValidationErrorTypes.OutOfRange));
        }

        var sportDefined = Enum.IsDefined(plan.Sport);
        if (!sportDefined)
        {
            errors.Add(new ValidationError("sport", ValidationErrorTypes.InvalidType));
        }

        ValidateGoal(plan.Goal, errors);

        if (plan.Mesocycles is null || plan.Mesocycles.Count == 0)
        {
            errors.Add(new ValidationError("mesocycles", ValidationErrorTypes.Required));
            return errors;
        }

        var count = plan.Mesocycles.Count;
        var phases = new PhaseKind?[count];
        var weeksBefore = new int[count];
        var weeks = 0;
        var complete = true;
        for (var i = 0; i < count; i++)
        {
            var meso = plan.Mesocycles[i];
            var path = $"mesocycles[{i}]";
            weeksBefore[i] = weeks;
            if (meso is null)
            {
                errors.Add(new ValidationError(path, ValidationErrorTypes.Required));
                complete = false;
                continue;
            }

            if (Enum.IsDefined(meso.Phase))
            {
                phases[i] = meso.Phase;
            }
            else
            {
                errors.Add(new ValidationError(path + ".phase", ValidationErrorTypes.InvalidType));
            }

            if (meso.Microcycles is null)
            {
                complete = false;
            }

            ValidateMesocycle(meso, path, weeks, plan.Sport, sportDefined, errors);
            weeks += meso.Microcycles?.Count ?? 0;
        }

        if (weeks > PlanLimits.MaxWeeks)
        {
            errors.Add(new ValidationError("mesocycles", ValidationErrorTypes.OutOfRange));
        }

        ValidatePhaseOrder(phases, errors);
        if (complete)
        {
            ValidateTaperAtRace(plan, phases, weeksBefore, weeks, knownDates, errors);
        }

        return errors;
    }

    /// <summary>
    /// Data di inizio del piano (DEC-019): la <see cref="PlanDocument.StartDate"/> se c'e'; altrimenti la piu' vicina al passato tra <paramref name="knownDates"/>;
    /// altrimenti, con la data dell'obiettivo, <c>goal_date</c> meno la durata totale piu' un giorno (l'ultimo giorno del piano e' il giorno della gara, cosi' il taper di AC-008 termina in quel giorno);
    /// <see langword="null"/> se non si puo' ancorare o la data esce dal calendario.
    /// </summary>
    public static DateOnly? ResolveStartDate(PlanDocument plan, IReadOnlyCollection<DateOnly>? knownDates = null)
    {
        if (plan is null)
        {
            return null;
        }

        if (plan.StartDate is { } start)
        {
            return start;
        }

        if (EarliestKnown(knownDates) is { } known)
        {
            return known;
        }

        var weeks = TotalWeeks(plan);
        if (plan.Goal?.Date is { } goal && weeks > 0)
        {
            return FromDayNumber((long)goal.DayNumber - (long)weeks * DaysPerWeek + 1);
        }

        return null;
    }

    /// <summary>Durata effettiva di un mesociclo di taper in giorni: <see cref="Mesocycle.TaperDays"/> se indicata, altrimenti microcicli x 7.</summary>
    public static int TaperLengthDays(Mesocycle mesocycle) =>
        mesocycle is null ? 0 : mesocycle.TaperDays ?? (mesocycle.Microcycles?.Count ?? 0) * DaysPerWeek;

    private static int TotalWeeks(PlanDocument plan)
    {
        var weeks = 0;
        if (plan.Mesocycles is not null)
        {
            foreach (var meso in plan.Mesocycles)
            {
                weeks += meso?.Microcycles?.Count ?? 0;
            }
        }

        return weeks;
    }

    private static DateOnly? EarliestKnown(IReadOnlyCollection<DateOnly>? knownDates)
    {
        if (knownDates is null || knownDates.Count == 0)
        {
            return null;
        }

        return knownDates.Min();
    }

    private static DateOnly? FromDayNumber(long dayNumber) =>
        dayNumber is >= 0 and <= 3_652_058 ? DateOnly.FromDayNumber((int)dayNumber) : null;

    private static void ValidateGoal(PlanGoal? goal, List<ValidationError> errors)
    {
        if (goal is null)
        {
            return;
        }

        CheckText(goal.Name, "goal.name", PlanLimits.MaxNameLength, errors);
        CheckText(goal.RaceType, "goal.raceType", PlanLimits.MaxRaceTypeLength, errors);
    }

    private static void CheckText(string? value, string field, int max, List<ValidationError> errors)
    {
        if (value is null)
        {
            return;
        }

        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            errors.Add(new ValidationError(field, ValidationErrorTypes.Required));
        }
        else if (trimmed.Length > max)
        {
            errors.Add(new ValidationError(field, ValidationErrorTypes.OutOfRange));
        }
    }

    private static void ValidateMesocycle(Mesocycle meso, string path, int weeksBefore, WorkoutSport planSport, bool sportDefined, List<ValidationError> errors)
    {
        CheckText(meso.Name, path + ".name", PlanLimits.MaxNameLength, errors);

        if (meso.StartWeek is { } startWeek)
        {
            var expected = weeksBefore + 1;
            if (startWeek < 1)
            {
                errors.Add(new ValidationError(path + ".startWeek", ValidationErrorTypes.OutOfRange));
            }
            else if (startWeek > expected)
            {
                errors.Add(new ValidationError(path + ".startWeek", ValidationErrorTypes.Gap));
            }
            else if (startWeek < expected)
            {
                errors.Add(new ValidationError(path + ".startWeek", ValidationErrorTypes.Overlap));
            }
        }

        ValidateTaperFields(meso, path, errors);

        if (meso.Microcycles is null)
        {
            errors.Add(new ValidationError(path + ".microcycles", ValidationErrorTypes.Required));
            return;
        }

        var n = meso.Microcycles.Count;
        var countOk = n >= PlanLimits.MinMicrocyclesPerMesocycle && n <= PlanLimits.MaxMicrocyclesPerMesocycle;
        if (!countOk)
        {
            errors.Add(new ValidationError(path + ".microcycles", ValidationErrorTypes.OutOfRange));
        }
        else if (Enum.IsDefined(meso.Phase))
        {
            var allowed = PhaseDefaults.For(meso.Phase);
            if (n < allowed.MinWeeks || n > allowed.MaxWeeks)
            {
                errors.Add(new ValidationError(path + ".microcycles", ValidationErrorTypes.OutOfRange));
            }
        }

        for (var m = 0; m < n; m++)
        {
            ValidateMicrocycle(meso.Microcycles[m], $"{path}.microcycles[{m}]", planSport, sportDefined, errors);
        }
    }

    private static void ValidateTaperFields(Mesocycle meso, string path, List<ValidationError> errors)
    {
        if (meso.Phase != PhaseKind.Taper)
        {
            if (meso.TaperDays is not null)
            {
                errors.Add(new ValidationError(path + ".taperDays", ValidationErrorTypes.InvalidType));
            }

            if (meso.TaperReductionPercent is not null)
            {
                errors.Add(new ValidationError(path + ".taperReductionPercent", ValidationErrorTypes.InvalidType));
            }

            return;
        }

        if (meso.TaperReductionPercent is { } reduction)
        {
            if (!double.IsFinite(reduction))
            {
                errors.Add(new ValidationError(path + ".taperReductionPercent", ValidationErrorTypes.NotFinite));
            }
            else if (reduction < TaperDefaults.MinReductionPercent || reduction > TaperDefaults.MaxReductionPercent)
            {
                errors.Add(new ValidationError(path + ".taperReductionPercent", ValidationErrorTypes.OutOfRange));
            }
        }

        if (meso.TaperDays is { } days)
        {
            var weeks = meso.Microcycles?.Count;
            var consistent = weeks is null || (days > 0 && (days + DaysPerWeek - 1) / DaysPerWeek == weeks);
            if (days < 1 || days > TaperDefaults.MaxDurationDays || !consistent)
            {
                errors.Add(new ValidationError(path + ".taperDays", ValidationErrorTypes.OutOfRange));
            }
        }
    }

    private static void ValidateMicrocycle(Microcycle micro, string path, WorkoutSport planSport, bool sportDefined, List<ValidationError> errors)
    {
        if (micro is null)
        {
            errors.Add(new ValidationError(path, ValidationErrorTypes.Required));
            return;
        }

        if (micro.TargetTss is null && micro.TargetHours is null)
        {
            errors.Add(new ValidationError(path, ValidationErrorTypes.Required));
        }

        CheckLoad(micro.TargetTss, path + ".targetTss", PlanLimits.MaxWeeklyTss, errors);
        CheckLoad(micro.TargetHours, path + ".targetHours", PlanLimits.MaxWeeklyHours, errors);

        if (micro.Workouts is null)
        {
            errors.Add(new ValidationError(path + ".workouts", ValidationErrorTypes.Required));
            return;
        }

        if (micro.Workouts.Count > PlanLimits.MaxWorkoutsPerMicrocycle)
        {
            errors.Add(new ValidationError(path + ".workouts", ValidationErrorTypes.OutOfRange));
        }

        for (var w = 0; w < micro.Workouts.Count; w++)
        {
            var wpath = $"{path}.workouts[{w}]";
            var workout = micro.Workouts[w];
            if (workout is null)
            {
                errors.Add(new ValidationError(wpath, ValidationErrorTypes.Required));
                continue;
            }

            if (workout.DayIndex < 0 || workout.DayIndex >= DaysPerWeek)
            {
                errors.Add(new ValidationError(wpath + ".dayIndex", ValidationErrorTypes.OutOfRange));
            }

            if (string.IsNullOrWhiteSpace(workout.TemplateId))
            {
                errors.Add(new ValidationError(wpath + ".templateId", ValidationErrorTypes.Required));
            }
            else if (workout.TemplateId.Length > PlanLimits.MaxTemplateIdLength)
            {
                errors.Add(new ValidationError(wpath + ".templateId", ValidationErrorTypes.OutOfRange));
            }

            if (workout.Sport is { } sport && sportDefined && !SportCompatible(planSport, sport))
            {
                errors.Add(new ValidationError(wpath + ".sport", ValidationErrorTypes.SportMismatch));
            }
        }
    }

    /// <summary>Un piano a sport singolo ammette solo allenamenti dello stesso sport; un piano multisport ammette qualunque allenamento definito.</summary>
    private static bool SportCompatible(WorkoutSport planSport, WorkoutSport workoutSport) =>
        Enum.IsDefined(workoutSport) && (planSport == WorkoutSport.Multisport || planSport == workoutSport);

    private static void CheckLoad(double? value, string field, double max, List<ValidationError> errors)
    {
        if (value is not { } v)
        {
            return;
        }

        if (!double.IsFinite(v))
        {
            errors.Add(new ValidationError(field, ValidationErrorTypes.NotFinite));
        }
        else if (v < 0 || v > max)
        {
            errors.Add(new ValidationError(field, ValidationErrorTypes.OutOfRange));
        }
    }

    /// <summary>Ordine delle fasi: la gara e' in coda (dopo di lei solo recupero); il taper precede subito la gara, o chiude il piano se la fase gara non c'e'.</summary>
    private static void ValidatePhaseOrder(PhaseKind?[] phases, List<ValidationError> errors)
    {
        var hasRace = phases.Contains(PhaseKind.Race);
        for (var i = 0; i < phases.Length; i++)
        {
            var path = $"mesocycles[{i}].phase";
            if (phases[i] == PhaseKind.Race)
            {
                for (var j = i + 1; j < phases.Length; j++)
                {
                    if (phases[j] is { } later && later != PhaseKind.Recovery)
                    {
                        errors.Add(new ValidationError(path, ValidationErrorTypes.PhaseOrder));
                        break;
                    }
                }
            }
            else if (phases[i] == PhaseKind.Taper)
            {
                var hasNext = i + 1 < phases.Length;
                var next = hasNext ? phases[i + 1] : null;
                var broken = hasRace
                    ? hasNext && next is not null && next != PhaseKind.Race
                    : hasNext && next is not null;
                var raceMissingAfter = hasRace && !hasNext;
                if (broken || raceMissingAfter)
                {
                    errors.Add(new ValidationError(path, ValidationErrorTypes.PhaseOrder));
                }
            }
        }
    }

    /// <summary>
    /// Con la data dell'obiettivo e una data di inizio note: se c'e' la fase gara il giorno di gara cade nella sua settimana; altrimenti, se il taper chiude il piano,
    /// l'ultimo giorno del piano e' il giorno di gara. Con la sola data dell'obiettivo il piano e' ancorato per costruzione (nessun controllo).
    /// </summary>
    private static void ValidateTaperAtRace(PlanDocument plan, PhaseKind?[] phases, int[] weeksBefore, int totalWeeks, IReadOnlyCollection<DateOnly>? knownDates, List<ValidationError> errors)
    {
        var explicitStart = plan.StartDate ?? EarliestKnown(knownDates);
        if (plan.Goal?.Date is not { } goal || explicitStart is not { } start || totalWeeks == 0)
        {
            return;
        }

        long startDay = start.DayNumber;
        long goalDay = goal.DayNumber;
        var raceIndex = Array.IndexOf(phases, PhaseKind.Race);
        if (raceIndex >= 0)
        {
            var from = startDay + (long)weeksBefore[raceIndex] * DaysPerWeek;
            var to = from + (long)plan.Mesocycles[raceIndex].Microcycles.Count * DaysPerWeek - 1;
            if (goalDay < from || goalDay > to)
            {
                errors.Add(new ValidationError("goal.date", ValidationErrorTypes.TaperNotAtRace));
            }

            return;
        }

        if (phases[^1] == PhaseKind.Taper && goalDay != startDay + (long)totalWeeks * DaysPerWeek - 1)
        {
            errors.Add(new ValidationError("goal.date", ValidationErrorTypes.TaperNotAtRace));
        }
    }
}
