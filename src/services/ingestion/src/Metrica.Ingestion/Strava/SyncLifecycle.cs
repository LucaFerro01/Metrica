using Microsoft.EntityFrameworkCore;
using Metrica.Ingestion.Jobs;

namespace Metrica.Ingestion.Strava;

/// <summary>
/// Hook di fine lavoro della sincronizzazione (T10, DEC-018): aggiorna <c>imported_count</c> e <c>failed_count</c> e porta lo stato a
/// <c>completed</c>. Agisce solo per un lavoro con utente e <c>sync_id</c> (quelli del webhook non entrano nei conteggi) e solo se lo stato e'
/// <c>running</c> con LO STESSO <c>sync_id</c> (una sincronizzazione vecchia, revocata o in errore non si tocca).
/// </summary>
/// <remarks>
/// <para><b>Ordine dei lock.</b> <see cref="BeforeFinishAsync"/> prende il lock di riga di <c>strava_sync_state</c> all'inizio della transazione del
/// worker, PRIMA che la chiusura tocchi <c>sync_jobs</c>: come revoca e risincronizzazione (stato, poi lavori). Se lo prendesse l'hook, dopo la
/// chiusura, un lavoro con il proprio record gia' aggiornato e una revoca in corso (che ha lo stato e aspetta il record del lavoro) darebbero un deadlock.</para>
/// <para><b>Conteggi.</b> <c>imported_count</c> sale per un <c>activity_fetch</c> chiuso <c>Succeeded(published)</c>; <c>failed_count</c> per ogni lavoro
/// chiuso <c>FailedPermanently</c>. <b>Completamento.</b> Dopo ogni chiusura si controlla, ESCLUDENDO il lavoro corrente, se restano lavori della
/// sincronizzazione <c>queued</c> o <c>running</c> (<c>backfill_page</c> compreso, quindi mai tra una pagina e l'altra): se nessuno, <c>completed</c> con
/// <c>last_synced_at</c>. Un lavoro <c>failed</c> non impedisce il completamento. Un <c>backfill_page</c> chiuso <c>FailedPermanently</c> porta lo
/// stato a <c>error</c> con codice <c>backfill-failed</c> (<c>failed_count</c> + 1, altri lavori della sincronizzazione annullati); uno chiuso
/// <c>Cancelled</c> non completa mai la sincronizzazione.</para>
/// </remarks>
internal sealed class SyncLifecycle(IngestionDbContext db, TimeProvider clock) : IJobLifecycle
{
    public async Task BeforeFinishAsync(SyncJob job, CancellationToken cancellationToken)
    {
        if (job.UserId is { } userId && job.SyncId is not null)
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM ingestion.strava_sync_state WHERE user_id = {userId} FOR UPDATE",
                cancellationToken);
        }
    }

    public async Task OnFinishedAsync(SyncJob job, JobFinish finish, CancellationToken cancellationToken)
    {
        if (job.UserId is not { } userId || job.SyncId is not { } syncId)
        {
            return;
        }

        var state = await db.StravaSyncStates.AsNoTracking()
            .Where(s => s.UserId == userId)
            .Select(s => new { s.Status, s.SyncId })
            .SingleOrDefaultAsync(cancellationToken);
        if (state is null || state.Status != StravaSyncStatus.Running || state.SyncId != syncId)
        {
            return;
        }

        if (job.Kind == StravaBackfillJobs.BackfillPageKind)
        {
            if (finish is JobFinish.FailedPermanently)
            {
                // Una pagina persa per sempre: la cronologia resterebbe incompleta. Errore, non `completed`; gli altri lavori della sincronizzazione si fermano.
                var failedAt = clock.GetUtcNow();
                await db.SyncJobs
                    .Where(j => j.SyncId == syncId && j.Id != job.Id && (j.State == SyncJobStates.Queued || j.State == SyncJobStates.Running))
                    .ExecuteUpdateAsync(
                        s => s.SetProperty(x => x.State, SyncJobStates.Cancelled).SetProperty(x => x.LockedUntil, (DateTimeOffset?)null),
                        cancellationToken);
                await db.StravaSyncStates.Where(s => s.UserId == userId).ExecuteUpdateAsync(
                    s => s.SetProperty(x => x.Status, StravaSyncStatus.Error)
                        .SetProperty(x => x.ErrorCode, StravaSyncErrors.BackfillFailed)
                        .SetProperty(x => x.FailedCount, x => x.FailedCount + 1)
                        .SetProperty(x => x.UpdatedAt, failedAt),
                    cancellationToken);
                return;
            }

            if (finish is JobFinish.Cancelled)
            {
                return;   // una pagina annullata puo' lasciare la paginazione a meta': mai `completed` da qui
            }
        }

        var imported = job.Kind == StravaImportJobs.ActivityFetchKind && finish is JobFinish.Succeeded { Detail: JobDetails.Published } ? 1 : 0;
        var failed = finish is JobFinish.FailedPermanently ? 1 : 0;
        var othersLeft = await db.SyncJobs.AsNoTracking().AnyAsync(
            j => j.SyncId == syncId && j.Id != job.Id && (j.State == SyncJobStates.Queued || j.State == SyncJobStates.Running),
            cancellationToken);
        var now = clock.GetUtcNow();

        var query = db.StravaSyncStates.Where(s => s.UserId == userId);
        if (othersLeft)
        {
            if (imported + failed > 0)
            {
                await query.ExecuteUpdateAsync(
                    s => s.SetProperty(x => x.ImportedCount, x => x.ImportedCount + imported)
                        .SetProperty(x => x.FailedCount, x => x.FailedCount + failed)
                        .SetProperty(x => x.UpdatedAt, now),
                    cancellationToken);
            }

            return;
        }

        await query.ExecuteUpdateAsync(
            s => s.SetProperty(x => x.ImportedCount, x => x.ImportedCount + imported)
                .SetProperty(x => x.FailedCount, x => x.FailedCount + failed)
                .SetProperty(x => x.Status, StravaSyncStatus.Completed)
                .SetProperty(x => x.ErrorCode, (string?)null)
                .SetProperty(x => x.LastSyncedAt, (DateTimeOffset?)now)
                .SetProperty(x => x.UpdatedAt, now),
            cancellationToken);
    }
}
