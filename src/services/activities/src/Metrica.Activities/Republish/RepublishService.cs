using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Metrica.Activities;

/// <summary>
/// Servizio in background della ripubblicazione dello storico (REQ-004; DEC-005). Spento di default (<c>Republish:Enabled</c>): se spento
/// termina subito senza toccare il database. Se acceso esegue i lotti di <see cref="RepublishRunner"/> (uno scope per lotto) fino alla fine
/// del giro e si ferma da solo; un guasto transitorio (database non raggiungibile) si riprova dopo qualche secondo, dal cursore salvato.
/// </summary>
public sealed class RepublishService(
    IServiceScopeFactory scopes, IOptions<RepublishOptions> options, ILogger<RepublishService> logger) : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.Enabled)
        {
            return;
        }

        await Task.Yield();   // l'avvio dell'host non attende il lavoro
        logger.LogInformation("Ripubblicazione dello storico, giro {Round}: avviata.", settings.Round);
        long published = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var result = await scope.ServiceProvider.GetRequiredService<RepublishRunner>().RunBatchAsync(stoppingToken);
                published += result.Published;
                if (result.Completed)
                {
                    logger.LogInformation(
                        "Ripubblicazione dello storico, giro {Round}: conclusa ({Published} eventi in questa esecuzione).", settings.Round, published);
                    return;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Mai il messaggio: potrebbe contenere valori. Il lotto non confermato non lascia nulla: si riprende dal cursore salvato.
                logger.LogError(
                    "Ripubblicazione dello storico: lotto non riuscito ({ErrorType}), nuovo tentativo tra {Seconds} s.",
                    ex.GetType().Name, RetryDelay.TotalSeconds);
                try
                {
                    await Task.Delay(RetryDelay, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }
}
