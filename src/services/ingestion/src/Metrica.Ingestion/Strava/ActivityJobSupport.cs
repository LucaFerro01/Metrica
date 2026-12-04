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
