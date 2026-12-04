using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Metrica.Contracts;
using Metrica.Ingestion.Jobs;
using Metrica.Messaging;

namespace Metrica.Ingestion.Strava;

/// <summary>Verifiche e scritture comuni ai lavori di importazione (lock di riga, controlli di stato, pubblicazione della cancellazione).</summary>
internal static class ActivityJobSupport
{
    /// <summary>
    /// Controllo SENZA lock, prima di chiamare Strava, per non sprecare richieste: utente revocato o sincronizzazione diversa da quella del
    /// lavoro. Il controllo che vale e' quello sotto lock (<see cref="LockSyncStateAsync"/>).
    /// </summary>
    public static async Task<JobResult?> PreCheckAsync(IngestionDbContext db, SyncJob job, Guid userId, CancellationToken cancellationToken)
    {
        var state = await db.StravaSyncStates.AsNoTracking()
            .Where(s => s.UserId == userId)
            .Select(s => new { s.Status, s.SyncId })
            .SingleOrDefaultAsync(cancellationToken);
        return Verdict(state?.Status, state?.SyncId, job, hasRow: state is not null);
    }

    /// <summary>
    /// Lock di riga (<c>SELECT ... FOR UPDATE</c>) su <c>strava_sync_state</c> dell'utente, da chiamare DENTRO la transazione che scrive l'outbox
    /// (DEC-018). Se la riga manca la crea <c>not_started</c> (il webhook di un utente mai sincronizzato e' ammesso) con
    /// <c>last_connection_event_at</c> all'epoca Unix, cosi' nessun <c>ConnectionLinked</c> successivo viene scartato come «vecchio».
    /// </summary>
    public static async Task<StravaSyncState> LockSyncStateAsync(IngestionDbContext db, Guid userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO ingestion.strava_sync_state
                (user_id, status, window_start, window_end, next_page, found_count, imported_count, failed_count, last_connection_event_at, updated_at)
            VALUES ({userId}, {StravaSyncStatus.NotStarted}, {now}, {now}, 1, 0, 0, 0, {DateTimeOffset.UnixEpoch}, {now})
            ON CONFLICT (user_id) DO NOTHING
            """,
            cancellationToken);

        var rows = await db.StravaSyncStates
            .FromSqlInterpolated($"SELECT * FROM ingestion.strava_sync_state WHERE user_id = {userId} FOR UPDATE")
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        return rows.Single();
    }

    /// <summary>
    /// Esito di un lavoro che non deve scrivere, dato lo stato dell'utente: <c>Cancelled</c> se revocato; <c>Succeeded/skipped</c> se il lavoro porta un
    /// <c>sync_id</c> diverso da quello corrente (revoca e ricollegamento a cavallo); <c>null</c> se puo' proseguire.
    /// </summary>
    public static JobResult? Verdict(string? status, Guid? currentSyncId, SyncJob job, bool hasRow = true)
    {
        if (status == StravaSyncStatus.Revoked)
        {
            return JobResult.Cancelled();
        }

        if (job.SyncId is { } jobSync && (!hasRow || jobSync != currentSyncId))
        {
            return JobResult.Succeeded(JobDetails.Skipped);
        }

        return null;
    }

    /// <summary>
    /// Il collegamento dell'utente non e' piu' utilizzabile (o manca il permesso): porta lo stato a <c>error</c> con <paramref name="errorCode"/> e
    /// annulla gli ALTRI lavori dell'utente tranne <c>activity_delete</c> (quello in corso lo chiude il chiamante con <c>Cancelled</c>). Lock di riga su <c>strava_sync_state</c> PRIMA
    /// di toccare <c>sync_jobs</c> (come la revoca di T11). Vale solo se lo stato non e' <c>revoked</c> e, per un lavoro di sincronizzazione, se quella
    /// sincronizzazione e' ancora la corrente e in corso; un lavoro del webhook (senza <c>sync_id</c>) porta a <c>error</c> anche uno stato
    /// <c>completed</c> o <c>not_started</c>, ma non uno <c>running</c>, cosi' l'utente vede che deve ricollegare Strava. Si unisce alla transazione del chiamante se ce n'e' una aperta.
    /// </summary>
    public static async Task FailSyncAsync(
        IngestionDbContext db, SyncJob job, Guid userId, string errorCode, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var own = db.Database.CurrentTransaction is null;
        await using var transaction = own ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        var state = await LockSyncStateAsync(db, userId, now, cancellationToken);
        // Il lavoro deve essere ancora il nostro (non annullato); un lavoro del webhook (senza sync_id) non tocca una sincronizzazione in corso
        // (potrebbe essere piu' recente del lavoro: i suoi lavori incontreranno da soli il problema).
        var applies = await StillRunningAsync(db, job, cancellationToken)
            && state.Status != StravaSyncStatus.Revoked
            && (job.SyncId is null
                ? state.Status != StravaSyncStatus.Running
                : state.Status == StravaSyncStatus.Running && state.SyncId == job.SyncId);
        if (applies)
        {
            await db.StravaSyncStates.Where(s => s.UserId == userId).ExecuteUpdateAsync(
                s => s.SetProperty(x => x.Status, StravaSyncStatus.Error)
                    .SetProperty(x => x.ErrorCode, errorCode)
                    .SetProperty(x => x.UpdatedAt, now),
                cancellationToken);
            await db.SyncJobs
                .Where(j => j.UserId == userId && j.Id != job.Id && (j.State == SyncJobStates.Queued || j.State == SyncJobStates.Running)
                    && j.Kind != StravaImportJobs.ActivityDeleteKind)   // le cancellazioni non usano il token: non si perdono
                .ExecuteUpdateAsync(
                    s => s.SetProperty(x => x.State, SyncJobStates.Cancelled).SetProperty(x => x.LockedUntil, (DateTimeOffset?)null),
                    cancellationToken);
        }

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }
    }

    /// <summary>Il lavoro e' ancora in corso con QUESTO tentativo (non annullato, ne' ripreso da un altro worker): letto dopo il lock, nella transazione.</summary>
    public static Task<bool> StillRunningAsync(IngestionDbContext db, SyncJob job, CancellationToken cancellationToken) =>
        db.SyncJobs.AsNoTracking().AnyAsync(j => j.Id == job.Id && j.State == SyncJobStates.Running && j.Attempts == job.Attempts, cancellationToken);

    /// <summary>
    /// Pubblica <c>ActivityDeleted</c> (id <c>EnvelopeIds.ForDeletion</c>, <c>AddIfAbsent</c>) e cancella la riga di <c>strava_activity_state</c>, nella
    /// stessa transazione e sotto il lock dello stato dell'utente. Con <paramref name="requireState"/> (404 del dettaglio) non pubblica se l'attivita'
    /// non e' mai stata pubblicata da qui (o e' gia' stata cancellata). Idempotente.
    /// </summary>
    public static async Task<JobResult> PublishDeletionAsync(
        IngestionDbContext db,
        IOutbox outbox,
        SyncJob job,
        Guid userId,
        long activityId,
        DateTimeOffset occurredAt,
        bool requireState,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var sync = await LockSyncStateAsync(db, userId, clock.GetUtcNow(), cancellationToken);
        if (!await StillRunningAsync(db, job, cancellationToken))
        {
            return JobResult.Cancelled();
        }

        if (Verdict(sync.Status, sync.SyncId, job) is { } verdict)
        {
            return verdict;
        }

        var externalId = activityId.ToString(CultureInfo.InvariantCulture);
        var state = await db.StravaActivityStates.SingleOrDefaultAsync(s => s.UserId == userId && s.ExternalId == externalId, cancellationToken);
        if (requireState && state is null)
        {
            await transaction.CommitAsync(cancellationToken);   // conserva la riga di stato creata dal lock
            return JobResult.Succeeded(JobDetails.Skipped);
        }

        var envelope = new EventEnvelope<ActivityDeleted>(
            EnvelopeIds.ForDeletion(userId, ActivityMapper.Source, externalId, occurredAt),
            EventNames.ActivityDeleted,
            Version: 1,
            occurredAt,
            userId,
            job.Id,
            new ActivityDeleted(ActivityMapper.Source, externalId));
        var added = await outbox.AddIfAbsentAsync(db, EventNames.ActivityDeletedSubject, envelope, cancellationToken);
        if (state is not null)
        {
            db.StravaActivityStates.Remove(state);
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return JobResult.Succeeded(added ? JobDetails.Published : JobDetails.Skipped);
    }
}
