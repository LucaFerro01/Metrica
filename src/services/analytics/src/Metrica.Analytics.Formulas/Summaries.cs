namespace Metrica.Analytics.Formulas;

/// <summary>Attivita' per i riepiloghi: giorno UTC, sport, distanza (m), tempo in movimento (s), dislivello positivo (m, se noto) e TSS.</summary>
public sealed record SummaryActivity(
    DateOnly Day, FormulaSport Sport, double DistanceMeters, double MovingSeconds, double? ElevationGainMeters, double Tss);

/// <summary>Le quattro grandezze dei riepiloghi, con il numero di attivita'.</summary>
public sealed record SummaryTotals(double DistanceMeters, double MovingSeconds, double ElevationGainMeters, double Tss, int ActivityCount);

/// <summary>Grandezze di un singolo sport.</summary>
public sealed record SportTotals(FormulaSport Sport, SummaryTotals Totals);

/// <summary>Un periodo (settimana o mese): estremi di calendario inclusi, totali e per sport.</summary>
public sealed record PeriodSummary(DateOnly Start, DateOnly End, SummaryTotals Total, IReadOnlyList<SportTotals> BySport);

public enum SummaryPeriod
{
    Week,
    Month,
}

/// <summary>Riepilogo di un intervallo: i periodi consecutivi e i totali dell'intero intervallo (totali e per sport).</summary>
public sealed record SummaryReport(SummaryPeriod Period, IReadOnlyList<PeriodSummary> Periods, SummaryTotals Total, IReadOnlyList<SportTotals> BySport);

/// <summary>
/// Riepiloghi per settimana (lunedi'-domenica UTC) e per mese di calendario UTC (REQ-016).
/// </summary>
/// <remarks>
/// Regole. Contano solo le attivita' con giorno in <c>[from, to]</c>. I periodi sono TUTTE le settimane (o i mesi) di
/// calendario che intersecano l'intervallo, in ordine, con <c>Start</c> e <c>End</c> di calendario (il primo e l'ultimo possono
/// sporgere dall'intervallo: contengono solo le attivita' dell'intervallo). I periodi senza attivita' sono INCLUSI con zeri e
/// <c>BySport</c> vuoto (grafici continui). <c>BySport</c> contiene solo gli sport con almeno un'attivita', in ordine di
/// <see cref="FormulaSport"/>. Il dislivello assente conta 0 (nessuna stima) e un dislivello negativo conta 0 (il dislivello
/// e' una salita cumulata); distanza, tempo e TSS negativi o non finiti rendono il risultato omesso
/// (<see cref="OmissionReasons.InvalidInput"/>). Ampiezza massima: <see cref="Fitness.MaxRangeDays"/> giorni;
/// oltre, <see cref="OmissionReasons.RangeTooLarge"/>; intervallo invertito, <see cref="OmissionReasons.InvalidRange"/>.
/// Le attivita' duplicate tra fonti sono contate due volte (dichiarato). Il giorno e' UTC: la conversione dal fuso e' del chiamante.
/// </remarks>
public static class Summaries
{
    public const string Method = "calendar-summaries-utc";

    public static MetricResult<SummaryReport> Compute(IEnumerable<SummaryActivity>? activities, SummaryPeriod period, DateOnly from, DateOnly to)
    {
        var (reason, inRange) = Validate(activities, from, to);
        if (reason is not null)
        {
            return Result.Omitted<SummaryReport>(Method, reason);
        }

        var periods = new List<PeriodSummary>();
        var start = PeriodStart(from, period);
        while (start <= to)
        {
            var end = PeriodEnd(start, period);
            var (total, bySport) = Aggregate(inRange!.Where(a => a.Day >= start && a.Day <= end).ToList());
            periods.Add(new PeriodSummary(start, end, total, bySport));
            if (end == DateOnly.MaxValue)
            {
                break;   // Nessun giorno dopo: senza questa uscita AddDays(1) lancerebbe vicino al limite del calendario.
            }

            start = end.AddDays(1);
        }

        var (allTotal, allBySport) = Aggregate(inRange!);
        return Result.Ok(new SummaryReport(period, periods, allTotal, allBySport), Method);
    }

    /// <summary>Totali e per sport dell'intero intervallo (usata dal confronto); stesse regole e stessi motivi di omissione di <see cref="Compute"/>.</summary>
    internal static (string? Reason, SummaryTotals? Total, IReadOnlyList<SportTotals>? BySport) Totals(
        IEnumerable<SummaryActivity>? activities, DateOnly from, DateOnly to)
    {
        var (reason, items) = Validate(activities, from, to);
        if (reason is not null)
        {
            return (reason, null, null);
        }

        var (total, bySport) = Aggregate(items!);
        return (null, total, bySport);
    }

    private static (string? Reason, List<SummaryActivity>? Items) Validate(IEnumerable<SummaryActivity>? activities, DateOnly from, DateOnly to)
    {
        var rangeReason = RangeRules.Validate(from, to);
        if (rangeReason is not null)
        {
            return (rangeReason, null);
        }

        if (activities is null)
        {
            return (OmissionReasons.InvalidInput, null);
        }

        var items = new List<SummaryActivity>();
        foreach (var a in activities)
        {
            if (!IsValid(a.DistanceMeters) || !IsValid(a.MovingSeconds) || !IsValid(a.Tss)
                || (a.ElevationGainMeters is { } e && (double.IsNaN(e) || double.IsInfinity(e))))
            {
                return (OmissionReasons.InvalidInput, null);
            }

            if (a.Day >= from && a.Day <= to)
            {
                items.Add(a);
            }
        }

        return (null, items);
    }

    private static bool IsValid(double v) => !double.IsNaN(v) && !double.IsInfinity(v) && v >= 0;

    private static (SummaryTotals Total, IReadOnlyList<SportTotals> BySport) Aggregate(IReadOnlyCollection<SummaryActivity> items)
    {
        var bySport = items
            .GroupBy(a => a.Sport)
            .OrderBy(g => g.Key)
            .Select(g => new SportTotals(g.Key, Sum(g.ToList())))
            .ToList();
        return (Sum(items), bySport);
    }

    private static SummaryTotals Sum(IReadOnlyCollection<SummaryActivity> items) => new(
        items.Sum(a => a.DistanceMeters),
        items.Sum(a => a.MovingSeconds),
        items.Sum(a => Math.Max(0, a.ElevationGainMeters ?? 0)),
        items.Sum(a => a.Tss),
        items.Count);

    // Le date vicine ai limiti del calendario non lanciano: gli estremi di un periodo si limitano a DateOnly.MinValue/MaxValue.
    private static DateOnly PeriodStart(DateOnly day, SummaryPeriod period) => period == SummaryPeriod.Week
        ? DateOnly.FromDayNumber(Math.Max(DateOnly.MinValue.DayNumber, day.DayNumber - (((int)day.DayOfWeek + 6) % 7)))
        : new DateOnly(day.Year, day.Month, 1);

    private static DateOnly PeriodEnd(DateOnly start, SummaryPeriod period) => period == SummaryPeriod.Week
        ? DateOnly.FromDayNumber(Math.Min(DateOnly.MaxValue.DayNumber, start.DayNumber + 6))
        : new DateOnly(start.Year, start.Month, DateTime.DaysInMonth(start.Year, start.Month));
}
