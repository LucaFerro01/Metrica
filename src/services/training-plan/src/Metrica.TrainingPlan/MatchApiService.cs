using Metrica.TrainingPlan.Core;
using Microsoft.EntityFrameworkCore;

namespace Metrica.TrainingPlan;

/// <summary>Stati dell'abbinamento nel contratto (<c>state</c> e <c>matchState</c>): i valori di <c>matches.state</c> piu' <c>none</c> e <c>notMatchable</c>.</summary>
internal static class MatchStates
{
    public const string None = "none";
    public const string Automatic = "automatic";
    public const string Manual = "manual";
    public const string Dissolved = "dissolved";

    /// <summary>Come <see cref="EntryStates.NotMatchable"/>: stesso testo, stesso significato (multisport).</summary>
    public const string NotMatchable = EntryStates.NotMatchable;
}

/// <summary>Regole dell'abbinamento nella spiegazione, oltre ai motivi di scioglimento di <see cref="MatchReasons"/> (che sono la regola stessa).</summary>
internal static class MatchRules
{
    /// <summary>L'atleta ha scelto o confermato l'abbinamento.</summary>
    public const string AthleteChoice = "athlete-choice";

    /// <summary>Nessun abbinamento ne' scioglimento.</summary>
    public const string NoMatch = "no-match";
}

/// <summary>L'abbinamento in vigore di una voce, con i fatti dell'attivita' che servono all'aderenza e alla spiegazione.</summary>
internal sealed record ActiveMatchView(Guid FactId, Guid ActivityId, string State, double? Score, DateOnly Day, string Sport, double? MovingSeconds, double? DistanceMeters);

/// <summary>L'ultimo abbinamento sciolto della voce (su un'attivita' non rimossa).</summary>
internal sealed record DissolvedMatchView(Guid ActivityId, string? Reason);

/// <summary>Una voce, copia SENZA tracciamento, con il suo abbinamento in vigore o, se non c'e', l'ultimo sciolto.</summary>
internal sealed record EntryMatchSnapshot(CalendarEntry Entry, ActiveMatchView? Active, DissolvedMatchView? Dissolved);

internal enum MatchWriteStatus
{
    Done,
    EntryNotFound,
    ActivityNotFound,
    VersionConflict,
    NotCandidate,
    NoActiveMatch,
}

/// <summary>Esito di una scrittura: con <see cref="MatchWriteStatus.Done"/> lo stato FINALE letto nella stessa transazione (versione compresa).</summary>
internal sealed record MatchWriteResult(MatchWriteStatus Status, EntryMatchSnapshot? Snapshot = null, string? Reason = null)
{
    public static MatchWriteResult Of(MatchWriteStatus status, string? reason = null) => new(status, null, reason);
}

/// <summary>
/// Letture e correzioni manuali degli abbinamenti per le API (REQ-025, REQ-028, REQ-029, REQ-039, REQ-043; DEC-012, DEC-020). Le modifiche delegano a
/// <see cref="MatchingService"/> (punto unico del matching): qui si aggiungono solo la transazione, il controllo di <c>If-Match</c> e la lettura dello stato finale.
/// </summary>
/// <remarks>
/// <para><b>Blocchi e transazione.</b> Ogni scrittura apre UNA transazione e prende il blocco del calendario dell'utente PRIMA di leggere la voce e di controllare la
/// versione (come le scritture di <see cref="CalendarService"/>; ordine in <see cref="TrainingPlanLocks"/>): nessun consumatore o altra scrittura puo' cambiare la voce tra il
/// controllo e la modifica, quindi di due richieste con la stessa versione una sola vince e l'altra trova la versione nuova (409). I metodi di <see cref="MatchingService"/>
/// si chiamano SOLO con la transazione gia' aperta e il blocco gia' preso (lo rivedono rientrando senza attese). Lo stato finale e la versione per la risposta si leggono nella
/// stessa transazione, quindi l'ETag restituito e' esattamente quello prodotto da questa modifica. Le chiamate ad analytics per l'aderenza avvengono DOPO il commit, mai con il blocco in mano.</para>
/// <para><b>Letture.</b> Si legge prima la voce (versione) e poi gli abbinamenti: se una scrittura si intromette lo stato e' piu' nuovo della versione, quindi un
/// <c>If-Match</c> con quell'ETag fallisce con 409 (mai il contrario). Ogni query passa da <see cref="UserScope.ForUser"/>.</para>
/// </remarks>
internal sealed class MatchApiService(TrainingPlanDbContext db, MatchingService matching)
{
    /// <summary>Candidati restituiti al massimo da <see cref="ReadActivityAsync"/>.</summary>
    public const int MaxCandidates = 50;

    /// <summary>Voci lette al massimo per calcolare i candidati (per giorno e id): limita il lavoro con calendari molto pieni.</summary>
    public const int MaxScannedEntries = 200;

    private const string ActiveAutomatic = "automatic";
    private const string ActiveManual = "manual";

    // ---------- letture ----------

    public async Task<EntryMatchSnapshot?> ReadAsync(Guid userId, Guid entryId, CancellationToken ct)
    {
        var entry = await db.CalendarEntries.AsNoTracking().ForUser(userId).FirstOrDefaultAsync(e => e.Id == entryId, ct);
        if (entry is null)
        {
            return null;
        }

        if (entry.Sport == "multisport")
        {
            return new EntryMatchSnapshot(entry, null, null);   // non si abbina mai (REQ-027)
        }

        var active = await (
            from m in db.Matches.AsNoTracking().ForUser(userId)
            join f in db.ActivityFacts.AsNoTracking().ForUser(userId) on m.ActivityFactId equals f.Id
            where m.CalendarEntryId == entryId && (m.State == ActiveAutomatic || m.State == ActiveManual) && f.DeletedAt == null
            select new ActiveMatchView(f.Id, f.ActivityId, m.State, m.Score, f.Day, f.Sport, f.MovingSeconds, f.DistanceMeters)).FirstOrDefaultAsync(ct);
        if (active is not null)
        {
            return new EntryMatchSnapshot(entry, active, null);
        }

        var dissolved = await (
            from m in db.Matches.AsNoTracking().ForUser(userId)
            join f in db.ActivityFacts.AsNoTracking().ForUser(userId) on m.ActivityFactId equals f.Id
            where m.CalendarEntryId == entryId && m.State == MatchStates.Dissolved && f.DeletedAt == null
            orderby m.UpdatedAt descending, m.Id
            select new DissolvedMatchView(f.ActivityId, m.DissolvedReason)).FirstOrDefaultAsync(ct);
        return new EntryMatchSnapshot(entry, null, dissolved);
    }

    /// <summary>L'abbinamento corrente di un'attivita' e i candidati (DEC-020), o <c>null</c> se l'attivita' non c'e', non e' dell'utente o e' stata rimossa.</summary>
    public async Task<ActivityMatchResponse?> ReadActivityAsync(Guid userId, Guid activityId, CancellationToken ct)
    {
        var fact = await db.ActivityFacts.AsNoTracking().ForUser(userId)
            .Where(f => f.ActivityId == activityId && f.DeletedAt == null)
            .OrderBy(f => f.Id)
            .FirstOrDefaultAsync(ct);
        if (fact is null)
        {
            return null;
        }

        var current = await (
            from m in db.Matches.AsNoTracking().ForUser(userId)
            join e in db.CalendarEntries.AsNoTracking().ForUser(userId) on m.CalendarEntryId equals e.Id
            where m.ActivityFactId == fact.Id && (m.State == ActiveAutomatic || m.State == ActiveManual)
            select new ActivityMatchCurrent(e.Id, m.State, m.Score, e.Version)).FirstOrDefaultAsync(ct);

        var candidates = new List<ActivityMatchCandidate>();
        if (fact.Sport is "run" or "ride" or "swim")
        {
            var first = DateOnly.FromDayNumber(Math.Max(fact.Day.DayNumber - MatchingRules.ManualDayWindow, DateOnly.MinValue.DayNumber));
            var last = DateOnly.FromDayNumber(Math.Min(fact.Day.DayNumber + MatchingRules.ManualDayWindow, DateOnly.MaxValue.DayNumber));
            var rows = await (
                from e in db.CalendarEntries.AsNoTracking().ForUser(userId)
                where e.Sport == fact.Sport && e.Day >= first && e.Day <= last
                orderby e.Day, e.Id
                let a = (from m in db.Matches.AsNoTracking().ForUser(userId)
                         where m.CalendarEntryId == e.Id && (m.State == ActiveAutomatic || m.State == ActiveManual)
                         select m.State).FirstOrDefault()
                select new { Entry = e, State = a }).Take(MaxScannedEntries).ToListAsync(ct);

            var activity = new ActivityFacts(
                fact.Id.ToString("D"), fact.Day, fact.StartTime, fact.Sport switch { "run" => ActivitySport.Run, "ride" => ActivitySport.Ride, _ => ActivitySport.Swim },
                fact.MovingSeconds, fact.DistanceMeters);
            var memo = new Dictionary<(string Sport, int Schema, string Document), (double? Duration, double? Distance)>();
            foreach (var row in rows)
            {
                var workout = MatchingService.PlannedFactsOf(row.Entry, memo);
                var score = MatchingRules.Evaluate(workout, activity)?.Score;
                candidates.Add(new ActivityMatchCandidate(
                    row.Entry.Id, row.Entry.Day, row.Entry.Title, row.Entry.Sport, row.Entry.Version, score, row.State ?? MatchStates.None, current is not null && current.EntryId == row.Entry.Id));
            }
        }

        var ordered = candidates
            .OrderByDescending(c => c.Score ?? -1.0)
            .ThenBy(c => c.Day)
            .ThenBy(c => c.EntryId)
            .Take(MaxCandidates)
            .ToList();
        return new ActivityMatchResponse(activityId, fact.Day, fact.Sport, current, ordered);
    }

    // ---------- scritture ----------

    /// <summary>
    /// Abbina a mano l'attivita' alla voce (stato <c>manual</c>): se la coppia e' gia' abbinata in automatico la conferma, altrimenti sostituisce
    /// (<see cref="MatchingService.ManualReplaceAsync"/>: la coppia precedente della voce e quella dell'attivita' diventano <c>dissolved</c>).
    /// Controlli, nell'ordine: voce (404), versione (409), attivita' (404), candidatura (422).
    /// </summary>
    public async Task<MatchWriteResult> PutAsync(Guid userId, Guid entryId, int expectedVersion, Guid activityId, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await TrainingPlanLocks.CalendarAsync(db, userId, ct);

        var entry = await db.CalendarEntries.AsNoTracking().ForUser(userId).Where(e => e.Id == entryId).Select(e => new { e.Version, e.Sport, e.Day }).FirstOrDefaultAsync(ct);
        if (entry is null)
        {
            return MatchWriteResult.Of(MatchWriteStatus.EntryNotFound);
        }

        if (entry.Version != expectedVersion)
        {
            return MatchWriteResult.Of(MatchWriteStatus.VersionConflict);
        }

        var fact = await db.ActivityFacts.AsNoTracking().ForUser(userId)
            .Where(f => f.ActivityId == activityId && f.DeletedAt == null)
            .OrderBy(f => f.Id)
            .Select(f => new { f.Id, f.Sport, f.Day })
            .FirstOrDefaultAsync(ct);
        if (fact is null)
        {
            return MatchWriteResult.Of(MatchWriteStatus.ActivityNotFound);
        }

        if (NotCandidateReason(entry.Sport, entry.Day, fact.Sport, fact.Day) is { } reason)
        {
            return MatchWriteResult.Of(MatchWriteStatus.NotCandidate, reason);
        }

        var automaticOnThisEntry = await db.Matches.AsNoTracking().ForUser(userId)
            .AnyAsync(m => m.CalendarEntryId == entryId && m.ActivityFactId == fact.Id && m.State == ActiveAutomatic, ct);
        var result = automaticOnThisEntry
            ? await matching.ConfirmAsync(userId, entryId, activityId, ct)
            : await matching.ManualReplaceAsync(userId, entryId, activityId, ct);
        switch (result.Status)
        {
            case MatchOperationStatus.EntryNotFound:
                return MatchWriteResult.Of(MatchWriteStatus.EntryNotFound);
            case MatchOperationStatus.ActivityNotFound:
                return MatchWriteResult.Of(MatchWriteStatus.ActivityNotFound);
            case MatchOperationStatus.NotCandidate:
                return MatchWriteResult.Of(MatchWriteStatus.NotCandidate, NotCandidateReason(entry.Sport, entry.Day, fact.Sport, fact.Day) ?? NotCandidateReasons.SportMismatch);
        }

        var snapshot = await ReadAsync(userId, entryId, ct);
        await transaction.CommitAsync(ct);
        return new MatchWriteResult(MatchWriteStatus.Done, snapshot);
    }

    /// <summary>Scioglie l'abbinamento in vigore della voce (<c>athlete-dissolved</c>). Controlli: voce (404), versione (409), abbinamento in vigore (409 <c>no-active-match</c>).</summary>
    public async Task<MatchWriteResult> DissolveAsync(Guid userId, Guid entryId, int expectedVersion, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await TrainingPlanLocks.CalendarAsync(db, userId, ct);

        var entry = await db.CalendarEntries.AsNoTracking().ForUser(userId).Where(e => e.Id == entryId).Select(e => new { e.Version }).FirstOrDefaultAsync(ct);
        if (entry is null)
        {
            return MatchWriteResult.Of(MatchWriteStatus.EntryNotFound);
        }

        if (entry.Version != expectedVersion)
        {
            return MatchWriteResult.Of(MatchWriteStatus.VersionConflict);
        }

        var hasActive = await db.Matches.AsNoTracking().ForUser(userId)
            .AnyAsync(m => m.CalendarEntryId == entryId && (m.State == ActiveAutomatic || m.State == ActiveManual), ct);
        if (!hasActive)
        {
            return MatchWriteResult.Of(MatchWriteStatus.NoActiveMatch);
        }

        var result = await matching.DissolveAsync(userId, entryId, ct);
        if (result.Status == MatchOperationStatus.EntryNotFound)
        {
            return MatchWriteResult.Of(MatchWriteStatus.EntryNotFound);
        }

        var snapshot = await ReadAsync(userId, entryId, ct);
        await transaction.CommitAsync(ct);
        return new MatchWriteResult(MatchWriteStatus.Done, snapshot);
    }

    /// <summary>Perche' la coppia non si abbina a mano (DEC-020), o <c>null</c> se e' un candidato: multisport, sport diverso, oltre +-3 giorni UTC.</summary>
    internal static string? NotCandidateReason(string entrySport, DateOnly entryDay, string activitySport, DateOnly activityDay)
    {
        if (entrySport == "multisport")
        {
            return NotCandidateReasons.Multisport;
        }

        if (entrySport != activitySport)
        {
            return NotCandidateReasons.SportMismatch;
        }

        return MatchingRules.IsWithinManualWindow(entryDay, activityDay) ? null : NotCandidateReasons.OutsideWindow;
    }
}
