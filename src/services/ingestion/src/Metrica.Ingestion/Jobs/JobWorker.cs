using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Metrica.Ingestion.Jobs;

/// <summary>
/// Consuma la coda dei lavori (DEC-006): concorrenza 1, un <see cref="ISyncJobHandler"/> per tipo di lavoro, lease rinnovato finche'
/// il gestore lavora, arresto pulito. Con <c>Sync:Enabled</c> falso (predefinito) non preleva nulla.
/// </summary>
/// <remarks>
/// Nei log compaiono solo l'id del lavoro, il tipo, il numero del tentativo e il TIPO di un'eccezione: mai il payload, l'utente, il
/// messaggio di un'eccezione (potrebbe contenere URL o token).
/// </remarks>
public sealed class JobWorker(
    IServiceScopeFactory scopes,
    IOptions<SyncOptions> options,
    TimeProvider clock,
    ILogger<JobWorker> logger) : BackgroundService
{
    /// <summary>Preleva e gestisce al massimo un lavoro; <c>false</c> se la coda e' vuota (o nulla e' ancora pronto).</summary>
    public async Task<bool> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        SyncJob? job;
        await using (var scope = scopes.CreateAsyncScope())
        {
            job = await scope.ServiceProvider.GetRequiredService<SyncJobQueue>().LeaseAsync(cancellationToken);
        }

        if (job is null)
        {
            return false;
        }

        logger.LogDebug("Lavoro {JobId} ({Kind}) preso, tentativo {Attempt}.", job.Id, job.Kind, job.Attempts);
        await ProcessAsync(job, cancellationToken);
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            logger.LogDebug("Sincronizzazione disattivata (Sync:Enabled): il worker non parte.");
            return;
        }

        var pause = TimeSpan.FromMilliseconds(options.Value.PollIntervalMs);
        while (!stoppingToken.IsCancellationRequested)
        {
            var worked = false;
            try
            {
                worked = await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Guasto del database o simili: si riprova al prossimo giro, senza far cadere l'host.
                logger.LogError("Ciclo del worker non riuscito: {ErrorType}.", ex.GetType().Name);
            }

            if (!worked)
            {
                try
                {
                    await Task.Delay(pause, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private enum Step
    {
        /// <summary>Operazione riuscita senza chiusura definitiva (tentativo fallito con backoff, pausa): nessun hook.</summary>
        Done,

        /// <summary>Chiusura definitiva: si notifica l'hook con il <see cref="JobFinish"/> indicato.</summary>
        Closed,

        /// <summary>Il lavoro non e' piu' del worker (annullato o lease perso): nulla da fare.</summary>
        Lost,
    }

    private async Task ProcessAsync(SyncJob job, CancellationToken cancellationToken)
    {
        if (job.Attempts > options.Value.MaxAttempts)
        {
            // Un lease scaduto ripetutamente (processo caduto durante il lavoro) ha consumato tutti i tentativi.
            await FinishAsync(job, async q => await q.FailPermanentlyAsync(job, "attempts-exhausted")
                ? (Step.Closed, new JobFinish.FailedPermanently())
                : (Step.Lost, null));
            return;
        }

        using var renewal = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var renewing = RenewLoopAsync(job, renewal.Token);

        JobResult? result = null;
        Exception? error = null;
        var unknownKind = false;
        var stopping = false;
        try
        {
            await using var handlerScope = scopes.CreateAsyncScope();
            var handler = handlerScope.ServiceProvider.GetServices<ISyncJobHandler>().FirstOrDefault(h => h.Kind == job.Kind);
            if (handler is null)
            {
                unknownKind = true;
            }
            else
            {
                result = await handler.HandleAsync(job, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            stopping = true;
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            // Il rinnovo si ferma PRIMA di rinviare, chiudere o far fallire il lavoro: un rinnovo in ritardo non deve estendere il
            // lease di un lavoro gia' rinviato (e non e' piu' del worker).
            await renewal.CancelAsync();
            await renewing;
        }

        if (unknownKind)
        {
            logger.LogError("Lavoro {JobId}: nessun gestore per il tipo {Kind}.", job.Id, job.Kind);
            await FinishAsync(job, async q => await q.FailPermanentlyAsync(job, "unknown-kind")
                ? (Step.Closed, new JobFinish.FailedPermanently())
                : (Step.Lost, null));
        }
        else if (stopping)
        {
            // Arresto: il lavoro torna subito disponibile senza consumare il tentativo.
            await FinishAsync(job, async q => FromRequeue(await q.DeferAsync(job, clock.GetUtcNow())));
        }
        else if (error is StravaRateLimitedException limited)
        {
            // Mai prima di un ritardo minimo: un reset gia' passato (o un Retry-After 0) non deve dar luogo a un ciclo stretto.
            var until = Max(limited.ResetAt, clock.GetUtcNow().AddMilliseconds(options.Value.PollIntervalMs));
            logger.LogInformation("Lavoro {JobId}: limite di richieste di Strava, riprende al reset.", job.Id);
            await FinishAsync(job, async q => FromRequeue(await q.DeferAsync(job, until)));
        }
        else if (error is not null)
        {
            var code = error.GetType().Name;   // solo il tipo: il messaggio potrebbe contenere URL, token o dati
            logger.LogWarning("Lavoro {JobId} ({Kind}): tentativo {Attempt} non riuscito ({ErrorType}).", job.Id, job.Kind, job.Attempts, code);
            await FinishAsync(job, async q => await q.FailAsync(job, code) switch
            {
                JobFailResult.WillRetry => (Step.Done, null),
                JobFailResult.FailedPermanently => (Step.Closed, new JobFinish.FailedPermanently()),
                JobFailResult.Superseded => (Step.Closed, new JobFinish.Cancelled()),
                _ => (Step.Lost, null),
            });
        }
        else if (result!.Outcome == JobOutcome.Cancelled)
        {
            await FinishAsync(job, async q => await q.CancelClaimedAsync(job) ? (Step.Closed, new JobFinish.Cancelled()) : (Step.Lost, null));
        }
        else
        {
            await FinishAsync(job, async q => await q.CompleteAsync(job) ? (Step.Closed, new JobFinish.Succeeded(result.Detail)) : (Step.Lost, null));
        }
    }

    private static (Step, JobFinish?) FromRequeue(JobRequeueResult result) => result switch
    {
        JobRequeueResult.Requeued => (Step.Done, null),
        JobRequeueResult.Superseded => (Step.Closed, new JobFinish.Cancelled()),
        _ => (Step.Lost, null),
    };

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a >= b ? a : b;

    /// <summary>
    /// Ogni cambio di stato del lavoro avviene in una transazione insieme all'hook <see cref="IJobLifecycle"/>, che si chiama solo se
    /// l'operazione e' una chiusura definitiva (anche <c>cancelled/superseded</c> da rinvio o fallimento). Se il lavoro non e' piu' del
    /// worker (lease perso, annullato) o l'hook lancia, la transazione si annulla: un lavoro in corso con il lease scaduto verra'
    /// ripreso. Nessun token di annullamento: l'arresto non deve lasciare a meta' un lavoro gia' finito.
    /// </summary>
    private async Task FinishAsync(SyncJob job, Func<SyncJobQueue, Task<(Step Step, JobFinish? Finish)>> operation)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IngestionDbContext>();
        var queue = scope.ServiceProvider.GetRequiredService<SyncJobQueue>();
        var lifecycle = scope.ServiceProvider.GetRequiredService<IJobLifecycle>();

        await using var transaction = await context.Database.BeginTransactionAsync(CancellationToken.None);
        try
        {
            await lifecycle.BeforeFinishAsync(job, CancellationToken.None);   // lock dello stato PRIMA di toccare il lavoro (vedi IJobLifecycle)
            var (step, finish) = await operation(queue);
            if (step == Step.Lost)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                logger.LogInformation("Lavoro {JobId}: non piu' in corso (annullato o lease perso), nessuna modifica.", job.Id);
                return;
            }

            if (step == Step.Closed)
            {
                await lifecycle.OnFinishedAsync(job, finish!, CancellationToken.None);
                await context.SaveChangesAsync(CancellationToken.None);
            }

            await transaction.CommitAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError("Lavoro {JobId}: operazione annullata ({ErrorType}); riprendera' alla scadenza del lease.", job.Id, ex.GetType().Name);
            try
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }
            catch (Exception)
            {
                // La transazione cade comunque con la connessione.
            }
        }
    }

    /// <summary>Tiene vivo il lease mentre il gestore lavora (ogni terzo della durata).</summary>
    private async Task RenewLoopAsync(SyncJob job, CancellationToken cancellationToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1.0, options.Value.LeaseSeconds / 3.0));
        try
        {
            while (true)
            {
                await Task.Delay(interval, cancellationToken);
                await using var scope = scopes.CreateAsyncScope();
                if (!await scope.ServiceProvider.GetRequiredService<SyncJobQueue>().RenewAsync(job, cancellationToken))
                {
                    return;   // lavoro non piu' nostro (annullato o lease perso)
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Fine del lavoro o arresto.
        }
        catch (Exception ex)
        {
            logger.LogWarning("Lavoro {JobId}: rinnovo del lease non riuscito ({ErrorType}).", job.Id, ex.GetType().Name);
        }
    }
}
