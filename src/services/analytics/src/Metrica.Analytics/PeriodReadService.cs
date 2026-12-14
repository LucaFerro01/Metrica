using Microsoft.EntityFrameworkCore;
using Metrica.Analytics.Formulas;

namespace Metrica.Analytics;

/// <summary>Esito di una lettura: il valore, oppure il motivo (codice di <see cref="OmissionReasons"/>) per cui le formule l'hanno rifiutata.</summary>
internal sealed record ReadResult<T>(T? Value, string? Reason)
    where T : class
{
    public static ReadResult<T> Ok(T value) => new(value, null);

    public static ReadResult<T> Failed(string reason) => new(null, reason);
}

/// <summary>
/// Letture per intervallo di date (REQ-015, REQ-016, REQ-017; DEC-010, DEC-017): carico e CTL/ATL/TSB, riepiloghi e confronto. Il calcolo e'
/// in lettura con le funzioni pure <see cref="Fitness"/>, <see cref="Summaries"/> e <see cref="Comparison"/> dai risultati salvati: nessuna
/// tabella materializzata, nessun blocco, nessun stream. Ogni query e' filtrata per <c>user_id</c> (quello del token); le date sono
/// gia' convalidate dal chiamante (intervallo non invertito, non futuro, al piu' 1830 giorni).
/// </summary>
/// <remarks>
/// <b>Costo.</b> <c>/load</c>: una query aggregata sull'indice <c>(user_id, day)</c> di <c>activity_metrics</c> (una riga per giorno con
/// attivita', fino a <c>to</c>: la curva parte dal primo giorno con carico, DEC-017) e un ciclo sui giorni. Riepiloghi e confronto: una query sulle
/// sole colonne di sintesi di <c>activities</c> (indice <c>(user_id, start_time)</c>, mai gli array dello stream) con il TSS di
/// <c>activity_metrics</c>; le attivita' senza metriche contano nei volumi e valgono 0 nel carico.
/// </remarks>
internal sealed class PeriodReadService(AnalyticsDbContext db, IRecomputeStatus status, IAlgorithmVersionProvider versions)
{
    private sealed record Row(DateTimeOffset StartTime, string Sport, double DistanceMeters, double MovingSeconds, double? ElevationGainMeters, double? Tss);

    /// <summary>Curva di forma di <c>[from, to]</c> con le costanti dell'utente (predefinite 42 e 7), eventualmente per un solo sport.</summary>
    public async Task<ReadResult<LoadResponse>> GetLoadAsync(Guid userId, DateOnly from, DateOnly to, FormulaSport? sport, CancellationToken ct)
    {
        var settings = await db.LoadSettings.AsNoTracking()
            .Where(l => l.UserId == userId)
            .Select(l => new { l.CtlDays, l.AtlDays })
            .FirstOrDefaultAsync(ct);
        var ctlDays = settings?.CtlDays ?? Fitness.DefaultCtlDays;
        var atlDays = settings?.AtlDays ?? Fitness.DefaultAtlDays;

        // Somma dei TSS per giorno UTC (le attivita' senza TSS non contano): una riga per giorno, dall'indice (user_id, day).
        var metrics = db.ActivityMetrics.AsNoTracking().Where(m => m.UserId == userId && m.Day <= to && m.Tss != null);
        if (sport is { } filter)
        {
            var text = SportText.Of(filter);
            metrics = metrics.Where(m => m.Sport == text);
        }

        var perDay = await metrics
            .GroupBy(m => m.Day)
            .Select(g => new { Day = g.Key, Tss = g.Sum(m => m.Tss ?? 0) })
            .OrderBy(g => g.Day)
            .ToListAsync(ct);

        var curve = Fitness.Compute(perDay.Select(d => new ActivityLoad(d.Day, d.Tss)), from, to, ctlDays, atlDays);
        if (curve.IsOmitted)
        {
            return ReadResult<LoadResponse>.Failed(curve.OmissionReason!);
        }

        return ReadResult<LoadResponse>.Ok(new LoadResponse(
            from,
            to,
            sport,
            curve.Method,
            ctlDays,
            atlDays,
            perDay.Count > 0 ? perDay[0].Day : null,
            [.. curve.Value!.Select(d => new LoadDayEntry(d.Day, d.Load, d.Ctl, d.Atl, d.Tsb))],
            versions.Version,
            await status.IsRecomputingAsync(userId, ct)));
    }

    /// <summary>Riepiloghi settimanali o mensili di <c>[from, to]</c>.</summary>
    public async Task<ReadResult<SummariesResponse>> GetSummariesAsync(Guid userId, SummaryPeriod period, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var activities = await LoadActivitiesAsync(userId, (from, to), null, ct);
        var report = Summaries.Compute(activities, period, from, to);
        if (report.IsOmitted)
        {
            return ReadResult<SummariesResponse>.Failed(report.OmissionReason!);
        }

        var value = report.Value!;
        return ReadResult<SummariesResponse>.Ok(new SummariesResponse(
            value.Period,
            from,
            to,
            report.Method,
            [.. value.Periods.Select(p => new PeriodSummaryEntry(p.Start, p.End, Totals(p.Total), BySport(p.BySport)))],
            Totals(value.Total),
            BySport(value.BySport),
            versions.Version,
            await status.IsRecomputingAsync(userId, ct)));
    }

    /// <summary>Confronto tra due intervalli (ciascuno gia' convalidato): totali e per sport, differenza assoluta e percentuale.</summary>
    public async Task<ReadResult<CompareResponse>> CompareAsync(
        Guid userId, DateOnly aFrom, DateOnly aTo, DateOnly bFrom, DateOnly bTo, CancellationToken ct)
    {
        var activities = await LoadActivitiesAsync(userId, (aFrom, aTo), (bFrom, bTo), ct);
        var comparison = Comparison.Compare(activities, aFrom, aTo, bFrom, bTo);
        if (comparison.IsOmitted)
        {
            return ReadResult<CompareResponse>.Failed(comparison.OmissionReason!);
        }

        var value = comparison.Value!;
        return ReadResult<CompareResponse>.Ok(new CompareResponse(
            new DateRangeEntry(aFrom, aTo),
            new DateRangeEntry(bFrom, bTo),
            comparison.Method,
            Totals(value.Total),
            [.. value.BySport.Select(s => new SportComparisonEntry(s.Sport, Totals(s.Comparison)))],
            versions.Version,
            await status.IsRecomputingAsync(userId, ct)));
    }

    /// <summary>
    /// Le attivita' con inizio nel primo intervallo (o nel secondo, se indicato) con le sole colonne di sintesi e il TSS. Una sola query
    /// anche con due intervalli (un'attivita' nell'intersezione compare una volta; la libreria le conta in ciascun intervallo).
    /// </summary>
    private async Task<List<SummaryActivity>> LoadActivitiesAsync(Guid userId, (DateOnly From, DateOnly To) first, (DateOnly From, DateOnly To)? second, CancellationToken ct)
    {
        var (s1, e1) = (ReadQuery.StartOf(first.From), ReadQuery.StartOf(first.To).AddDays(1));
        var activities = db.Activities.AsNoTracking().Where(a => a.UserId == userId);
        if (second is { } other)
        {
            var (s2, e2) = (ReadQuery.StartOf(other.From), ReadQuery.StartOf(other.To).AddDays(1));
            activities = activities.Where(a => (a.StartTime >= s1 && a.StartTime < e1) || (a.StartTime >= s2 && a.StartTime < e2));
        }
        else
        {
            activities = activities.Where(a => a.StartTime >= s1 && a.StartTime < e1);
        }

        var rows = await (
            from a in activities
            join m in db.ActivityMetrics.AsNoTracking() on a.Id equals m.ActivityId into metrics
            from m in metrics.DefaultIfEmpty()
            select new Row(a.StartTime, a.Sport, a.DistanceMeters, a.MovingSeconds, a.ElevationGainMeters, m == null ? (double?)null : m.Tss)).ToListAsync(ct);
        return
        [
            .. rows.Select(r => new SummaryActivity(
                ReadQuery.DayOf(r.StartTime), SportText.Parse(r.Sport), r.DistanceMeters, r.MovingSeconds, r.ElevationGainMeters, r.Tss ?? 0)),
        ];
    }

    private static SummaryTotalsEntry Totals(SummaryTotals t) => new(t.DistanceMeters, t.MovingSeconds, t.ElevationGainMeters, t.Tss, t.ActivityCount);

    private static IReadOnlyList<SportSummaryEntry> BySport(IReadOnlyList<SportTotals> sports) =>
        [.. sports.Select(s => new SportSummaryEntry(s.Sport, Totals(s.Totals)))];

    private static TotalsComparisonEntry Totals(TotalsComparison c) => new(One(c.Distance), One(c.MovingTime), One(c.Elevation), One(c.Tss));

    private static MetricComparisonEntry One(MetricComparison m) => new(m.A, m.B, m.Difference, m.PercentChange);
}
