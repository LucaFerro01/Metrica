using Metrica.TrainingPlan.Core;
using Microsoft.EntityFrameworkCore;

namespace Metrica.TrainingPlan;

/// <summary>
/// Confronto tra pianificato e svolto di un piano (REQ-021, DEC-015). Le settimane sono le finestre di 7 giorni del piano dalla sua <c>start_date</c> (non
/// necessariamente lunedi'-domenica). Il pianificato viene dall'obiettivo dei microcicli E dalle voci di calendario generate dal piano; lo svolto da
/// <see cref="IAnalyticsGateway.GetWeeklySummariesAsync"/> fino a oggi; scostamento e aderenza dal Core (<see cref="WeeklyComparison"/>).
/// </summary>
internal sealed class PlanComparisonService(
    TrainingPlanDbContext db, IAnalyticsGateway analytics, TimeProvider clock, Microsoft.Extensions.Options.IOptions<PlanComparisonOptions> options)
{
    public const string SourceTarget = "target";
    public const string SourceEntries = "entries";

    /// <summary>Richieste a <c>summaries</c> in parallelo quando le settimane del piano non sono allineate a quelle di analytics.</summary>
    private const int SummaryParallelism = 6;

    /// <summary>Il confronto, o <c>null</c> se il documento del piano o quello di una sua voce non e' leggibile (il chiamante risponde 500 senza dati). Richiede <c>start_date</c>.</summary>
    public async Task<PlanComparisonResponse?> CompareAsync(Guid userId, Plan plan, CancellationToken ct)
    {
        if (PlanService.ReadDocument(plan) is not { } document || plan.StartDate is not { } start)
        {
            return null;
        }

        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var weeks = PlanService.WeeksOf(document);
        var lastDay = DateOnly.FromDayNumber((int)Math.Min((long)start.DayNumber + (long)weeks * PlanLimits.DaysPerMicrocycle - 1, DateOnly.MaxValue.DayNumber));

        // Voci generate dal piano dentro la finestra del piano (una voce spostata fuori finestra non conta per nessuna settimana).
        var entries = await db.CalendarEntries.AsNoTracking().ForUser(userId)
            .Where(e => e.PlanId == plan.Id && e.Day >= start && e.Day <= lastDay)
            .ToListAsync(ct);

        string? reason = null;
        var thresholds = AthleteThresholds.Empty;
        var zones = AthleteZones.Empty;
        if (entries.Count > 0)
        {
            // Soglie e zone UNA volta per richiesta, solo se ci sono voci di cui calcolare il TSS.
            var thresholdsTask = analytics.GetThresholdsAsync(ct);
            var zonesTask = analytics.GetZonesAsync(ct);
            var thresholdsResult = await thresholdsTask;
            var zonesResult = await zonesTask;
            reason = thresholdsResult.Reason ?? zonesResult.Reason;
            thresholds = thresholdsResult.IsAvailable ? thresholdsResult.Value! : AthleteThresholds.Empty;
            zones = zonesResult.IsAvailable ? zonesResult.Value! : AthleteZones.Empty;
        }

        var entryLoads = new List<PlannedLoad>[weeks];
        foreach (var entry in entries)
        {
            if (CalendarService.ReadDocument(entry) is not { } entryDocument)
            {
                return null;
            }

            var week = (entry.Day.DayNumber - start.DayNumber) / PlanLimits.DaysPerMicrocycle;
            (entryLoads[week] ??= []).Add(CalendarPlanning.ToLoad(TemplateResolution.Totals(entryDocument, thresholds, zones, out _)));
        }

        // Tempo massimo TOTALE per tutte le chiamate ai riepiloghi: scaduto, niente altre chiamate e il confronto resta 200 con i soli valori pianificati.
        // L'annullamento del chiamante, invece, si propaga.
        Performed performed;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(options.Value.SummariesDeadlineSeconds));
            try
            {
                performed = await PerformedAsync(start, weeks, lastDay, today, deadline.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                performed = Performed.Failed(AnalyticsReasons.Timeout);
            }
        }

        reason ??= performed.Reason;

        var targets = new List<WeekLoad>(weeks);
        var planned = new List<WeekLoad>(weeks);
        var info = new List<(PhaseKind Phase, bool IsRecovery, int Count, PlannedLoad? Entries, string? TssSource, string? HoursSource)>(weeks);
        var index = 0;
        foreach (var meso in document.Mesocycles)
        {
            foreach (var micro in meso.Microcycles)
            {
                var loads = entryLoads[index];
                var sum = loads is null ? null : CalendarPlanning.Sum(loads);
                var entryHours = sum?.DurationSeconds is { } seconds ? seconds / 3600 : (double?)null;

                // Per scostamento e aderenza: l'obiettivo del microciclo se c'e', altrimenti la somma delle voci generate (se ne hanno un valore noto).
                var (tss, tssSource) = micro.TargetTss is { } t ? (t, SourceTarget) : sum?.LoadTss is { } e ? (e, SourceEntries) : ((double?)null, (string?)null);
                var (hours, hoursSource) = micro.TargetHours is { } h ? (h, SourceTarget) : entryHours is { } eh ? (eh, SourceEntries) : ((double?)null, (string?)null);
                targets.Add(new WeekLoad(index, micro.TargetTss, micro.TargetHours));
                planned.Add(new WeekLoad(index, tss, hours));
                info.Add((meso.Phase, micro.IsRecovery, loads?.Count ?? 0, sum, tssSource, hoursSource));
                index++;
            }
        }

        var performedLoads = performed.Available
            ? Enumerable.Range(0, weeks).Select(w => new WeekLoad(w, performed.Tss.GetValueOrDefault(w), performed.Hours.GetValueOrDefault(w))).ToList()
            : [];
        var comparison = WeeklyComparison.Compute(document, planned, performedLoads, today, start);

        var items = comparison.Select(c =>
        {
            var (phase, isRecovery, count, sum, tssSource, hoursSource) = info[c.WeekIndex];
            var target = targets[c.WeekIndex];
            return new PlanWeekComparison(
                c.WeekIndex,
                c.WeekStart,
                c.WeekEnd,
                c.State switch { WeekState.Past => "past", WeekState.Current => "current", _ => "future" },
                c.IsPartial,
                PlanService.PhaseName(phase),
                isRecovery,
                target.Tss,
                target.Hours,
                count,
                count == 0 ? null : sum!.LoadTss,
                count > 0 && sum!.LoadPartial,
                count == 0 || sum!.DurationSeconds is null ? null : sum.DurationSeconds / 3600,
                count > 0 && sum!.DurationPartial,
                c.PlannedTss,
                c.PlannedTss is null ? null : tssSource,
                c.PlannedHours,
                c.PlannedHours is null ? null : hoursSource,
                c.PerformedTss,
                c.PerformedHours,
                c.TssDeviation,
                c.TssDeviationPercent,
                c.HoursDeviation,
                c.HoursDeviationPercent,
                c.TssAdherence,
                c.HoursAdherence);
        }).ToList();

        return new PlanComparisonResponse(plan.Id, start, lastDay, today, new AnalyticsStatus(reason is null, reason), items);
    }

    /// <summary>Il svolto per settimana (TSS e ore) o il motivo per cui analytics non lo da'.</summary>
    private sealed record Performed(bool Available, string? Reason, Dictionary<int, double> Tss, Dictionary<int, double> Hours)
    {
        public static Performed None { get; } = new(true, null, [], []);

        public static Performed Failed(string reason) => new(false, reason, [], []);
    }

    /// <summary>
    /// Il svolto dalle settimane gia' iniziate (fino a oggi: il futuro non esiste, DEC-015). Con la data di inizio di lunedi' le finestre del piano coincidono con le settimane di
    /// analytics e basta UNA chiamata; altrimenti una chiamata per finestra (con <c>to</c> limitato a oggi), perche' i totali di analytics riguardano solo l'intervallo chiesto.
    /// Un'attivita' senza riepilogo e' una settimana a zero.
    /// </summary>
    private async Task<Performed> PerformedAsync(DateOnly start, int weeks, DateOnly lastDay, DateOnly today, CancellationToken ct)
    {
        if (start > today)
        {
            return Performed.None;
        }

        var tss = new Dictionary<int, double>();
        var hours = new Dictionary<int, double>();
        var to = lastDay < today ? lastDay : today;

        if (start.DayOfWeek == DayOfWeek.Monday)
        {
            var result = await analytics.GetWeeklySummariesAsync(start, to, ct);
            if (!result.IsAvailable)
            {
                return Performed.Failed(result.Reason!);
            }

            foreach (var summary in result.Value!)
            {
                var offset = summary.Start.DayNumber - start.DayNumber;
                if (offset >= 0 && offset % PlanLimits.DaysPerMicrocycle == 0 && offset / PlanLimits.DaysPerMicrocycle < weeks)
                {
                    Add(tss, hours, offset / PlanLimits.DaysPerMicrocycle, summary);
                }
            }

            return new Performed(true, null, tss, hours);
        }

        var started = Enumerable.Range(0, weeks)
            .Where(w => start.DayNumber + (long)w * PlanLimits.DaysPerMicrocycle <= today.DayNumber)
            .ToList();
        foreach (var batch in started.Chunk(SummaryParallelism))
        {
            ct.ThrowIfCancellationRequested();   // scaduto il tempo totale (o annullato): nessuna nuova chiamata
            var results = await Task.WhenAll(batch.Select(async week =>
            {
                var weekStart = DateOnly.FromDayNumber(start.DayNumber + week * PlanLimits.DaysPerMicrocycle);
                var weekEnd = DateOnly.FromDayNumber(Math.Min(weekStart.DayNumber + PlanLimits.DaysPerMicrocycle - 1, to.DayNumber));
                return (Week: week, Result: await analytics.GetWeeklySummariesAsync(weekStart, weekEnd, ct));
            }));
            foreach (var (week, result) in results.OrderBy(r => r.Week))
            {
                if (!result.IsAvailable)
                {
                    return Performed.Failed(result.Reason!);
                }

                foreach (var summary in result.Value!)
                {
                    Add(tss, hours, week, summary);
                }
            }
        }

        return new Performed(true, null, tss, hours);
    }

    private static void Add(Dictionary<int, double> tss, Dictionary<int, double> hours, int week, WeeklySummary summary)
    {
        tss[week] = tss.GetValueOrDefault(week) + summary.Tss;
        hours[week] = hours.GetValueOrDefault(week) + summary.MovingSeconds / 3600;
    }
}
