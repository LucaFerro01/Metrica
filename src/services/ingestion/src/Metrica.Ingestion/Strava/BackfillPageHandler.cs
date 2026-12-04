using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Metrica.Ingestion.Jobs;

namespace Metrica.Ingestion.Strava;

/// <summary>
/// Gestore del lavoro <c>backfill_page</c> (T10; REQ-011, REQ-012; DEC-013, DEC-018): chiede a Strava UNA pagina dell'elenco delle attivita' (dalla piu'
/// recente) con <c>before</c> = <c>window_end</c> fisso e <c>page</c> dal payload, accoda un <c>activity_fetch</c> (priorita' bassa, chiave
/// <c>activity:&lt;id&gt;</c>) per ogni attivita' con data nella finestra e, se la paginazione continua, la pagina successiva.
/// </summary>
/// <remarks>
/// <para><b>Fine della paginazione.</b> Pagina vuota, oppure una voce piu' vecchia di <c>window_start</c> (l'elenco e' dalla piu' recente: le pagine
/// dopo sono tutte fuori finestra). Non c'e' una colonna «paginazione finita»: e' finita quando non resta alcun <c>backfill_page</c> in coda o in
/// corso; l'hook (<see cref="SyncLifecycle"/>) dichiara <c>completed</c> solo quando non resta alcun lavoro della sincronizzazione, quindi mai tra
/// una pagina e l'altra (la pagina successiva e' accodata nella stessa transazione dell'avanzamento, prima che questo lavoro si chiuda).</para>
/// <para><b>Idempotenza.</b> La pagina e' nel payload: sotto il lock di riga di <c>strava_sync_state</c> il lavoro agisce solo se lo stato e'
/// <c>running</c> con lo stesso <c>sync_id</c> e <c>next_page</c> e' proprio quella pagina; altrimenti (ripreso dopo un riavvio, quando era gia'
/// stato confermato) esce <c>Succeeded/skipped</c> senza chiamare Strava. Avanzamento (<c>found_count</c>, <c>next_page</c>), lavori di importazione e
/// pagina successiva sono una sola transazione. Prende SOLO il lock di riga dello stato (come i gestori di T09).</para>
/// <para><b>Errori.</b> Prima dell'elenco chiede il token a <c>identity</c>: non collegato o da ricollegare → stato <c>error</c> con
/// <c>reauth-required</c>; senza <c>activity:read_all</c> nello scope (token separati da spazio o virgola) → <c>error</c> con <c>missing-scope</c>
/// (come un 403 sull'elenco); in entrambi i casi i lavori dell'utente sono annullati e questo esce <c>Cancelled</c>. I limiti di richieste
/// (<see cref="StravaRateLimitedException"/>) escono com'e' (il worker rinvia senza consumare il tentativo e non si salva alcun cambio di stato: la
/// pausa si calcola in lettura); ogni altro errore di Strava o di identity e' un tentativo fallito con backoff.</para>
/// <para><b>Privacy.</b> Nei log solo l'id del lavoro e testi fissi.</para>
/// </remarks>
public sealed class BackfillPageHandler(
    IngestionDbContext db,
    IStravaApiClient api,
    IIdentityTokenClient identity,
    SyncJobQueue queue,
    TimeProvider clock,
    IOptions<SyncOptions> options,
    ILogger<BackfillPageHandler> logger) : ISyncJobHandler
{
    public string Kind => StravaBackfillJobs.BackfillPageKind;

    public async Task<JobResult> HandleAsync(SyncJob job, CancellationToken cancellationToken)
    {
        var userId = job.UserId ?? throw new InvalidOperationException("Lavoro backfill_page senza utente.");
        var syncId = job.SyncId ?? throw new InvalidOperationException("Lavoro backfill_page senza sincronizzazione.");
        var page = StravaBackfillJobs.ReadPage(job);

        // Controllo senza lock, per non sprecare richieste: il controllo che vale e' quello sotto lock.
        var state = await db.StravaSyncStates.AsNoTracking().SingleOrDefaultAsync(s => s.UserId == userId, cancellationToken);
        if (Early(state?.Status, state?.SyncId, state?.NextPage, job, page, hasRow: state is not null) is { } early)
        {
            logger.LogDebug("Lavoro {JobId}: nulla da fare (sincronizzazione finita, superata o pagina gia' elaborata).", job.Id);
            return early;
        }

        IReadOnlyList<StravaActivitySummary> items;
        try
        {
            switch (await identity.GetStravaTokenAsync(userId, cancellationToken))
            {
                case IdentityTokenResult.NotLinked or IdentityTokenResult.ReauthRequired:
                    return await FailAsync(job, userId, StravaSyncErrors.ReauthRequired, cancellationToken);
                case IdentityTokenResult.Success success when !StravaSyncErrors.HasRequiredScope(success.Scope):
                    return await FailAsync(job, userId, StravaSyncErrors.MissingScope, cancellationToken);
            }

            items = await api.ListActivitiesAsync(userId, state!.WindowEnd, page, options.Value.PageSize, cancellationToken);
        }
        catch (StravaApiException ex) when (ex.Error is StravaApiError.NotLinked or StravaApiError.ReauthRequired)
        {
            return await FailAsync(job, userId, StravaSyncErrors.ReauthRequired, cancellationToken);
        }
        catch (StravaApiException ex) when (ex.Error == StravaApiError.Forbidden)
        {
            return await FailAsync(job, userId, StravaSyncErrors.MissingScope, cancellationToken);
        }
        catch (StravaApiException ex)
        {
            logger.LogDebug("Lavoro {JobId}: errore di Strava ({Reason}).", job.Id, ex.Error);
            throw;
        }
        catch (IdentityClientException ex)
        {
            logger.LogDebug("Lavoro {JobId}: errore di identity ({Reason}).", job.Id, ex.Failure);
            throw;
        }

        // L'elenco e' dalla piu' recente: una voce piu' vecchia della finestra chiude la paginazione. Una data illeggibile non esclude l'attivita'.
        var inWindow = items.Where(a => a.StartDate is null || a.StartDate >= state.WindowStart).ToList();
        var finished = items.Count == 0 || items.Any(a => a.StartDate is { } start && start < state.WindowStart);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var locked = await ActivityJobSupport.LockSyncStateAsync(db, userId, clock.GetUtcNow(), cancellationToken);
        if (!await ActivityJobSupport.StillRunningAsync(db, job, cancellationToken))
        {
            return JobResult.Cancelled();   // annullato (revoca, errore) o ripreso da un altro worker mentre scaricava
        }

        if (Early(locked.Status, locked.SyncId, locked.NextPage, job, page) is { } verdict)
        {
            return verdict;
        }

        foreach (var activity in inWindow)
        {
            await queue.EnqueueAsync(StravaImportJobs.Fetch(userId, activity.Id, syncId, SyncJobPriority.Low), cancellationToken);   // null = gia' in coda: va bene
        }

        if (!finished)
        {
            await queue.EnqueueAsync(StravaBackfillJobs.Page(userId, syncId, page + 1), cancellationToken);
        }

        var found = inWindow.Count;
        var now = clock.GetUtcNow();
        await db.StravaSyncStates.Where(s => s.UserId == userId).ExecuteUpdateAsync(
            s => s.SetProperty(x => x.FoundCount, x => x.FoundCount + found)
                .SetProperty(x => x.NextPage, page + 1)
                .SetProperty(x => x.UpdatedAt, now),
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        logger.LogDebug("Lavoro {JobId}: pagina elaborata, {Found} attivita' in finestra, paginazione {Finished}.", job.Id, found, finished ? "finita" : "in corso");
        return JobResult.Succeeded();
    }

    /// <summary>
    /// Esito di un lavoro che non deve scrivere: <c>Cancelled</c> se revocato; <c>Succeeded/skipped</c> se la sincronizzazione non e' piu' quella corrente
    /// o non e' in corso, o se la pagina e' gia' stata elaborata; <c>null</c> se puo' proseguire.
    /// </summary>
    private static JobResult? Early(string? status, Guid? currentSyncId, int? nextPage, SyncJob job, int page, bool hasRow = true)
    {
        if (ActivityJobSupport.Verdict(status, currentSyncId, job, hasRow) is { } verdict)
        {
            return verdict;
        }

        return status != StravaSyncStatus.Running || nextPage != page ? JobResult.Succeeded(JobDetails.Skipped) : null;
    }

    private async Task<JobResult> FailAsync(SyncJob job, Guid userId, string errorCode, CancellationToken cancellationToken)
    {
        logger.LogInformation("Lavoro {JobId}: sincronizzazione interrotta ({ErrorCode}), lavori dell'utente annullati.", job.Id, errorCode);
        await ActivityJobSupport.FailSyncAsync(db, job, userId, errorCode, clock.GetUtcNow(), cancellationToken);
        return JobResult.Cancelled();
    }
}
