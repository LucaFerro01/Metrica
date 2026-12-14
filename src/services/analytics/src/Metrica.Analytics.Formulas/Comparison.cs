namespace Metrica.Analytics.Formulas;

/// <summary>
/// Confronto di una grandezza: valore del periodo A (base), del periodo B, differenza assoluta <c>B - A</c> e differenza
/// percentuale <c>(B - A) / A * 100</c>, assente (<c>null</c>) quando A e' zero.
/// </summary>
public sealed record MetricComparison(double A, double B, double Difference, double? PercentChange);

/// <summary>Confronto delle quattro grandezze dei riepiloghi (distanza in m, tempo in movimento in s, dislivello in m, TSS).</summary>
public sealed record TotalsComparison(MetricComparison Distance, MetricComparison MovingTime, MetricComparison Elevation, MetricComparison Tss);

public sealed record SportComparison(FormulaSport Sport, TotalsComparison Comparison);

/// <summary>Confronto tra due periodi: totali e per sport (l'unione degli sport dei due periodi, in ordine di <see cref="FormulaSport"/>).</summary>
public sealed record PeriodComparison(TotalsComparison Total, IReadOnlyList<SportComparison> BySport);

/// <summary>
/// Confronto tra due intervalli di date scelti dall'atleta (REQ-017).
/// </summary>
/// <remarks>
/// Ciascun intervallo e' riepilogato con le regole di <see cref="Summaries"/> (stesso limite di ampiezza per ciascuno,
/// stesso trattamento del dislivello assente) e puo' sovrapporsi all'altro. La differenza e' <c>B - A</c> e la percentuale
/// e' relativa ad A: se A e' zero la percentuale e' <c>null</c> (mai infinito o NaN). Uno sport presente in un solo periodo
/// compare con valori zero nell'altro. Con un intervallo invalido il risultato e' omesso con il suo motivo
/// (<see cref="OmissionReasons.InvalidRange"/>, <see cref="OmissionReasons.RangeTooLarge"/>, <see cref="OmissionReasons.InvalidInput"/>).
/// </remarks>
public static class Comparison
{
    public const string Method = "period-comparison";

    public static MetricResult<PeriodComparison> Compare(
        IEnumerable<SummaryActivity>? activities, DateOnly aFrom, DateOnly aTo, DateOnly bFrom, DateOnly bTo)
    {
        var materialized = activities?.ToList();
        var a = Summaries.Totals(materialized, aFrom, aTo);
        if (a.Reason is not null)
        {
            return Result.Omitted<PeriodComparison>(Method, a.Reason);
        }

        var b = Summaries.Totals(materialized, bFrom, bTo);
        if (b.Reason is not null)
        {
            return Result.Omitted<PeriodComparison>(Method, b.Reason);
        }

        var zero = new SummaryTotals(0, 0, 0, 0, 0);
        var sports = a.BySport!.Select(s => s.Sport).Union(b.BySport!.Select(s => s.Sport)).OrderBy(s => s);
        var bySport = sports
            .Select(sport => new SportComparison(
                sport,
                Combine(
                    a.BySport!.FirstOrDefault(s => s.Sport == sport)?.Totals ?? zero,
                    b.BySport!.FirstOrDefault(s => s.Sport == sport)?.Totals ?? zero)))
            .ToList();
        return Result.Ok(new PeriodComparison(Combine(a.Total!, b.Total!), bySport), Method);
    }

    private static TotalsComparison Combine(SummaryTotals a, SummaryTotals b) => new(
        One(a.DistanceMeters, b.DistanceMeters),
        One(a.MovingSeconds, b.MovingSeconds),
        One(a.ElevationGainMeters, b.ElevationGainMeters),
        One(a.Tss, b.Tss));

    private static MetricComparison One(double a, double b) => new(a, b, b - a, a == 0 ? null : (b - a) / a * 100);
}
