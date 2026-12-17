using Metrica.TrainingPlan.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Metrica.TrainingPlan;

/// <summary>
/// La Dashboard (DEC-021; REQ-011, REQ-021, REQ-028, REQ-036, REQ-039): un'unica lettura aggregata, deterministica, per l'utente del token.
/// </summary>
/// <remarks>
/// <para><b>Oggi e settimana.</b> "Oggi" e' la data UTC dell'orologio del servizio (<see cref="TimeProvider"/>), letta UNA volta per richiesta e autorevole; la settimana e'
/// lunedi'-domenica UTC che la contiene. Una voce appartiene alla settimana per il suo giorno (<c>day</c>), mai per un orario.</para>
/// <para><b>Costo.</b> Comandi SQL costanti, mai uno per voce: (1) le voci della settimana con abbinamento (<see cref="CalendarService.ListAsync"/>), (2) i prossimi
/// allenamenti, (3) i piani candidati. Chiamate ad analytics al massimo TRE, tutte in parallelo e con il token del chiamante (DEC-001): <c>summaries</c> (sempre, parte
/// prima ancora di leggere il database), <c>profile</c> e <c>zones</c> (solo se c'e' almeno una voce di cui calcolare il TSS pianificato). Ogni chiamata ha il timeout
/// del client (5 s, un solo tentativo): essendo parallele il caso peggiore e' un solo timeout, e il tipico e' un giro di rete in parallelo con SQL (obiettivo di
/// ordine 300 ms in locale, AC-028).</para>
/// <para><b>Fonte del svolto.</b> Un solo <c>GET /summaries?period=week</c> dal lunedi' a oggi: e' la fonte piu' economica e corretta perche' costa una chiamata qualunque
/// sia il numero di voci o di attivita' (il batch <c>/activities/load</c> chiederebbe gli id delle attivita' abbinate, a blocchi di 100), non dipende dalle soglie e conta
/// anche le attivita' non abbinate, cioe' il carico realmente svolto dall'atleta come lo vedono CTL e ATL e come lo usa il confronto dei piani (DEC-015: il futuro non si legge).</para>
/// <para><b>Degradazione.</b> Analytics non disponibile non e' mai un errore: 200 con <c>performedLoad</c> nullo e il motivo, TSS pianificato parziale e aderenza di carico assente
/// con il motivo (stessi codici di <see cref="AdherenceReasons"/> e <see cref="AnalyticsReasons"/>). Un documento di voce illeggibile e' invece un 500 come nel calendario
/// (il chiamante risponde <c>stored-document-invalid</c>); un documento di PIANO illeggibile degrada: quel piano non puo' essere attivo e si registra solo un conteggio.</para>
/// </remarks>
internal sealed partial class DashboardService(
    TrainingPlanDbContext db, CalendarService calendar, IAnalyticsGateway analytics, TimeProvider clock, ILogger<DashboardService> logger)
{
    /// <summary>Quanti prossimi allenamenti si restituiscono.</summary>
    public const int UpcomingCount = 5;

    /// <summary>Orizzonte (giorni da oggi, estremo incluso) entro cui si cercano i prossimi allenamenti: argine alla lettura, oltre non sono "prossimi".</summary>
    public const int UpcomingHorizonDays = 90;

    /// <summary>Candidati al piano attivo letti al massimo (i piani per utente sono al massimo 50).</summary>
    private const int MaxPlanCandidates = 100;

    private const string ActiveAutomatic = "automatic";
    private const string ActiveManual = "manual";

    /// <summary>La risposta, o <c>null</c> se il documento di una voce da mostrare non e' leggibile (il chiamante risponde 500 senza dati).</summary>
    public async Task<DashboardResponse?> ReadAsync(Guid userId, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var weekStart = CalendarPlanning.WeekStart(today);
        var weekEnd = DateOnly.FromDayNumber(Math.Min(weekStart.DayNumber + 6, DateOnly.MaxValue.DayNumber));

        // Il svolto non dipende dal database: la chiamata parte subito e si sovrappone alle letture SQL. Non lancia (solo l'annullamento del chiamante).
        var summariesTask = analytics.GetWeeklySummariesAsync(weekStart, today, ct);

        var rows = await calendar.ListAsync(userId, weekStart, weekEnd, ct);
        var upcomingEntries = await UpcomingEntriesAsync(userId, today, ct);
        var activePlan = await ActivePlanAsync(userId, today, ct);

        // Soglie e zone UNA volta, solo se serve il TSS pianificato di almeno una voce mostrata.
        var thresholds = AthleteThresholds.Empty;
        var zones = AthleteZones.Empty;
        string? analyticsReason = null;
        if (rows.Count > 0 || upcomingEntries.Count > 0)
        {
            var thresholdsTask = analytics.GetThresholdsAsync(ct);
            var zonesTask = analytics.GetZonesAsync(ct);
            var thresholdsResult = await thresholdsTask;
            var zonesResult = await zonesTask;
            analyticsReason = thresholdsResult.Reason ?? zonesResult.Reason;
            thresholds = thresholdsResult.IsAvailable ? thresholdsResult.Value! : AthleteThresholds.Empty;
            zones = zonesResult.IsAvailable ? zonesResult.Value! : AthleteZones.Empty;
        }

        var status = new AnalyticsStatus(analyticsReason is null, analyticsReason);
        var thresholdsMissing = false;
        var list = CalendarPlanning.Build(
            rows, weekStart, weekEnd, today, thresholds, zones, status, totals => thresholdsMissing |= AdherenceCalculator.IsThresholdReason(totals));
        if (list is null)
        {
            return null;
        }

        var upcoming = new List<DashboardUpcomingItem>(upcomingEntries.Count);
        foreach (var entry in upcomingEntries)
        {
            if (CalendarService.ReadDocument(entry) is not { } document)
            {
                return null;
            }

            upcoming.Add(new DashboardUpcomingItem(
                entry.Id,
                entry.Day,
                entry.Title,
                entry.Sport,
                entry.Sport == "multisport" ? EntryStates.NotMatchable : EntryStates.Planned,
                CalendarPlanning.ToLoad(TemplateResolution.Totals(document, thresholds, zones, out _))));
        }

        var weekPlanned = list.Weeks.Count == 1 ? list.Weeks[0].Planned : CalendarPlanning.Sum([]);
        var (performed, performedReason) = PerformedOf(await summariesTask, weekStart);

        var volume = VolumeOf(rows, out var matched);
        var (load, loadReason) = LoadOf(rows.Count, weekPlanned, thresholdsMissing, analyticsReason, performed, performedReason);

        return new DashboardResponse(
            today,
            new DashboardWeek(weekStart, weekEnd),
            status,
            list.Entries,
            new DashboardPlannedLoad(rows.Count, weekPlanned, list.Days),
            performed,
            performedReason,
            new DashboardAdherence(matched, volume, load, loadReason),
            upcoming,
            activePlan);
    }

    // ---------- carico svolto e aderenza ----------

    /// <summary>Il svolto della settimana dai riepiloghi (un solo periodo: lunedi'-domenica; nessun periodo = nessuna attivita' = zero) o il motivo per cui non c'e'.</summary>
    private static (DashboardPerformedLoad? Load, string? Reason) PerformedOf(AnalyticsResult<IReadOnlyList<WeeklySummary>> summaries, DateOnly weekStart)
    {
        if (summaries.Reason is { } reason)
        {
            return (null, reason);
        }

        double tss = 0, moving = 0, distance = 0;
        var count = 0;
        foreach (var summary in summaries.Value!.Where(s => s.Start == weekStart))
        {
            tss += summary.Tss;
            moving += summary.MovingSeconds;
            distance += summary.DistanceMeters;
            count += summary.ActivityCount;
        }

        return double.IsFinite(tss) && double.IsFinite(moving) && double.IsFinite(distance)
            ? (new DashboardPerformedLoad(tss, moving, distance, count), null)
            : (null, AnalyticsReasons.InvalidResponse);
    }

    /// <summary>
    /// Volume della settimana: durata e distanza svolte su pianificate sommando le voci abbinate (pianificato senza soglie, come il matching e l'aderenza di T28:
    /// <see cref="AdherenceCalculator.PlannedWithoutThresholds"/>). Un rapporto e' <c>null</c> se una voce abbinata ha il pianificato ignoto, parziale o il svolto ignoto,
    /// o se il pianificato totale e' zero: mai un rapporto fuorviante su una parte sola, mai NaN o infinito.
    /// </summary>
    private static VolumeAdherence VolumeOf(IReadOnlyList<CalendarEntryRow> rows, out int matched)
    {
        var planned = new List<PlannedLoad>();
        var moving = new List<double?>();
        var distance = new List<double?>();
        foreach (var row in rows.Where(r => r.MatchState is not null))
        {
            if (CalendarService.ReadDocument(row.Entry) is not { } document)
            {
                continue;   // gia' scartato dalla lettura delle voci (500): non si arriva qui
            }

            planned.Add(CalendarPlanning.ToLoad(AdherenceCalculator.PlannedWithoutThresholds(document)));
            moving.Add(row.MatchMovingSeconds);
            distance.Add(row.MatchDistanceMeters);
        }

        matched = planned.Count;
        var sum = CalendarPlanning.Sum(planned);
        return AdherenceCalculator.Volume(
            sum.DurationSeconds, sum.DurationPartial, sum.DistanceMeters, sum.DistancePartial, SumAll(moving), SumAll(distance));
    }

    private static double? SumAll(List<double?> values) => values.Count == 0 || values.Any(v => v is null) ? null : values.Sum(v => v!.Value);

    /// <summary>
    /// Carico: TSS svolto fino a oggi su TSS pianificato dell'intera settimana (come il confronto dei piani, settimana corrente parziale). Precedenza dei motivi come in
    /// <see cref="AdherenceCalculator.LoadAsync"/>: prima soglie e zone, poi il pianificato non calcolabile, poi il svolto. Settimana senza voci: pianificato zero e rapporto <c>null</c>.
    /// </summary>
    private static (LoadAdherence? Load, string? Reason) LoadOf(
        int entryCount, PlannedLoad planned, bool thresholdsMissing, string? analyticsReason, DashboardPerformedLoad? performed, string? performedReason)
    {
        if (entryCount > 0)
        {
            if (analyticsReason is not null)
            {
                return (null, analyticsReason);
            }

            if (planned.LoadTss is null || planned.LoadPartial)
            {
                return (null, thresholdsMissing ? AdherenceReasons.ThresholdsMissing : AdherenceReasons.PlannedLoadUnavailable);
            }
        }

        if (performed is null)
        {
            return (null, performedReason);
        }

        var plannedTss = planned.LoadTss ?? 0;
        double? ratio = plannedTss > 0 ? performed.Tss / plannedTss : null;
        return (new LoadAdherence(performed.Tss, plannedTss, ratio is { } r && double.IsFinite(r) ? r : null), null);
    }

    // ---------- prossimi allenamenti ----------

    /// <summary>
    /// I prossimi <see cref="UpcomingCount"/> allenamenti da oggi (incluso) entro <see cref="UpcomingHorizonDays"/> giorni senza abbinamento in vigore (automatico o manuale su
    /// un'attivita' non rimossa): una voce con un abbinamento sciolto e' di nuovo "da fare"; un multisport non si abbina mai e quindi e' incluso. Giorno, creazione, id. UNA query.
    /// </summary>
    private async Task<List<CalendarEntry>> UpcomingEntriesAsync(Guid userId, DateOnly today, CancellationToken ct)
    {
        var horizon = DateOnly.FromDayNumber(Math.Min(today.DayNumber + UpcomingHorizonDays, DateOnly.MaxValue.DayNumber));
        return await (
            from e in db.CalendarEntries.AsNoTracking().ForUser(userId)
            where e.Day >= today && e.Day <= horizon
                && !(from m in db.Matches.AsNoTracking().ForUser(userId)
                     join f in db.ActivityFacts.AsNoTracking().ForUser(userId) on m.ActivityFactId equals f.Id
                     where m.CalendarEntryId == e.Id && (m.State == ActiveAutomatic || m.State == ActiveManual) && f.DeletedAt == null
                     select m.Id).Any()
            orderby e.Day, e.CreatedAt, e.Id
            select e).Take(UpcomingCount).ToListAsync(ct);
    }

    // ---------- piano attivo ----------

    /// <summary>
    /// Il piano attivo (DEC-021): <c>start_date</c> impostata e finestra <c>[start_date, start_date + 7 x settimane)</c> che contiene oggi; con piu' candidati la
    /// <c>start_date</c> piu' recente, poi la creazione piu' recente, poi l'id (crescente). Le settimane vengono dal documento salvato; un documento illeggibile non puo'
    /// essere attivo (si salta e si conta nel log, mai un 500). UNA query: la <c>start_date</c> piu' vecchia utile e' oggi meno 104 settimane.
    /// </summary>
    private async Task<DashboardActivePlan?> ActivePlanAsync(Guid userId, DateOnly today, CancellationToken ct)
    {
        var earliest = DateOnly.FromDayNumber(Math.Max(today.DayNumber - (PlanLimits.MaxWeeks * PlanLimits.DaysPerMicrocycle - 1), 0));
        var candidates = await db.Plans.AsNoTracking().ForUser(userId)
            .Where(p => p.StartDate != null && p.StartDate <= today && p.StartDate >= earliest)
            .OrderByDescending(p => p.StartDate).ThenByDescending(p => p.CreatedAt).ThenBy(p => p.Id)
            .Take(MaxPlanCandidates)
            .ToListAsync(ct);

        var unreadable = 0;
        DashboardActivePlan? active = null;
        foreach (var plan in candidates)
        {
            var document = SafeReadDocument(plan);
            if (document is null)
            {
                unreadable++;
                continue;
            }

            var start = plan.StartDate!.Value;
            var weeks = PlanService.WeeksOf(document);
            var offset = today.DayNumber - start.DayNumber;
            if (weeks < 1 || offset >= weeks * PlanLimits.DaysPerMicrocycle)
            {
                continue;   // finestra gia' finita (o piano senza settimane)
            }

            var weekIndex = offset / PlanLimits.DaysPerMicrocycle;
            active = new DashboardActivePlan(
                plan.Id,
                plan.Name,
                plan.GoalName,
                plan.GoalDate,
                start,
                DateOnly.FromDayNumber(start.DayNumber + weeks * PlanLimits.DaysPerMicrocycle - 1),
                weekIndex + 1,
                weeks,
                PlanService.PhaseName(PhaseAt(document, weekIndex)),
                plan.Version);
            break;
        }

        if (unreadable > 0)
        {
            LogUnreadablePlans(unreadable);
        }

        return active;
    }

    /// <summary>Come <see cref="PlanService.ReadDocument"/> ma qualunque difetto del documento (non l'annullamento) vale "illeggibile": la Dashboard non risponde mai 500 per un piano.</summary>
    private static PlanDocument? SafeReadDocument(Plan plan)
    {
        try
        {
            return PlanService.ReadDocument(plan);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>La fase del mesociclo che contiene la settimana <paramref name="weekIndex"/> (da zero); l'ultima se l'indice eccede (non succede: le settimane sono quelle del documento).</summary>
    private static PhaseKind PhaseAt(PlanDocument document, int weekIndex)
    {
        var first = 0;
        foreach (var mesocycle in document.Mesocycles)
        {
            first += mesocycle.Microcycles.Count;
            if (weekIndex < first)
            {
                return mesocycle.Phase;
            }
        }

        return document.Mesocycles[^1].Phase;
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Dashboard: {Count} documenti di piano non leggibili ignorati nella scelta del piano attivo.")]
    private partial void LogUnreadablePlans(int count);
}
