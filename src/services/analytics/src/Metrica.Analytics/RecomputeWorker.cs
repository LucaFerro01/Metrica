using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Metrica.Analytics;

/// <summary>
/// Servizio in background del ricalcolo (REQ-021, REQ-022; DEC-010). Se <c>Recompute:Enabled</c> e' falso termina subito senza toccare il
/// database. Altrimenti, in ciclo: manutenzione periodica (lavori per la versione dell'algoritmo, pulizia), presa di un lavoro in lease e
/// un lotto per volta (<see cref="RecomputeProcessor"/>); senza lavoro attende <see cref="RecomputeOptions.PollSeconds"/>.
/// </summary>
/// <remarks>
/// <para><b>Arresto ordinato.</b> All'annullamento (arresto dell'host) il lotto in corso si ferma, la transazione dell'attivita' si annulla, il lavoro
/// torna <c>queued</c> con cursore e avanzamento confermati e il servizio termina: alla ripartenza il lavoro riprende dal cursore. Se il
/// processo cade senza arresto ordinato il lavoro resta <c>running</c> e riparte alla scadenza del lease (<see cref="RecomputeOptions.LeaseSeconds"/>).</para>
/// <para><b>Guasti.</b> Un guasto dell'infrastruttura (database non raggiungibile, stallo...) rilascia il lavoro e riprova dopo qualche secondo (il
/// lavoro rilasciato passa dietro gli altri nell'ordine di presa); se lo stesso guasto si ripete sulla stessa attivita' per
/// <see cref="RecomputeInfrastructureFailures.Threshold"/> volte di fila, il processore la tratta come non riuscita e il lavoro prosegue. La
/// manutenzione ha un ciclo di errori proprio e non ferma i lavori. Nei log solo codici, conteggi e il TIPO dell'eccezione: mai valori,
/// identificativi di utente o di lavoro (dati sulla salute: REQ-009, REQ-026). La pianificazione usa l'orologio di sistema monotono, non il
/// <see cref="TimeProvider"/> (che nei test e' fermo), cosi' il ciclo non dipende da un orologio controllato.</para>
/// </remarks>
internal sealed class RecomputeWorker(
    IServiceScopeFactory scopes, IOptions<RecomputeOptions> options, RecomputeWorkerPacing pacing, ILogger<RecomputeWorker> logger) : BackgroundService
{
    private TimeSpan ErrorDelay => pacing.ErrorDelay;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.Enabled)
        {
            return;
        }

        await Task.Yield();   // l'avvio dell'host non attende il lavoro
        logger.LogInformation("Ricalcolo in background: avviato.");
        var maintenanceTicks = (long)(TimeSpan.FromSeconds(settings.MaintenanceSeconds).TotalSeconds * Stopwatch.Frequency);
        var nextMaintenance = Stopwatch.GetTimestamp();
        LeasedJob? job = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                if (Stopwatch.GetTimestamp() >= nextMaintenance)
                {
                    await RunMaintenanceAsync(scope.ServiceProvider, stoppingToken);
                    nextMaintenance = Stopwatch.GetTimestamp() + maintenanceTicks;
                }

                var processor = scope.ServiceProvider.GetRequiredService<RecomputeProcessor>();
                job ??= await processor.ClaimAsync(stoppingToken);
                if (job is null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(settings.PollSeconds), stoppingToken);
                    continue;
                }

                var batch = await processor.RunBatchAsync(job, stoppingToken);
                if (batch.Outcome != BatchOutcome.Continue)
                {
                    logger.LogInformation(
                        "Ricalcolo: lavoro {Outcome} ({Processed} attivita' in totale, {Failed} non riuscite).", batch.Outcome, job.Processed, job.Failed);
                    job = null;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;   // il lotto in corso ha gia' rilasciato il lavoro
            }
            catch (Exception exception)
            {
                logger.LogError(
                    "Ricalcolo: ciclo non riuscito ({ErrorType}, causa {RootCauseType}), nuovo tentativo tra {Seconds} s.",
                    exception.GetType().Name, exception.GetBaseException().GetType().Name, ErrorDelay.TotalSeconds);
                if (job is not null)
                {
                    using var scope = scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<RecomputeProcessor>().ReleaseAsync(job);
                    job = null;
                }

                try
                {
                    await Task.Delay(ErrorDelay, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task RunMaintenanceAsync(IServiceProvider services, CancellationToken ct)
    {
        try
        {
            var result = await services.GetRequiredService<RecomputeMaintenance>().RunAsync(ct);
            if (result.VersionJobs > 0 || result.PurgedJobs > 0)
            {
                logger.LogInformation(
                    "Ricalcolo: manutenzione ({VersionJobs} lavori per la versione, {PurgedJobs} completati rimossi).", result.VersionJobs, result.PurgedJobs);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError("Ricalcolo: manutenzione non riuscita ({ErrorType}, causa {RootCauseType}).",
                exception.GetType().Name, exception.GetBaseException().GetType().Name);
        }
    }
}

/// <summary>Pausa dopo un guasto dell'infrastruttura (sostituibile nei test).</summary>
internal sealed class RecomputeWorkerPacing
{
    public TimeSpan ErrorDelay { get; init; } = TimeSpan.FromSeconds(5);
}
