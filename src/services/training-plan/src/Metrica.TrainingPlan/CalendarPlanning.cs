using Metrica.TrainingPlan.Core;

namespace Metrica.TrainingPlan;

/// <summary>Stati di una voce nella lettura del calendario (contratto stabile).</summary>
internal static class EntryStates
{
    public const string Planned = "planned";
    public const string Matched = "matched";

    /// <summary>Giorno passato (UTC) senza abbinamento in vigore.</summary>
    public const string Missed = "missed";

    /// <summary>Allenamento multisport: non si abbina (motivo <see cref="MatchReasons.Multisport"/>).</summary>
    public const string NotMatchable = "notMatchable";
}

/// <summary>
/// Dal documento e dalle righe lette ai dati dell'API del calendario: stato, carico pianificato per voce (con i segmenti del multisport), giorno
/// e settimana. Funzioni pure sui dati gia' letti: soglie e zone si chiedono UNA volta per richiesta, mai per voce.
/// </summary>
internal static class CalendarPlanning
{
    /// <summary>Stato della voce; con <see cref="EntryStates.NotMatchable"/> il motivo e' <paramref name="reason"/>. Il multisport non si abbina mai.</summary>
    public static string StateOf(CalendarEntry entry, bool matched, DateOnly today, out string? reason)
    {
        reason = null;
        if (entry.Sport == "multisport")
        {
            reason = MatchReasons.Multisport;
            return EntryStates.NotMatchable;
        }

        if (matched)
        {
            return EntryStates.Matched;
        }

        return entry.Day < today ? EntryStates.Missed : EntryStates.Planned;
    }

    public static EntryMatchInfo? MatchOf(CalendarEntryRow row) =>
        row.MatchState is { } state && row.MatchActivityId is { } activityId ? new EntryMatchInfo(state, row.MatchScore, activityId) : null;

    private static double? Finite(double? value) => value is { } v && double.IsFinite(v) ? v : null;

    public static PlannedLoad ToLoad(PlannedTotals totals) => new(
        Finite(totals.DurationSeconds),
        totals.DurationPartial,
        Finite(totals.DistanceMeters),
        totals.DistancePartial,
        Finite(totals.LoadTss),
        totals.LoadPartial);

    /// <summary>
    /// Totali di ogni segmento di un multisport (transizioni comprese): lo stesso calcolo del documento intero su un segmento alla volta, cosi' la
    /// somma dei segmenti e' il totale della voce. Vuoto per lo sport singolo.
    /// </summary>
    public static IReadOnlyList<SegmentLoad> Segments(ResolvedWorkout resolved, AthleteThresholds thresholds)
    {
        if (resolved.Sport != WorkoutSport.Multisport)
        {
            return [];
        }

        var list = new List<SegmentLoad>(resolved.Segments.Count);
        foreach (var segment in resolved.Segments)
        {
            var totals = PlannedTotals.Compute(new ResolvedWorkout(resolved.Sport, [segment]), thresholds);
            var load = ToLoad(totals);
            list.Add(new SegmentLoad(
                segment.Path,
                segment.Sport is { } sport ? TemplateRequestParser.Name(sport) : null,
                load.DurationSeconds,
                load.DurationPartial,
                load.DistanceMeters,
                load.DistancePartial,
                load.LoadTss,
                load.LoadPartial));
        }

        return list;
    }

    /// <summary>
    /// Somma i carichi di piu' voci. Nessuna voce = tutto zero e nessun flag. Con voci: un totale e' la somma dei valori noti (<c>null</c> se nessuno
    /// e' noto) e il flag <c>partial</c> scatta se una voce e' parziale o senza valore (la somma e' allora solo la parte nota).
    /// </summary>
    public static PlannedLoad Sum(IReadOnlyCollection<PlannedLoad> items)
    {
        if (items.Count == 0)
        {
            return new PlannedLoad(0, false, 0, false, 0, false);
        }

        var (duration, durationPartial) = SumOf(items.Select(i => (i.DurationSeconds, i.DurationPartial)));
        var (distance, distancePartial) = SumOf(items.Select(i => (i.DistanceMeters, i.DistancePartial)));
        var (load, loadPartial) = SumOf(items.Select(i => (i.LoadTss, i.LoadPartial)));
        return new PlannedLoad(duration, durationPartial, distance, distancePartial, load, loadPartial);
    }

    private static (double? Value, bool Partial) SumOf(IEnumerable<(double? Value, bool Partial)> values)
    {
        double sum = 0;
        var known = false;
        var partial = false;
        foreach (var (value, isPartial) in values)
        {
            partial |= isPartial;
            if (value is { } v)
            {
                sum += v;
                known = true;
            }
            else
            {
                partial = true;
            }
        }

        return (known ? sum : null, partial);
    }

    /// <summary>Il lunedi' della settimana (lunedi'-domenica) che contiene il giorno.</summary>
    public static DateOnly WeekStart(DateOnly day) => DateOnly.FromDayNumber(Math.Max(day.DayNumber - (((int)day.DayOfWeek + 6) % 7), 0));

    /// <summary>
    /// Il calendario dell'intervallo, o <c>null</c> se il documento di una voce non e' leggibile (il chiamante risponde 500 senza dati).
    /// <paramref name="thresholds"/> e <paramref name="zones"/> sono quelli dell'utente (o vuoti se analytics non risponde).
    /// </summary>
    public static CalendarListResponse? Build(
        IReadOnlyList<CalendarEntryRow> rows,
        DateOnly from,
        DateOnly to,
        DateOnly today,
        AthleteThresholds thresholds,
        AthleteZones zones,
        AnalyticsStatus analytics,
        Action<PlannedTotals>? onTotals = null)
    {
        var items = new List<CalendarEntryItem>(rows.Count);
        foreach (var row in rows)
        {
            var entry = row.Entry;
            if (CalendarService.ReadDocument(entry) is not { } document)
            {
                return null;
            }

            var totals = TemplateResolution.Totals(document, thresholds, zones, out var resolved);
            onTotals?.Invoke(totals);
            var match = MatchOf(row);
            var state = StateOf(entry, match is not null, today, out var reason);
            var matchState = entry.Sport == "multisport" ? MatchStates.NotMatchable
                : row.MatchState is not null && match is not null ? row.MatchState
                : row.HasDissolved ? MatchStates.Dissolved
                : MatchStates.None;
            var adherence = match is null
                ? null
                : new AdherenceSummary(AdherenceCalculator.Volume(AdherenceCalculator.PlannedWithoutThresholds(document), row.MatchMovingSeconds, row.MatchDistanceMeters));
            items.Add(new CalendarEntryItem(
                entry.Id,
                entry.Day,
                entry.Sport,
                entry.Title,
                entry.Version,
                entry.PlanId,
                PhaseOf(entry),
                entry.EditedByUser,
                state,
                reason,
                match,
                ToLoad(totals),
                Segments(resolved, thresholds),
                entry.CreatedAt,
                entry.UpdatedAt,
                matchState,
                matchState == MatchStates.Dissolved ? row.DissolvedReason : null,
                adherence));
        }

        var days = items.GroupBy(i => i.Day).OrderBy(g => g.Key)
            .Select(g => new CalendarDayTotals(g.Key, g.Count(), Sum([.. g.Select(i => i.Planned)])))
            .ToList();

        // Aritmetica sui numeri di giorno, con i bordi del tipo DateOnly: un intervallo vicino a 0001 o a 9999 non deve uscire dal tipo (500).
        var weeks = new List<CalendarWeekTotals>();
        for (var startNumber = WeekStart(from).DayNumber; startNumber <= to.DayNumber; startNumber += 7)
        {
            var start = DateOnly.FromDayNumber(startNumber);
            var end = DateOnly.FromDayNumber(Math.Min(startNumber + 6, DateOnly.MaxValue.DayNumber));
            var inWeek = items.Where(i => i.Day >= start && i.Day <= end).Select(i => i.Planned).ToList();
            weeks.Add(new CalendarWeekTotals(start, end, inWeek.Count, Sum(inWeek)));
            if (startNumber + 7 > DateOnly.MaxValue.DayNumber)
            {
                break;
            }
        }

        return new CalendarListResponse(from, to, today, analytics, items, days, weeks);
    }

    /// <summary>La fase ha senso solo con un piano: cancellato il piano resta la voce ma non la fase.</summary>
    public static string? PhaseOf(CalendarEntry entry) => entry.PlanId is null ? null : entry.Phase;

    public static CalendarEntryResponse ToResponse(CalendarEntry entry, WorkoutDocument document) => new(
        entry.Id,
        entry.Day,
        entry.Sport,
        entry.Title,
        entry.SchemaVersion,
        entry.Version,
        entry.PlanId,
        PhaseOf(entry),
        entry.EditedByUser,
        entry.CreatedAt,
        entry.UpdatedAt,
        TemplateResolution.DocumentElement(document));
}
