using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Metrica.ServiceDefaults;

/// <summary>Sottocomandi dell'applicazione, per immagini senza shell né curl (DEC-015).</summary>
public static class ServiceCommands
{
    private const string HealthcheckCommand = "healthcheck";
    private const string MigrateCommand = "migrate";
    private const string UrlKey = "Kestrel:Endpoints:Http:Url";

    private static readonly TimeSpan HealthcheckTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Se il primo argomento è un sottocomando lo esegue senza avviare l'host, rilascia <paramref name="app"/> (così i log
    /// vengono scritti) e restituisce il codice di uscita: 0 riuscito, 1 fallito. Altrimenti restituisce <c>null</c> e l'avvio
    /// prosegue normalmente.
    /// <list type="bullet">
    /// <item><c>healthcheck</c>: GET <c>/health/ready</c> di questa macchina, sulla porta di <c>Kestrel:Endpoints:Http:Url</c>.</item>
    /// <item><c>migrate</c>: esegue <paramref name="migrate"/> con i servizi di uno scope; senza delegato fallisce.</item>
    /// </list>
    /// </summary>
    public static async Task<int?> TryRunAsync(string[] args, WebApplication app, Action<IServiceProvider>? migrate)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(app);

        if (args is not [HealthcheckCommand or MigrateCommand, ..])
        {
            return null;
        }

        await using (app)
        {
            var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ServiceCommands).FullName!);
            return args[0] == MigrateCommand
                ? await MigrateAsync(app.Services, migrate, logger)
                : await CheckHealthAsync(app.Configuration[UrlKey], logger);
        }
    }

    private static async Task<int> MigrateAsync(IServiceProvider services, Action<IServiceProvider>? migrate, ILogger logger)
    {
        if (migrate is null)
        {
            logger.LogError("Questo servizio non ha migrazioni da applicare.");
            return 1;
        }

        try
        {
            await using var scope = services.CreateAsyncScope();
            migrate(scope.ServiceProvider);
            return 0;
        }
        catch (Exception ex)
        {
            // Solo i tipi: messaggio ed eccezione interna possono contenere la stringa di connessione o altri valori (REQ-016).
            logger.LogError(
                "Migrazione fallita: {ErrorType} (causa: {CauseType}).",
                ex.GetType().Name,
                ex.GetBaseException().GetType().Name);
            return 1;
        }
    }

    private static async Task<int> CheckHealthAsync(string? url, ILogger logger)
    {
        try
        {
            // BindingAddress capisce anche gli indirizzi di ascolto che Uri rifiuta ('*', '+').
            var address = BindingAddress.Parse(url ?? string.Empty);
            var host = address.Host switch
            {
                "0.0.0.0" or "*" or "+" => "127.0.0.1",
                "[::]" => "[::1]",
                var other => other,
            };

            // Niente proxy dell'ambiente: la richiesta resta sulla macchina.
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                Timeout = HealthcheckTimeout,
            };
            using var response = await client.GetAsync($"{address.Scheme}://{host}:{address.Port}/health/ready");
            if (response.IsSuccessStatusCode)
            {
                return 0;
            }

            logger.LogWarning("Controllo di salute fallito: risposta {StatusCode}.", (int)response.StatusCode);
        }
        catch (Exception ex)
        {
            // L'esito dei controlli finisce in `docker inspect`: il tipo basta, l'indirizzo configurato non si riporta.
            logger.LogWarning("Controllo di salute fallito ({UrlKey}): {ErrorType}.", UrlKey, ex.GetType().Name);
        }

        return 1;
    }
}
