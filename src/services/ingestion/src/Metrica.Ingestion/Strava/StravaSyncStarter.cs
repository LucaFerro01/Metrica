using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Metrica.Ingestion.Jobs;

namespace Metrica.Ingestion.Strava;

/// <summary>Esito di <see cref="StravaSyncStarter.StartAsync"/>.</summary>
public enum SyncStartOutcome
{
    /// <summary>Nuova sincronizzazione avviata (stato azzerato, prima pagina in coda).</summary>
    Started,

    /// <summary>Ce n'e' gia' una in corso: non se ne crea un'altra.</summary>
    AlreadyRunning,

    /// <summary>Lo stato dell'utente e' <c>revoked</c> e il chiamante non ammette di ripartire da li'.</summary>
    Revoked,
}

/// <summary>Esito di un avvio: <paramref name="SyncId"/> e' valorizzato solo per <see cref="SyncStartOutcome.Started"/>.</summary>
public sealed record SyncStartResult(SyncStartOutcome Outcome, Guid? SyncId);

/// <summary>
/// Avvio di una sincronizzazione (T10, REQ-011, REQ-014, DEC-018), funzione condivisa con T11 (collegamento): sotto il lock di riga di
/// <c>strava_sync_state</c> crea o azzera lo stato dell'utente con un nuovo <c>sync_id</c> e la finestra (adesso meno <c>Sync:HistoryMonths</c> mesi,
/// con <c>window_end</c> = adesso fisso per tutta la paginazione) e accoda la prima <c>backfill_page</c>. Un avvio mentre lo stato e' <c>running</c> non
/// fa nulla (nemmeno con avvii concorrenti: il secondo aspetta il lock e trova <c>running</c>).
/// </summary>
/// <remarks>
/// Se il chiamante ha una transazione aperta sul contesto (T11: consumatore con inbox) l'avvio ne fa parte e il commit e' suo; altrimenti usa una
/// transazione propria. I lavori <c>queued</c>/<c>running</c> di una sincronizzazione precedente dell'utente (con <c>sync_id</c>) sono annullati, cosi'
/// non occupano le chiavi di deduplica del nuovo recupero; quelli del webhook no. L'ordine dei lock e' quello del vincolo di T09: PRIMA lo stato,
/// poi <c>sync_jobs</c>.
/// </remarks>
public sealed class StravaSyncStarter(IngestionDbContext db, SyncJobQueue queue, TimeProvider clock, IOptions<SyncOptions> options)
{
    /// <param name="userId">Utente.</param>
    /// <param name="allowRevoked">Se falso, uno stato <c>revoked</c> non si riavvia (<c>POST /strava/sync</c>); T11 lo ammette per un nuovo collegamento.</param>
    /// <param name="connectionEventAt">Se presente e piu' recente, diventa <c>last_connection_event_at</c> (evento di collegamento applicato, DEC-018).</param>
    /// <param name="cancellationToken">Annullamento.</param>
    public async Task<SyncStartResult> StartAsync(
        Guid userId, bool allowRevoked = false, DateTimeOffset? connectionEventAt = null, CancellationToken cancellationToken = default)
    {
        var own = db.Database.CurrentTransaction is null;
        await using var transaction = own ? await db.Database.BeginTransactionAsync(cancellationToken) : null;

        var now = clock.GetUtcNow();
        var state = await ActivityJobSupport.LockSyncStateAsync(db, userId, now, cancellationToken);
        SyncStartResult result;
        if (state.Status == StravaSyncStatus.Running)
        {
            result = new SyncStartResult(SyncStartOutcome.AlreadyRunning, null);
        }
        else if (state.Status == StravaSyncStatus.Revoked && !allowRevoked)
        {
            result = new SyncStartResult(SyncStartOutcome.Revoked, null);
        }
        else
        {
            var syncId = Guid.NewGuid();
            var windowStart = now.AddMonths(-options.Value.HistoryMonths);
            var lastEvent = connectionEventAt is { } at && at > state.LastConnectionEventAt ? at : state.LastConnectionEventAt;

            await queue.CancelSyncJobsForUserAsync(userId, cancellationToken);
            await db.StravaSyncStates.Where(s => s.UserId == userId).ExecuteUpdateAsync(
                s => s.SetProperty(x => x.SyncId, (Guid?)syncId)
                    .SetProperty(x => x.Status, StravaSyncStatus.Running)
                    .SetProperty(x => x.ErrorCode, (string?)null)
                    .SetProperty(x => x.WindowStart, windowStart)
                    .SetProperty(x => x.WindowEnd, now)
                    .SetProperty(x => x.NextPage, 1)
                    .SetProperty(x => x.FoundCount, 0)
                    .SetProperty(x => x.ImportedCount, 0)
                    .SetProperty(x => x.FailedCount, 0)
                    .SetProperty(x => x.LastConnectionEventAt, lastEvent)
                    .SetProperty(x => x.UpdatedAt, now),
                cancellationToken);
            await queue.EnqueueAsync(StravaBackfillJobs.Page(userId, syncId, 1), cancellationToken);
            result = new SyncStartResult(SyncStartOutcome.Started, syncId);
        }

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);   // anche senza avvio: conserva la riga creata dal lock
        }

        return result;
    }
}
