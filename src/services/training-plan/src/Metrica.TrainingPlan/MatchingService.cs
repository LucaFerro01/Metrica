using Microsoft.EntityFrameworkCore;
using Metrica.TrainingPlan.Core;

namespace Metrica.TrainingPlan;

/// <summary>Esito di un'operazione manuale sugli abbinamenti (<see cref="MatchingService.ConfirmAsync"/> e le altre).</summary>
internal enum MatchOperationStatus
{
    /// <summary>Eseguita (anche se non ha cambiato nulla: vedi <see cref="MatchOperationResult.Changed"/>).</summary>
    Done,

    /// <summary>La voce non esiste o non e' dell'utente.</summary>
    EntryNotFound,

    /// <summary>L'attivita' non esiste, non e' dell'utente o e' stata rimossa.</summary>
    ActivityNotFound,

    /// <summary>La coppia non puo' essere abbinata a mano: sport diverso, voce multisport o attivita' oltre +-3 giorni UTC (DEC-020).</summary>
    NotCandidate,
}

/// <summary>Esito con il fatto che almeno un abbinamento (e quindi la versione di almeno una voce) sia cambiato.</summary>
internal sealed record MatchOperationResult(MatchOperationStatus Status, bool Changed)
{
    public static MatchOperationResult Of(MatchOperationStatus status) => new(status, false);
}

/// <summary>
/// IL PUNTO UNICO del matching persistito (REQ-022..REQ-027; DEC-010, DEC-013, DEC-020): dato un utente e un insieme di giorni, ricalcola gli
/// abbinamenti con le funzioni PURE del <c>Core</c> (<see cref="Matcher"/>, <see cref="MatchTransitions"/>) e scrive in <c>matches</c> la differenza.
/// Lo chiamano il consumatore degli eventi (<see cref="ReevaluateAsync"/>), il punto di estensione di <see cref="CalendarService"/>
/// (<see cref="OnEntriesChangedAsync"/>, anche per le voci generate da un piano) e le operazioni manuali di T28 (<see cref="ConfirmAsync"/>,
/// <see cref="ManualReplaceAsync"/>, <see cref="DissolveAsync"/>).
/// </summary>
/// <remarks>
/// <para><b>Transazione e blocchi.</b> Ogni ricalcolo gira nella transazione del chiamante (le operazioni manuali ne aprono una se manca) e prende il blocco
/// del calendario dell'utente come prima cosa (<see cref="TrainingPlanLocks.CalendarAsync"/>, rientrante nella stessa transazione): il matching e' una
/// funzione dello stato di TUTTO l'utente e due ricalcoli insieme (consumatori di fonti diverse, scritture del calendario) si metterebbero in fila comunque
/// sulle righe delle voci. Con il blocco vince l'ultimo e vede tutto cio' che e' gia' confermato. Ordine dei blocchi in <see cref="TrainingPlanLocks"/>.</para>
/// <para><b>Finestra di caricamento.</b> L'abbinamento automatico e' per costruzione dello STESSO giorno UTC: giorni diversi non si influenzano, quindi basta
/// caricare i giorni toccati. Ogni giorno toccato e' esteso di +-<see cref="MatchingRules.ManualDayWindow"/> giorni (i giorni delle voci e delle attivita' che un
/// abbinamento manuale puo' legare, e quelli che una voce spostata o cancellata o un'attivita' rimossa libera). Sono poi caricati, qualunque sia il loro giorno,
/// i due capi di ogni abbinamento che tocca le voci e le attivita' caricate, e gli id esplicitamente richiesti. I giorni delle coppie liberate fuori finestra
/// (un manuale rimasto dopo che l'attivita' aggiornata si e' spostata) si aggiungono e si ricalcola finche' non ne compaiono di nuovi.</para>
/// <para><b>Fatti pianificati.</b> Dal documento di ogni voce con <see cref="StepResolver.Resolve"/> con soglie e zone VUOTE e poi <see cref="PlannedTotals"/>
/// (il consumatore non ha il token dell'utente: DEC-001); durata e distanza sono quelle degli step a tempo o a distanza (<c>null</c> se non calcolabili o se
/// il documento non e' leggibile: la voce non e' abbinabile in automatico). Le attivita' sono i fatti non cancellati.</para>
/// <para><b>Persistenza.</b> Si confronta l'insieme finale del Core con le righe lette. Una coppia nuova e' inserita; una cambiata di stato o di motivo e' aggiornata
/// (una coppia sciolta e riconfermata a mano riusa la SUA riga: indice unico su voce e attivita'); una coppia automatica non piu' proposta e' cancellata
/// (<see cref="MatchReasons.Reevaluated"/>); le coppie in vigore di un'attivita' rimossa decadono (<see cref="MatchReasons.ActivityRemoved"/> del Core: coppia
/// eliminata senza memoria, anche la manuale, REQ-026) e sono CANCELLATE, non sciolte: una riga <c>dissolved</c> per una rimozione dipenderebbe dall'ordine di arrivo
/// degli eventi (la rimozione applicata prima del salvataggio che la precede non la lascerebbe) e vieterebbe di riproporre la coppia se l'attivita' rinasce
/// (AC-017: stesso stato finale per ogni ordine). Le coppie sciolte (<c>dissolved</c>) prima restano com'e' (memoria: sono un'altra cosa) e non sono mai
/// riproposte. La <c>version</c> di una voce sale UNA volta per ricalcolo se un suo
/// abbinamento cambia stato (creato, cancellato, sciolto, confermato), tramite il meccanismo del <see cref="TrainingPlanDbContext"/> (la voce e' marcata modificata:
/// se e' gia' tracciata, come nelle scritture del calendario, la risposta riporta la versione FINALE); un semplice aggiornamento del punteggio non la cambia.
/// Si scrive in due passi (prima cancellazioni e scioglimenti, poi inserimenti e riattivazioni) perche' EF non ordina le istruzioni rispetto agli indici unici parziali.</para>
/// <para><b>Utenti.</b> Ogni query passa da <see cref="UserScope.ForUser"/> e prima di scrivere si verifica che voce, attivita' e abbinamento siano dello stesso utente.
/// Nessun log: sono dati sulla salute.</para>
/// </remarks>
internal sealed class MatchingService(TrainingPlanDbContext db, TimeProvider clock)
{
    private const string Automatic = "automatic";
    private const string Manual = "manual";
    private const string Dissolved = "dissolved";

    /// <summary>Tentativi di allargamento della finestra per le coppie liberate fuori da essa (le reali ne richiedono al piu' uno).</summary>
    private const int MaxWindowExpansions = 4;

    /// <summary>Giri massimi della chiusura degli abbinamenti in <c>LoadAsync</c> (ogni giro aggiunge solo i capi nuovi delle righe lette).</summary>
    private const int MaxClosureRounds = 16;

    private DateTimeOffset Now()
    {
        var now = clock.GetUtcNow();
        return now.AddTicks(-(now.Ticks % 10));
    }

    // ---------- punti d'ingresso ----------

    /// <summary>
    /// Percorso del consumatore: ricalcola gli abbinamenti dei giorni <paramref name="days"/> (nuovo e, se cambia, vecchio giorno dell'attivita') e di quelli
    /// delle attivita' <paramref name="factIds"/> (righe di <c>activity_facts</c>, anche cancellate). Va chiamato nella transazione del consumatore.
    /// </summary>
    public async Task ReevaluateAsync(Guid userId, IReadOnlyCollection<DateOnly> days, IReadOnlyCollection<Guid> factIds, CancellationToken ct)
    {
        RequireTransaction();
        await RunAsync(userId, days, factIds, [], [], ct);
    }

    /// <summary>
    /// Punto di estensione di <see cref="CalendarService"/> (creazione, spostamento, modifica, cancellazione e generazione da un piano): ricalcola i giorni nuovi e
    /// vecchi delle voci con <see cref="MatchTransitions.OnEntryChanged"/> (un manuale resta solo se lo sport e' invariato e l'attivita' e' entro +-3 giorni UTC dal nuovo
    /// giorno, altrimenti e' sciolto con <see cref="MatchReasons.EntryMoved"/> o <see cref="MatchReasons.SportChanged"/>). Nella transazione del chiamante, dopo il
    /// primo salvataggio: scrive da se' gli abbinamenti e la versione delle voci toccate.
    /// </summary>
    public async Task OnEntriesChangedAsync(IReadOnlyList<CalendarChange> changes, CancellationToken ct)
    {
        RequireTransaction();
        foreach (var group in changes.GroupBy(c => c.Entry.UserId))
        {
            var days = new HashSet<DateOnly>();
            var changed = new List<Guid>();
            foreach (var change in group)
            {
                days.Add(change.Entry.Day);
                if (change.PreviousDay is { } previous)
                {
                    days.Add(previous);
                }

                if (change.Kind != CalendarChangeKind.Deleted)
                {
                    changed.Add(change.Entry.Id);
                }
            }

            await RunAsync(group.Key, days, [], changed, [(inputs, matches) => EntriesChanged(changed, inputs, matches)], ct);
        }
    }

    /// <summary>
    /// <see cref="MatchTransitions.OnEntryChanged"/> per le sole voci con un abbinamento MANUALE (e' l'unica cosa che aggiunge al ricalcolo automatico, che segue
    /// comunque una volta sola alla fine): una generazione di piano con centinaia di voci non rifa' il ricalcolo completo per ognuna.
    /// </summary>
    private static MatchTransition EntriesChanged(IReadOnlyList<Guid> changed, Inputs inputs, IReadOnlyCollection<ExistingMatch> matches)
    {
        IReadOnlyCollection<ExistingMatch> current = matches;
        var changes = new List<MatchChange>();
        foreach (var id in changed)
        {
            var workoutId = Id(id);
            if (!current.Any(m => m.State == MatchState.Manual && m.WorkoutId == workoutId))
            {
                continue;
            }

            var transition = MatchTransitions.OnEntryChanged(workoutId, inputs.Workouts, inputs.Activities, current);
            current = transition.Matches;
            changes.AddRange(transition.Changes);
        }

        return new MatchTransition([.. current], changes);
    }

    /// <summary>Conferma: l'abbinamento automatico della coppia diventa manuale (<see cref="MatchTransitions.Confirm"/>).</summary>
    public Task<MatchOperationResult> ConfirmAsync(Guid userId, Guid entryId, Guid activityId, CancellationToken ct) =>
        OperateAsync(
            userId, entryId, activityId, ct,
            (e, f) => ((inputs, matches) => MatchTransitions.Confirm(matches, Id(e), Id(f)), null));

    /// <summary>
    /// Abbinamento manuale (<see cref="MatchTransitions.ManualReplace"/>): la coppia precedente della voce e quella dell'attivita' (anche di un'altra voce) diventano
    /// <c>dissolved</c> (DEC-020); una coppia sciolta e riconfermata riusa la sua riga. <see cref="MatchOperationStatus.NotCandidate"/> se sport o giorni non vanno.
    /// </summary>
    public Task<MatchOperationResult> ManualReplaceAsync(Guid userId, Guid entryId, Guid activityId, CancellationToken ct)
    {
        var notCandidate = false;
        return OperateAsync(
            userId, entryId, activityId, ct,
            (e, f) => (
                (inputs, matches) =>
                {
                    var workout = inputs.Workouts.First(w => w.Id == Id(e));
                    var activity = inputs.Activities.FirstOrDefault(a => a.Id == Id(f));
                    if (activity is null || !MatchingRules.IsManualCandidate(workout, activity))
                    {
                        notCandidate = true;
                        return new MatchTransition([.. matches], []);
                    }

                    return MatchTransitions.ManualReplace(matches, workout, activity);
                },
                () => notCandidate ? MatchOperationStatus.NotCandidate : MatchOperationStatus.Done));
    }

    /// <summary>Scioglimento da parte dell'atleta (<see cref="MatchTransitions.Dissolve"/>): l'abbinamento in vigore della voce passa a <c>dissolved</c> e non e' piu' riproposto.</summary>
    public async Task<MatchOperationResult> DissolveAsync(Guid userId, Guid entryId, CancellationToken ct)
    {
        return await InTransactionAsync(
            userId,
            async () =>
            {
                var entry = await db.CalendarEntries.AsNoTracking().ForUser(userId).Where(e => e.Id == entryId).Select(e => new { e.Day }).FirstOrDefaultAsync(ct);
                if (entry is null)
                {
                    return MatchOperationResult.Of(MatchOperationStatus.EntryNotFound);
                }

                var active = await (
                    from m in db.Matches.AsNoTracking().ForUser(userId)
                    join f in db.ActivityFacts.AsNoTracking().ForUser(userId) on m.ActivityFactId equals f.Id
                    where m.CalendarEntryId == entryId && (m.State == Automatic || m.State == Manual)
                    select new { f.Id, f.Day }).FirstOrDefaultAsync(ct);
                if (active is null)
                {
                    return new MatchOperationResult(MatchOperationStatus.Done, false);
                }

                var outcome = await RunAsync(
                    userId, [entry.Day, active.Day], [active.Id], [entryId],
                    [(inputs, matches) => MatchTransitions.Dissolve(matches, Id(entryId), Id(active.Id))], ct);
                return new MatchOperationResult(MatchOperationStatus.Done, outcome.TouchedEntries.Count > 0);
            },
            ct);
    }

    // ---------- operazioni manuali (voce, attivita') ----------

    private Task<MatchOperationResult> OperateAsync(
        Guid userId, Guid entryId, Guid activityId, CancellationToken ct,
        Func<Guid, Guid, (Step Step, Func<MatchOperationStatus>? Status)> build) =>
        InTransactionAsync(
            userId,
            async () =>
            {
                var entry = await db.CalendarEntries.AsNoTracking().ForUser(userId).Where(e => e.Id == entryId).Select(e => new { e.Day }).FirstOrDefaultAsync(ct);
                if (entry is null)
                {
                    return MatchOperationResult.Of(MatchOperationStatus.EntryNotFound);
                }

                var fact = await db.ActivityFacts.AsNoTracking().ForUser(userId)
                    .Where(f => f.ActivityId == activityId && f.DeletedAt == null)
                    .OrderBy(f => f.Id)
                    .Select(f => new { f.Id, f.Day })
                    .FirstOrDefaultAsync(ct);
                if (fact is null)
                {
                    return MatchOperationResult.Of(MatchOperationStatus.ActivityNotFound);
                }

                var (step, status) = build(entryId, fact.Id);
                var outcome = await RunAsync(userId, [entry.Day, fact.Day], [fact.Id], [entryId], [step], ct);
                return new MatchOperationResult(status?.Invoke() ?? MatchOperationStatus.Done, outcome.TouchedEntries.Count > 0);
            },
            ct);

    /// <summary>Esegue <paramref name="work"/> nella transazione corrente o, se non c'e', in una nuova (blocco del calendario compreso), confermata solo a fine lavoro.</summary>
    private async Task<MatchOperationResult> InTransactionAsync(Guid userId, Func<Task<MatchOperationResult>> work, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null)
        {
            return await work();
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await TrainingPlanLocks.CalendarAsync(db, userId, ct);
        var result = await work();
        await transaction.CommitAsync(ct);
        return result;
    }

    private void RequireTransaction()
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "MatchingService richiede la transazione del chiamante (nessuna transazione attiva sul contesto): "
                + "fatti, abbinamenti e versioni delle voci devono essere confermati insieme.");
        }
    }

    private static string Id(Guid id) => id.ToString("D");

    // ---------- ricalcolo ----------

    /// <summary>Un passo di transizione del Core sull'insieme corrente degli abbinamenti.</summary>
    private delegate MatchTransition Step(Inputs inputs, IReadOnlyCollection<ExistingMatch> matches);

    /// <summary>Fatti del Core costruiti dal database: voci (tutte), attivita' vive e attivita' cancellate.</summary>
    private sealed record Inputs(IReadOnlyList<PlannedWorkoutFacts> Workouts, IReadOnlyList<ActivityFacts> Activities, IReadOnlyList<Guid> TombstonedFactIds);

    private sealed record RunOutcome(IReadOnlySet<Guid> TouchedEntries);

    /// <summary>Le righe lette per un ricalcolo: voci e abbinamenti TRACCIATI, fatti no.</summary>
    private sealed class Universe
    {
        public required HashSet<DateOnly> Days { get; init; }

        public required Dictionary<Guid, CalendarEntry> Entries { get; init; }

        public required Dictionary<Guid, ActivityFact> Facts { get; init; }

        public required List<Match> Matches { get; init; }
    }

    private async Task<RunOutcome> RunAsync(
        Guid userId,
        IReadOnlyCollection<DateOnly> seedDays,
        IReadOnlyCollection<Guid> factIds,
        IReadOnlyCollection<Guid> entryIds,
        IReadOnlyList<Step> steps,
        CancellationToken ct)
    {
        await TrainingPlanLocks.CalendarAsync(db, userId, ct);

        var seeds = new HashSet<DateOnly>(seedDays);
        for (var attempt = 0; ; attempt++)
        {
            var days = Expand(seeds);
            var universe = await LoadAsync(userId, days, factIds, entryIds, ct);
            var inputs = BuildInputs(universe);
            var working = universe.Matches
                .Select(m => new ExistingMatch(Id(m.CalendarEntryId), Id(m.ActivityFactId), StateOf(m.State), m.DissolvedReason))
                .ToList();

            // Attivita' cancellate: le loro coppie in vigore decadono (anche manuali, REQ-026); poi i passi del chiamante; infine il ricalcolo automatico.
            foreach (var factId in inputs.TombstonedFactIds)
            {
                var removal = MatchTransitions.ActivityRemoved(working, Id(factId));
                working = [.. removal.Matches];
            }

            foreach (var step in steps)
            {
                var transition = step(inputs, working);
                working = [.. transition.Matches];
            }

            var final = MatchTransitions.Reevaluate(inputs.Workouts, inputs.Activities, working);
            working = [.. final.Matches];

            // Coppie in vigore che non lo sono piu': i loro giorni vanno ricalcolati, anche se fuori finestra.
            var stillActive = working.Where(m => m.State != MatchState.Dissolved).Select(m => (m.WorkoutId, m.ActivityId)).ToHashSet();
            var freed = universe.Matches
                .Where(m => (m.State == Automatic || m.State == Manual) && !stillActive.Contains((Id(m.CalendarEntryId), Id(m.ActivityFactId))))
                .SelectMany(m => new[] { universe.Entries[m.CalendarEntryId].Day, universe.Facts[m.ActivityFactId].Day })
                .Where(d => !days.Contains(d))
                .ToList();
            if (freed.Count > 0 && attempt < MaxWindowExpansions)
            {
                seeds.UnionWith(freed);
                continue;
            }

            return await PersistAsync(userId, universe, inputs, working, ct);
        }
    }

    /// <summary>I giorni toccati con +-<see cref="MatchingRules.ManualDayWindow"/> giorni attorno a ciascuno, entro i limiti di <see cref="DateOnly"/>.</summary>
    private static HashSet<DateOnly> Expand(IReadOnlyCollection<DateOnly> seeds)
    {
        var days = new HashSet<DateOnly>();
        foreach (var seed in seeds)
        {
            for (var offset = -MatchingRules.ManualDayWindow; offset <= MatchingRules.ManualDayWindow; offset++)
            {
                var number = seed.DayNumber + offset;
                if (number >= DateOnly.MinValue.DayNumber && number <= DateOnly.MaxValue.DayNumber)
                {
                    days.Add(DateOnly.FromDayNumber(number));
                }
            }
        }

        return days;
    }

    /// <summary>
    /// Legge, con query per insieme (mai una per riga), le voci e i fatti dei giorni e degli id richiesti, gli abbinamenti che li toccano e i capi mancanti di questi:
    /// dopo questo passo ogni abbinamento letto ha entrambi i capi nell'universo.
    /// </summary>
    private async Task<Universe> LoadAsync(
        Guid userId, HashSet<DateOnly> days, IReadOnlyCollection<Guid> factIds, IReadOnlyCollection<Guid> entryIds, CancellationToken ct)
    {
        var dayList = days.ToArray();
        var wantedFacts = factIds.ToArray();
        var wantedEntries = entryIds.ToArray();

        var entries = (await db.CalendarEntries.ForUser(userId)
            .Where(e => dayList.Contains(e.Day) || wantedEntries.Contains(e.Id))
            .ToListAsync(ct)).ToDictionary(e => e.Id);
        var facts = (await db.ActivityFacts.AsNoTracking().ForUser(userId)
            .Where(f => dayList.Contains(f.Day) || wantedFacts.Contains(f.Id))
            .ToListAsync(ct)).ToDictionary(f => f.Id);

        // Chiusura: ogni voce e ogni attivita' dell'universo porta TUTTE le sue righe di abbinamento (anche quelle verso capi lontani), e i capi
        // di queste righe entrano a loro volta, finche' l'insieme non cresce piu'. Senza, una voce (o un'attivita') caricata solo perche' capo di una
        // riga lontana non mostrerebbe la sua coppia in vigore verso un capo NON caricato: il ricalcolo potrebbe proporgliene un'altra e violare gli
        // indici unici parziali (23505). Ogni giro interroga solo le chiavi nuove; i giri sono limitati (le catene reali ne richiedono 1 o 2).
        var matches = new Dictionary<Guid, Match>();
        var queriedEntries = new HashSet<Guid>();
        var queriedFacts = new HashSet<Guid>();
        for (var round = 0; ; round++)
        {
            var newEntryKeys = entries.Keys.Where(queriedEntries.Add).ToArray();
            var newFactKeys = facts.Keys.Where(queriedFacts.Add).ToArray();
            if (newEntryKeys.Length == 0 && newFactKeys.Length == 0)
            {
                break;
            }

            if (round >= MaxClosureRounds)
            {
                throw new InvalidOperationException("La chiusura degli abbinamenti non si e' stabilizzata entro il numero massimo di giri.");
            }

            var found = await db.Matches.ForUser(userId)
                .Where(m => newEntryKeys.Contains(m.CalendarEntryId) || newFactKeys.Contains(m.ActivityFactId))
                .ToListAsync(ct);
            foreach (var match in found)
            {
                matches[match.Id] = match;
            }

            var missingEntries = found.Select(m => m.CalendarEntryId).Where(id => !entries.ContainsKey(id)).Distinct().ToArray();
            if (missingEntries.Length > 0)
            {
                foreach (var entry in await db.CalendarEntries.ForUser(userId).Where(e => missingEntries.Contains(e.Id)).ToListAsync(ct))
                {
                    entries[entry.Id] = entry;
                }
            }

            var missingFacts = found.Select(m => m.ActivityFactId).Where(id => !facts.ContainsKey(id)).Distinct().ToArray();
            if (missingFacts.Length > 0)
            {
                foreach (var fact in await db.ActivityFacts.AsNoTracking().ForUser(userId).Where(f => missingFacts.Contains(f.Id)).ToListAsync(ct))
                {
                    facts[fact.Id] = fact;
                }
            }
        }

        // Un abbinamento con un capo che non e' dell'utente non si vede mai (la FK lo rende impossibile, ma l'isolamento non dipende da questo).
        var usable = matches.Values.Where(m => entries.ContainsKey(m.CalendarEntryId) && facts.ContainsKey(m.ActivityFactId) && m.UserId == userId).ToList();
        return new Universe { Days = days, Entries = entries, Facts = facts, Matches = usable };
    }

    private static Inputs BuildInputs(Universe universe)
    {
        // Le voci di un piano sono copie dello stesso documento: ogni documento si risolve una volta sola.
        var memo = new Dictionary<(string Sport, int Schema, string Document), (double? Duration, double? Distance)>();
        var workouts = universe.Entries.Values.Select(e => ToWorkout(e, memo)).ToList();
        var activities = universe.Facts.Values
            .Where(f => f.DeletedAt is null)
            .Select(f => new ActivityFacts(Id(f.Id), f.Day, f.StartTime, ActivitySportOf(f.Sport), f.MovingSeconds, f.DistanceMeters))
            .ToList();
        var tombstoned = universe.Facts.Values.Where(f => f.DeletedAt is not null).Select(f => f.Id).ToList();
        return new Inputs(workouts, activities, tombstoned);
    }

    /// <summary>Fatti pianificati di una voce per chi sta fuori dal servizio (stesso calcolo di <see cref="ToWorkout"/>; <paramref name="memo"/> evita di risolvere piu' volte lo stesso documento).</summary>
    internal static PlannedWorkoutFacts PlannedFactsOf(
        CalendarEntry entry, Dictionary<(string Sport, int Schema, string Document), (double? Duration, double? Distance)>? memo = null) =>
        ToWorkout(entry, memo ?? []);

    /// <summary>
    /// Fatti pianificati di una voce, SENZA soglie ne' zone (il consumatore non ha il token dell'utente, DEC-001): durata e distanza dei soli step a tempo o a
    /// distanza. Un multisport non si abbina mai (nessun calcolo); un documento non leggibile non da' valori (la voce resta abbinabile a mano).
    /// </summary>
    private static PlannedWorkoutFacts ToWorkout(
        CalendarEntry entry, Dictionary<(string Sport, int Schema, string Document), (double? Duration, double? Distance)> memo)
    {
        var sport = entry.Sport switch
        {
            "run" => WorkoutSport.Run,
            "ride" => WorkoutSport.Ride,
            "swim" => WorkoutSport.Swim,
            _ => WorkoutSport.Multisport,
        };

        (double? Duration, double? Distance) planned = (null, null);
        if (sport != WorkoutSport.Multisport)
        {
            var key = (entry.Sport, entry.SchemaVersion, entry.Document);
            if (!memo.TryGetValue(key, out planned))
            {
                if (CalendarService.ReadDocument(entry) is { } document)
                {
                    var totals = TemplateResolution.Totals(document, AthleteThresholds.Empty, AthleteZones.Empty, out _);
                    planned = (totals.DurationSeconds, totals.DistanceMeters);
                }

                memo[key] = planned;
            }
        }

        return new PlannedWorkoutFacts(Id(entry.Id), entry.Day, sport, planned.Duration, planned.Distance);
    }

    private static ActivitySport ActivitySportOf(string sport) => sport switch
    {
        "run" => ActivitySport.Run,
        "ride" => ActivitySport.Ride,
        "swim" => ActivitySport.Swim,
        _ => ActivitySport.Other,
    };

    private static MatchState StateOf(string state) => state switch
    {
        Automatic => MatchState.Automatic,
        Manual => MatchState.Manual,
        _ => MatchState.Dissolved,
    };

    private static string StateText(MatchState state) => state switch
    {
        MatchState.Automatic => Automatic,
        MatchState.Manual => Manual,
        _ => Dissolved,
    };

    // ---------- scrittura della differenza ----------

    private async Task<RunOutcome> PersistAsync(
        Guid userId,
        Universe universe,
        Inputs inputs,
        IReadOnlyList<ExistingMatch> final,
        CancellationToken ct)
    {
        var now = Now();
        var workouts = inputs.Workouts.ToDictionary(w => w.Id, StringComparer.Ordinal);
        var activities = inputs.Activities.ToDictionary(a => a.Id, StringComparer.Ordinal);
        var rows = universe.Matches.ToDictionary(m => (Id(m.CalendarEntryId), Id(m.ActivityFactId)));
        var finalByPair = final.ToDictionary(m => (m.WorkoutId, m.ActivityId));
        var touched = new HashSet<Guid>();

        // Passo 1: cancellazioni e scioglimenti (liberano gli indici unici parziali).
        foreach (var (pair, row) in rows)
        {
            if (finalByPair.ContainsKey(pair) || row.State == Dissolved)
            {
                continue;
            }

            db.Matches.Remove(row);   // coppia non piu' proposta o decaduta con la sua attivita': senza memoria (vedi le note della classe)
            touched.Add(row.CalendarEntryId);
        }

        foreach (var (pair, match) in finalByPair)
        {
            if (rows.TryGetValue(pair, out var row) && row.State != Dissolved && match.State == MatchState.Dissolved)
            {
                row.State = Dissolved;
                row.DissolvedReason = match.DissolvedReason;
                row.UpdatedAt = now;
                touched.Add(row.CalendarEntryId);
            }
        }

        if (db.ChangeTracker.HasChanges())
        {
            await db.SaveChangesAsync(ct);
        }

        // Passo 2: inserimenti, riattivazioni, punteggi e versione delle voci.
        foreach (var (pair, match) in finalByPair)
        {
            var entryId = Guid.Parse(pair.Item1);
            var factId = Guid.Parse(pair.Item2);
            var score = match.State == MatchState.Automatic && workouts.TryGetValue(pair.Item1, out var w) && activities.TryGetValue(pair.Item2, out var a)
                ? MatchingRules.Evaluate(w, a)?.Score
                : null;

            if (!rows.TryGetValue(pair, out var row))
            {
                EnsureSameUser(userId, universe.Entries[entryId], universe.Facts[factId]);
                db.Matches.Add(new Match
                {
                    Id = Guid.NewGuid(),
                    UserId = userId,
                    CalendarEntryId = entryId,
                    ActivityFactId = factId,
                    State = StateText(match.State),
                    DissolvedReason = match.DissolvedReason,
                    Score = score,
                    CreatedAt = now,
                    UpdatedAt = now,
                });
                touched.Add(entryId);
                continue;
            }

            var state = StateText(match.State);
            if (row.State != state || row.DissolvedReason != match.DissolvedReason)
            {
                // Una coppia sciolta e riconfermata a mano riusa la riga: il punteggio dell'automatico di allora non vale piu'.
                row.Score = row.State == Dissolved ? score : row.Score;
                row.State = state;
                row.DissolvedReason = match.DissolvedReason;
                row.UpdatedAt = now;
                touched.Add(entryId);
            }
            else if (match.State == MatchState.Automatic && score is { } fresh && (row.Score is not { } old || Math.Abs(old - fresh) > 1e-12))
            {
                row.Score = fresh;   // l'attivita' aggiornata cambia il punteggio senza cambiare lo stato: la versione della voce non sale
                row.UpdatedAt = now;
            }
        }

        foreach (var entryId in touched)
        {
            if (universe.Entries.TryGetValue(entryId, out var entry))
            {
                entry.UpdatedAt = now;
                db.Entry(entry).Property(e => e.UpdatedAt).IsModified = true;   // marca la voce modificata: la versione sale di uno (DbContext)
            }
        }

        if (db.ChangeTracker.HasChanges())
        {
            await db.SaveChangesAsync(ct);
        }

        return new RunOutcome(touched);
    }

    private static void EnsureSameUser(Guid userId, CalendarEntry entry, ActivityFact fact)
    {
        if (entry.UserId != userId || fact.UserId != userId)
        {
            throw new InvalidOperationException("Un abbinamento lega solo una voce e un'attivita' dello stesso utente.");
        }
    }
}
