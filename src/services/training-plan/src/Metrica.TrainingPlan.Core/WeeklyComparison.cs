namespace Metrica.TrainingPlan.Core;

/// <summary>Stato di una settimana del piano rispetto a «oggi» (DEC-015).</summary>
public enum WeekState
{
    /// <summary>Finita prima di oggi: pianificato e svolto.</summary>
    Past,

    /// <summary>Contiene oggi: lo svolto e' parziale (fino a oggi) mentre il pianificato e' quello dell'intera settimana.</summary>
    Current,

    /// <summary>Inizia dopo oggi: solo pianificato.</summary>
    Future,
}

/// <summary>Carico di una settimana del piano, in TSS e/o ore, per indice di settimana (0 = prima settimana del piano). Valori assenti, non finiti o negativi sono trattati come non disponibili.</summary>
public sealed record WeekLoad(int WeekIndex, double? Tss, double? Hours);

/// <summary>
/// Confronto di una settimana. <see cref="IsPartial"/> e' vero per la settimana in corso. Scostamento = svolto - pianificato; percentuale = scostamento / pianificato x 100 solo con pianificato &gt; 0.
/// Aderenza = svolto / pianificato (1,0 = 100%), senza tetto, solo con pianificato &gt; 0, separata per carico (TSS) e volume (ore). Per le settimane future svolto, scostamenti e aderenza sono assenti.
/// </summary>
public sealed record WeekComparison(
    int WeekIndex,
    DateOnly WeekStart,
    DateOnly WeekEnd,
    WeekState State,
    bool IsPartial,
    double? PlannedTss,
    double? PlannedHours,
    double? PerformedTss,
    double? PerformedHours,
    double? TssDeviation,
    double? TssDeviationPercent,
    double? HoursDeviation,
    double? HoursDeviationPercent,
    double? TssAdherence,
    double? HoursAdherence);

/// <summary>
/// Confronto settimanale tra carico pianificato e svolto (REQ-021, DEC-015). Le settimane sono quelle del piano (sette giorni dalla data di inizio, non per forza lunedi'-domenica).
/// Funzione pura: «oggi» e' un parametro.
/// </summary>
public static class WeeklyComparison
{
    /// <summary>
    /// Una voce per settimana del piano, in ordine. La data di inizio e' <paramref name="startDate"/> se data, altrimenti <see cref="PlanValidator.ResolveStartDate"/>; se non si
    /// ricava, l'elenco e' vuoto. Settimana passata: <c>weekEnd &lt; today</c>; in corso: contiene oggi; futura: <c>weekStart &gt; today</c>. In una settimana futura lo svolto fornito e' ignorato
    /// (<c>analytics</c> non legge il futuro); nella settimana in corso si confronta lo svolto fino a oggi con il pianificato dell'intera settimana e <see cref="WeekComparison.IsPartial"/> lo dichiara.
    /// Con valori duplicati per la stessa settimana vale l'ultimo; le settimane fuori dal piano sono ignorate.
    /// </summary>
    public static IReadOnlyList<WeekComparison> Compute(
        PlanDocument plan,
        IEnumerable<WeekLoad> plannedByWeek,
        IEnumerable<WeekLoad> performedByWeek,
        DateOnly today,
        DateOnly? startDate = null)
    {
        var result = new List<WeekComparison>();
        if (plan?.Mesocycles is null || (startDate ?? PlanValidator.ResolveStartDate(plan)) is not { } start)
        {
            return result;
        }

        var weeks = plan.Mesocycles.Sum(m => m?.Microcycles?.Count ?? 0);
        var planned = Index(plannedByWeek);
        var performed = Index(performedByWeek);

        for (var week = 0; week < weeks; week++)
        {
            var startDay = (long)start.DayNumber + (long)week * PlanLimits.DaysPerMicrocycle;
            var endDay = startDay + PlanLimits.DaysPerMicrocycle - 1;
            if (endDay > DateOnly.MaxValue.DayNumber)
            {
                break;
            }

            var weekStart = DateOnly.FromDayNumber((int)startDay);
            var weekEnd = DateOnly.FromDayNumber((int)endDay);
            var state = weekEnd < today ? WeekState.Past : weekStart > today ? WeekState.Future : WeekState.Current;

            planned.TryGetValue(week, out var plannedLoad);
            var plannedTss = Clean(plannedLoad?.Tss);
            var plannedHours = Clean(plannedLoad?.Hours);
            double? performedTss = null;
            double? performedHours = null;
            if (state != WeekState.Future && performed.TryGetValue(week, out var performedLoad))
            {
                performedTss = Clean(performedLoad.Tss);
                performedHours = Clean(performedLoad.Hours);
            }

            result.Add(new WeekComparison(
                week,
                weekStart,
                weekEnd,
                state,
                state == WeekState.Current,
                plannedTss,
                plannedHours,
                performedTss,
                performedHours,
                Deviation(plannedTss, performedTss),
                DeviationPercent(plannedTss, performedTss),
                Deviation(plannedHours, performedHours),
                DeviationPercent(plannedHours, performedHours),
                Adherence(plannedTss, performedTss),
                Adherence(plannedHours, performedHours)));
        }

        return result;
    }

    private static Dictionary<int, WeekLoad> Index(IEnumerable<WeekLoad>? loads)
    {
        var map = new Dictionary<int, WeekLoad>();
        if (loads is null)
        {
            return map;
        }

        foreach (var load in loads)
        {
            if (load is not null)
            {
                map[load.WeekIndex] = load;
            }
        }

        return map;
    }

    private static double? Clean(double? value) => value is { } v && double.IsFinite(v) && v >= 0 ? v : null;

    private static double? Deviation(double? planned, double? performed) =>
        planned is { } p && performed is { } d ? d - p : null;

    private static double? DeviationPercent(double? planned, double? performed) =>
        planned is > 0 and var p && performed is { } d ? (d - p) / p * 100 : null;

    private static double? Adherence(double? planned, double? performed) =>
        planned is > 0 and var p && performed is { } d ? d / p : null;
}
