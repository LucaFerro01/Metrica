using System.Linq.Expressions;
using Metrica.TrainingPlan.Core;
using Microsoft.EntityFrameworkCore;

namespace Metrica.TrainingPlan;

/// <summary>Che cosa e' cambiato in una voce: serve al punto di estensione <c>OnEntriesChangedAsync</c> (T16: ricalcolo del matching).</summary>
internal enum CalendarChangeKind
{
    Created,
    Edited,
    Moved,
    Deleted,
}

/// <summary>
/// Una modifica gia' scritta (nella transazione in corso) su una voce: la voce, il suo giorno e il suo sport PRIMA della modifica (per
/// <see cref="CalendarChangeKind.Created"/> non ci sono: <c>null</c>).
/// </summary>
internal sealed record CalendarChange(CalendarChangeKind Kind, CalendarEntry Entry, DateOnly? PreviousDay, string? PreviousSport);

/// <summary>Esito di una scrittura sul calendario.</summary>
internal enum CalendarWriteStatus
{
    Done,
    NotFound,
    Conflict,
    TemplateNotFound,
    LimitExceeded,
    StoredDocumentInvalid,
}

/// <summary>Esito con la voce scritta (tracciata dal contesto, con la versione finale) e il suo documento letto dal Core.</summary>
internal sealed record CalendarWriteResult(CalendarWriteStatus Status, CalendarEntry? Entry = null, WorkoutDocument? Document = null)
{
    public static CalendarWriteResult Of(CalendarWriteStatus status) => new(status);
}

/// <summary>
/// Voce letta con il suo abbinamento in vigore (<c>automatic</c> o <c>manual</c>), se c'e': stato, punteggio, attivita' e i suoi fatti di volume (per l'aderenza);
/// se non c'e', se esiste un abbinamento sciolto su un'attivita' non rimossa (<see cref="HasDissolved"/>, con il motivo dell'ultimo).
/// </summary>
internal sealed record CalendarEntryRow(
    CalendarEntry Entry,
    string? MatchState,
    double? MatchScore,
    Guid? MatchActivityId,
    double? MatchMovingSeconds = null,
    double? MatchDistanceMeters = null,
    bool HasDissolved = false,
    string? DissolvedReason = null);

/// <summary>
/// Il PUNTO UNICO delle modifiche alle voci del calendario (REQ-009, REQ-010, REQ-039, REQ-042, REQ-043): creazione (da template o nuova),
/// sostituzione, spostamento, copia e cancellazione. Ogni query passa da <see cref="UserScope.ForUser"/>: una voce di un altro utente e'
/// indistinguibile da una inesistente. Nessun dato di una voce nei log.
/// </summary>
/// <remarks>
/// <para><b>Concorrenza.</b> Come per i template: la versione attesa (<c>If-Match</c>) diventa il valore ORIGINALE del token di concorrenza e il
/// <see cref="TrainingPlanDbContext"/> la incrementa. Ogni scrittura e' UNA transazione (<c>InTransactionAsync</c>): modifica, punto di estensione,
/// commit. Il limite di voci si verifica sotto un blocco consultivo per utente.</para>
/// <para><b>Matching (T16).</b> Dopo il primo <c>SaveChanges</c> e prima del commit, ogni scrittura chiama
/// <c>OnEntriesChangedAsync</c> con l'elenco delle modifiche, nella STESSA transazione e con lo stesso contesto: li' <see cref="MatchingService"/> ricalcola gli
/// abbinamenti (creazione, spostamento, modifica, cancellazione e voci generate da un piano) e scrive la <c>version</c> della voce a ogni cambio di abbinamento
/// (DEC-020); la voce e' la stessa istanza tracciata, quindi la risposta riporta la versione FINALE. Ogni scrittura prende subito il blocco consultivo del
/// calendario dell'utente (ordine dei blocchi in <see cref="TrainingPlanLocks"/>): serializza le scritture con il consumatore degli eventi, che ricalcola gli stessi abbinamenti.</para>
/// <para><b>Regola di <c>edited_by_user</c>.</b> La creazione e la copia sono dell'atleta ma non sono una modifica: <c>false</c>. Ogni
/// sostituzione e ogni spostamento (anche di una voce generata da un piano) lo pongono a <c>true</c>, cosi' "riapplica il piano" (T15) conserva le
/// voci modificate a mano.</para>
/// </remarks>
internal sealed class CalendarService(TrainingPlanDbContext db, TimeProvider clock, MatchingService matching)
{
    /// <summary>Voci di calendario per utente (REQ-042).</summary>
    public const int MaxEntriesPerUser = 5000;

    /// <summary>Giorni massimi (con gli estremi) di un intervallo di lettura (REQ-011).</summary>
    public const int MaxRangeDays = 366;

    /// <summary>Primo e ultimo giorno ammessi per una voce (UTC).</summary>
    public static readonly DateOnly MinDay = new(2000, 1, 1);

    public static readonly DateOnly MaxDay = new(2100, 12, 31);

    private const string ActiveAutomatic = "automatic";
    private const string ActiveManual = "manual";

    /// <summary>Ora corrente al microsecondo (la precisione di <c>timestamptz</c>): la risposta di scrittura coincide con la lettura successiva.</summary>
    private DateTimeOffset Now()
    {
        var now = clock.GetUtcNow();
        return now.AddTicks(-(now.Ticks % 10));
    }

    /// <summary>Oggi (UTC) secondo l'orologio del servizio.</summary>
    public DateOnly Today() => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);

    // ---------- letture ----------

    /// <summary>
    /// Le voci dell'intervallo (estremi inclusi) con l'abbinamento in vigore, in UNA query: giorno, poi creazione, poi id. Solo gli abbinamenti
    /// <c>automatic</c> e <c>manual</c> contano; uno <c>dissolved</c> e' ignorato (un indice unico garantisce al piu' uno in vigore per voce).
    /// </summary>
    public async Task<IReadOnlyList<CalendarEntryRow>> ListAsync(Guid userId, DateOnly from, DateOnly to, CancellationToken ct) =>
        await Rows(userId, e => e.Day >= from && e.Day <= to).ToListAsync(ct);

    /// <summary>
    /// Le voci dell'intervallo (estremi inclusi) lette IN FLUSSO, una alla volta (giorno, creazione, id), senza abbinamenti e senza tracciamento: per l'esportazione (ICS), che di
    /// ogni voce tiene solo poche cifre e scarta il documento. La memoria resta quella di una voce (non di fino a 5000 documenti) e la lettura e' una sola istruzione
    /// (un'unica istantanea). Il chiamante non deve usare il contesto per altro finche' non ha finito di leggere.
    /// </summary>
    public IAsyncEnumerable<CalendarEntry> StreamAsync(Guid userId, DateOnly from, DateOnly to) =>
        db.CalendarEntries.AsNoTracking().ForUser(userId)
            .Where(e => e.Day >= from && e.Day <= to)
            .OrderBy(e => e.Day).ThenBy(e => e.CreatedAt).ThenBy(e => e.Id)
            .AsAsyncEnumerable();

    public Task<CalendarEntryRow?> FindAsync(Guid userId, Guid id, CancellationToken ct) =>
        Rows(userId, e => e.Id == id).SingleOrDefaultAsync(ct);

    private IQueryable<CalendarEntryRow> Rows(Guid userId, Expression<Func<CalendarEntry, bool>> filter) =>
        // L'abbinamento in vigore (al massimo uno per voce: indice unico parziale) e il fatto dell'attivita' (la FK ne garantisce l'esistenza)
        // sono una sottoquery correlata: una sola istruzione SQL per tutte le voci, mai una per voce.
        from e in db.CalendarEntries.AsNoTracking().ForUser(userId).Where(filter)
        orderby e.Day, e.CreatedAt, e.Id
        let a = (from m in db.Matches.AsNoTracking().ForUser(userId)
                 where m.CalendarEntryId == e.Id && (m.State == ActiveAutomatic || m.State == ActiveManual)
                 join f in db.ActivityFacts.AsNoTracking().ForUser(userId) on m.ActivityFactId equals f.Id
                 where f.DeletedAt == null   // un abbinamento su un'attivita' cancellata (lapide) non e' mai "abbinato"
                 select new { m.State, m.Score, f.ActivityId, f.MovingSeconds, f.DistanceMeters }).FirstOrDefault()
        // Lo sciolto piu' recente (solo se non c'e' un abbinamento in vigore) per lo stato dell'abbinamento nell'elenco: nella stessa istruzione SQL.
        let d = (from m in db.Matches.AsNoTracking().ForUser(userId)
                 where m.CalendarEntryId == e.Id && m.State == "dissolved"
                 join f in db.ActivityFacts.AsNoTracking().ForUser(userId) on m.ActivityFactId equals f.Id
                 where f.DeletedAt == null
                 orderby m.UpdatedAt descending, m.Id
                 select new { m.DissolvedReason }).FirstOrDefault()
        select new CalendarEntryRow(
            e,
            a == null ? null : a.State,
            a == null ? null : a.Score,
            a == null ? (Guid?)null : a.ActivityId,
            a == null ? null : a.MovingSeconds,
            a == null ? null : a.DistanceMeters,
            a == null && d != null,
            a == null && d != null ? d.DissolvedReason : null);

    /// <summary>Legge il documento di una voce con il lettore STRETTO del Core; <c>null</c> se non e' leggibile o non coincide con le colonne.</summary>
    public static WorkoutDocument? ReadDocument(CalendarEntry entry) => TemplateService.ReadDocument(entry.Document, entry.SchemaVersion, entry.Sport);

    // ---------- scritture ----------

    /// <summary>Crea una voce da un template (copia del documento) o da un documento nuovo; <see cref="CalendarWriteStatus.TemplateNotFound"/> o <see cref="CalendarWriteStatus.LimitExceeded"/> se non si puo'.</summary>
    public Task<CalendarWriteResult> CreateAsync(Guid userId, ParsedEntryCreate parsed, CancellationToken ct) =>
        InTransactionAsync(userId, async () =>
        {
            string title, sport, documentJson;
            WorkoutDocument document;
            if (parsed.TemplateId is { } templateId)
            {
                var template = await db.WorkoutTemplates.AsNoTracking().ForUser(userId).SingleOrDefaultAsync(t => t.Id == templateId, ct);
                if (template is null)
                {
                    return CalendarWriteResult.Of(CalendarWriteStatus.TemplateNotFound);
                }

                if (TemplateService.ReadDocument(template) is not { } read)
                {
                    return CalendarWriteResult.Of(CalendarWriteStatus.StoredDocumentInvalid);
                }

                document = read;
                documentJson = WorkoutDocumentJson.Serialize(read);
                title = parsed.Title ?? template.Name;
                sport = template.Sport;
            }
            else
            {
                var created = parsed.New!;
                (title, sport, document, documentJson) = (created.Title, created.Sport, created.Document, created.DocumentJson);
            }

            return await AddEntryAsync(userId, parsed.Day, title, sport, document, documentJson, ct);
        }, ct);

    /// <summary>Sostituzione di titolo, sport e documento se la versione e' quella attesa; pone <c>edited_by_user</c>.</summary>
    public Task<CalendarWriteResult> ReplaceAsync(Guid userId, Guid id, int expectedVersion, ParsedEntryReplace parsed, CancellationToken ct) =>
        InTransactionAsync(userId, async () =>
        {
            var entry = await db.CalendarEntries.ForUser(userId).SingleOrDefaultAsync(e => e.Id == id, ct);
            if (entry is null)
            {
                return CalendarWriteResult.Of(CalendarWriteStatus.NotFound);
            }

            if (entry.Version != expectedVersion)
            {
                return CalendarWriteResult.Of(CalendarWriteStatus.Conflict);
            }

            var change = new CalendarChange(CalendarChangeKind.Edited, entry, entry.Day, entry.Sport);
            entry.Title = parsed.Title;
            entry.Sport = parsed.Sport;
            entry.Document = parsed.DocumentJson;
            entry.SchemaVersion = parsed.Document.SchemaVersion;
            entry.EditedByUser = true;
            MarkModified(entry, expectedVersion);

            return await SaveModifiedAsync(entry, change, parsed.Document, ct);
        }, ct);

    /// <summary>
    /// Sposta la voce al giorno indicato (pone <c>edited_by_user</c>). Lo stesso giorno e' un successo idempotente: nessuna scrittura, la versione non
    /// cambia (la precondizione <c>If-Match</c> vale comunque).
    /// </summary>
    public Task<CalendarWriteResult> MoveAsync(Guid userId, Guid id, int expectedVersion, DateOnly day, CancellationToken ct) =>
        InTransactionAsync(userId, async () =>
        {
            var entry = await db.CalendarEntries.ForUser(userId).SingleOrDefaultAsync(e => e.Id == id, ct);
            if (entry is null)
            {
                return CalendarWriteResult.Of(CalendarWriteStatus.NotFound);
            }

            if (entry.Version != expectedVersion)
            {
                return CalendarWriteResult.Of(CalendarWriteStatus.Conflict);
            }

            if (ReadDocument(entry) is not { } document)
            {
                return CalendarWriteResult.Of(CalendarWriteStatus.StoredDocumentInvalid);
            }

            if (entry.Day == day)
            {
                return new CalendarWriteResult(CalendarWriteStatus.Done, entry, document);
            }

            var change = new CalendarChange(CalendarChangeKind.Moved, entry, entry.Day, entry.Sport);
            entry.Day = day;
            entry.EditedByUser = true;
            MarkModified(entry, expectedVersion);

            return await SaveModifiedAsync(entry, change, document, ct);
        }, ct);

    /// <summary>
    /// Copia la voce (richiede la versione letta della sorgente) in una NUOVA voce al giorno indicato: snapshot del documento, versione 1,
    /// <c>edited_by_user</c> falso, nessun piano e nessun abbinamento; conta per il limite. La sorgente non cambia.
    /// </summary>
    public Task<CalendarWriteResult> CopyAsync(Guid userId, Guid id, int expectedVersion, DateOnly day, CancellationToken ct) =>
        InTransactionAsync(userId, async () =>
        {
            var source = await db.CalendarEntries.AsNoTracking().ForUser(userId).SingleOrDefaultAsync(e => e.Id == id, ct);
            if (source is null)
            {
                return CalendarWriteResult.Of(CalendarWriteStatus.NotFound);
            }

            if (source.Version != expectedVersion)
            {
                return CalendarWriteResult.Of(CalendarWriteStatus.Conflict);
            }

            if (ReadDocument(source) is not { } document)
            {
                return CalendarWriteResult.Of(CalendarWriteStatus.StoredDocumentInvalid);
            }

            return await AddEntryAsync(userId, day, source.Title, source.Sport, document, WorkoutDocumentJson.Serialize(document), ct);
        }, ct);

    /// <summary>
    /// Cancella la voce se la versione e' quella attesa; gli abbinamenti seguono (FK a cascata), i fatti delle attivita' restano e le attivita' liberate sono
    /// rivalutate dal matching (un'altra voce dello stesso giorno puo' abbinarle).
    /// </summary>
    public Task<CalendarWriteResult> DeleteAsync(Guid userId, Guid id, int expectedVersion, CancellationToken ct) =>
        InTransactionAsync(userId, async () =>
        {
            var entry = await db.CalendarEntries.ForUser(userId).SingleOrDefaultAsync(e => e.Id == id, ct);
            if (entry is null)
            {
                return CalendarWriteResult.Of(CalendarWriteStatus.NotFound);
            }

            if (entry.Version != expectedVersion)
            {
                return CalendarWriteResult.Of(CalendarWriteStatus.Conflict);
            }

            var change = new CalendarChange(CalendarChangeKind.Deleted, entry, entry.Day, entry.Sport);
            db.Entry(entry).Property(e => e.Version).OriginalValue = expectedVersion;
            db.CalendarEntries.Remove(entry);
            try
            {
                await SaveAsync([change], ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Modificata o cancellata da un'altra richiesta nel frattempo: se la riga non c'e' piu' e' come una voce inesistente.
                db.ChangeTracker.Clear();
                return CalendarWriteResult.Of(
                    await db.CalendarEntries.AsNoTracking().ForUser(userId).AnyAsync(e => e.Id == id, ct)
                        ? CalendarWriteStatus.Conflict
                        : CalendarWriteStatus.NotFound);
            }

            return CalendarWriteResult.Of(CalendarWriteStatus.Done);
        }, ct);

    // ---------- applicazione di un piano (T15) ----------

    /// <summary>
    /// Transazione di una modifica del calendario guidata da un piano (<c>apply</c>): apre la transazione, prende il blocco consultivo per utente (come la
    /// creazione di una voce: nessun'altra creazione si intrufola tra il conteggio e la scrittura) ed esegue <paramref name="work"/>, che decide se confermare.
    /// </summary>
    internal async Task<T> InUserTransactionAsync<T>(Guid userId, Func<Task<(T Result, bool Commit)>> work, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await TrainingPlanLocks.CalendarAsync(db, userId, ct);
        var (result, commit) = await work();
        if (commit)
        {
            await transaction.CommitAsync(ct);
        }

        return result;
    }

    /// <summary>Le voci generate dal piano (<c>plan_id</c>), TRACCIATE dal contesto, con il fatto che abbiano un abbinamento in vigore (<c>automatic</c> o <c>manual</c>) su un'attivita' non cancellata.</summary>
    internal async Task<IReadOnlyList<(CalendarEntry Entry, bool Matched)>> PlanEntriesAsync(Guid userId, Guid planId, CancellationToken ct)
    {
        var rows = await db.CalendarEntries.ForUser(userId)
            .Where(e => e.PlanId == planId)
            .OrderBy(e => e.Day).ThenBy(e => e.CreatedAt).ThenBy(e => e.Id)
            .Select(e => new
            {
                Entry = e,
                Matched = db.Matches.ForUser(userId).Any(m => m.CalendarEntryId == e.Id && (m.State == ActiveAutomatic || m.State == ActiveManual)
                    && db.ActivityFacts.Any(f => f.Id == m.ActivityFactId && f.DeletedAt == null)),
            })
            .ToListAsync(ct);
        return [.. rows.Select(r => (r.Entry, r.Matched))];
    }

    /// <summary>Una nuova voce generata da un piano: snapshot del documento, versione 1, non modificata a mano.</summary>
    internal CalendarEntry NewPlanEntry(Guid userId, Guid planId, string phase, DateOnly day, string title, string sport, string documentJson, int schemaVersion)
    {
        var now = Now();
        return new CalendarEntry
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Day = day,
            Sport = sport,
            Title = title,
            Document = documentJson,
            SchemaVersion = schemaVersion,
            PlanId = planId,
            Phase = phase,
            EditedByUser = false,
            Version = 1,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    /// <summary>
    /// Scrive le voci di un piano: rimuove <paramref name="remove"/> (tracciate, con la versione letta come token di concorrenza), aggiunge <paramref name="add"/> e
    /// chiama il punto di estensione con TUTTE le modifiche (<see cref="CalendarChangeKind.Deleted"/> e <see cref="CalendarChangeKind.Created"/>), nella stessa transazione e
    /// nello stesso <c>SaveChanges</c> delle altre modifiche tracciate (il piano). Tutto o niente: oltre il limite di voci o con una voce cambiata nel frattempo non si scrive nulla.
    /// Va chiamata dentro <see cref="InUserTransactionAsync{T}"/>.
    /// </summary>
    internal async Task<CalendarWriteStatus> WritePlanEntriesAsync(
        Guid userId, IReadOnlyList<CalendarEntry> remove, IReadOnlyList<CalendarEntry> add, CancellationToken ct)
    {
        if (add.Count > 0)
        {
            var current = await db.CalendarEntries.ForUser(userId).CountAsync(ct);
            if (current - remove.Count + add.Count > MaxEntriesPerUser)
            {
                return CalendarWriteStatus.LimitExceeded;
            }
        }

        var changes = new List<CalendarChange>(remove.Count + add.Count);
        changes.AddRange(remove.Select(e => new CalendarChange(CalendarChangeKind.Deleted, e, e.Day, e.Sport)));
        changes.AddRange(add.Select(e => new CalendarChange(CalendarChangeKind.Created, e, null, null)));
        db.CalendarEntries.RemoveRange(remove);
        db.CalendarEntries.AddRange(add);
        try
        {
            await SaveAsync(changes, ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return CalendarWriteStatus.Conflict;   // una voce (o il piano) e' cambiata dopo la lettura: nulla e' stato scritto
        }

        return CalendarWriteStatus.Done;
    }

    // ---------- meccanismo comune ----------

    /// <summary>
    /// Una scrittura = una transazione: confermata solo se l'esito e' <see cref="CalendarWriteStatus.Done"/>, altrimenti annullata. Il blocco consultivo per utente
    /// si prende PRIMA di leggere la voce: conteggio e inserimento non si separano, e le scritture non si intrecciano con il ricalcolo del matching del consumatore.
    /// </summary>
    private async Task<CalendarWriteResult> InTransactionAsync(Guid userId, Func<Task<CalendarWriteResult>> work, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await TrainingPlanLocks.CalendarAsync(db, userId, ct);
        var result = await work();
        if (result.Status == CalendarWriteStatus.Done)
        {
            await transaction.CommitAsync(ct);
        }

        return result;
    }

    /// <summary>
    /// Aggiunge una nuova voce (creazione e copia) sotto il blocco per utente gia' preso da <see cref="InTransactionAsync"/>: conteggio e inserimento non si
    /// separano, due richieste insieme non superano il tetto. Chiamato DENTRO la transazione.
    /// </summary>
    private async Task<CalendarWriteResult> AddEntryAsync(
        Guid userId, DateOnly day, string title, string sport, WorkoutDocument document, string documentJson, CancellationToken ct)
    {
        if (await db.CalendarEntries.ForUser(userId).CountAsync(ct) >= MaxEntriesPerUser)
        {
            return CalendarWriteResult.Of(CalendarWriteStatus.LimitExceeded);
        }

        var now = Now();
        var entry = new CalendarEntry
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Day = day,
            Sport = sport,
            Title = title,
            Document = documentJson,
            SchemaVersion = document.SchemaVersion,
            EditedByUser = false,
            Version = 1,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.CalendarEntries.Add(entry);
        await SaveAsync([new CalendarChange(CalendarChangeKind.Created, entry, null, null)], ct);
        return new CalendarWriteResult(CalendarWriteStatus.Done, entry, document);
    }

    /// <summary>Imposta <c>updated_at</c> e la versione attesa come valore originale (l'UPDATE la confronta); anche con contenuto identico la versione sale.</summary>
    private void MarkModified(CalendarEntry entry, int expectedVersion)
    {
        entry.UpdatedAt = Now();
        var tracked = db.Entry(entry);
        tracked.Property(e => e.Version).OriginalValue = expectedVersion;
        tracked.Property(e => e.UpdatedAt).IsModified = true;
    }

    private async Task<CalendarWriteResult> SaveModifiedAsync(CalendarEntry entry, CalendarChange change, WorkoutDocument document, CancellationToken ct)
    {
        try
        {
            await SaveAsync([change], ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return CalendarWriteResult.Of(CalendarWriteStatus.Conflict);   // una modifica concorrente ha vinto la corsa
        }

        return new CalendarWriteResult(CalendarWriteStatus.Done, entry, document);
    }

    /// <summary>Salva le modifiche, ricalcola il matching e salva quelle che il ricalcolo ha lasciato (nessuna scrittura se non ce ne sono).</summary>
    private async Task SaveAsync(IReadOnlyList<CalendarChange> changes, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        await OnEntriesChangedAsync(changes, ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Chiamato per ogni scrittura nella transazione in corso, DOPO che le modifiche sono scritte e PRIMA del commit: <see cref="MatchingService"/> ricalcola gli
    /// abbinamenti per i giorni toccati (nuovi e, se cambiano, vecchi: <see cref="CalendarChange.PreviousDay"/>; lo sport vecchio e' coperto perche' le coppie si
    /// rivalutano per giorno e non per sport) con la semantica di <c>OnEntryChanged</c> del Core.
    /// </summary>
    private Task OnEntriesChangedAsync(IReadOnlyList<CalendarChange> changes, CancellationToken ct) => matching.OnEntriesChangedAsync(changes, ct);
}
