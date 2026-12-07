using System.Text.Json;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Metrica.Ingestion.Jobs;

namespace Metrica.Ingestion.Strava;

/// <summary>Codici di errore della sincronizzazione (<c>strava_sync_state.error_code</c>, esposti da <c>GET /strava/sync</c>): il web li mostra, non mostra mai testo del server.</summary>
public static class StravaSyncErrors
{
    /// <summary>Il collegamento va rifatto dall'utente (o non c'e' piu'): il token di Strava non e' ottenibile.</summary>
    public const string ReauthRequired = "reauth-required";

    /// <summary>Manca il permesso <c>activity:read_all</c>.</summary>
    public const string MissingScope = "missing-scope";

    /// <summary>Una pagina dell'elenco e' fallita per sempre (tentativi esauriti): la cronologia sarebbe incompleta, quindi non si dichiara <c>completed</c>.</summary>
    public const string BackfillFailed = "backfill-failed";

    /// <summary>Il permesso necessario a leggere TUTTE le attivita' dell'atleta (anche quelle private), come lo scrive Strava.</summary>
    public const string RequiredScope = "activity:read_all";

    /// <summary>Vero se <paramref name="scope"/> (token separati da spazio o virgola) contiene il permesso richiesto, token per token.</summary>
    public static bool HasRequiredScope(string? scope) =>
        scope is not null
        && scope.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Contains(RequiredScope, StringComparer.Ordinal);
}

/// <summary>Il lavoro <c>backfill_page</c>: costruzione e lettura del payload. Il payload contiene solo il numero di pagina (<c>{"page":N}</c>).</summary>
public static class StravaBackfillJobs
{
    /// <summary>Tipo di lavoro del recupero storico (<see cref="BackfillPageHandler"/>).</summary>
    public const string BackfillPageKind = "backfill_page";

    /// <summary>
    /// Lavoro per la pagina <paramref name="page"/>: priorita' bassa (dopo gli eventi del webhook), chiave di deduplica per sincronizzazione
    /// (una sola pagina in coda alla volta).
    /// </summary>
    public static NewSyncJob Page(Guid userId, Guid syncId, int page) =>
        new(
            BackfillPageKind,
            JsonSerializer.Serialize(new Dictionary<string, object> { ["page"] = page }),
            SyncJobPriority.Low,
            userId,
            syncId,
            "backfill:" + syncId.ToString("N"));

    internal static int ReadPage(SyncJob job)
    {
        try
        {
            using var document = JsonDocument.Parse(job.Payload);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("page", out var page)
                && page.ValueKind == JsonValueKind.Number
                && page.TryGetInt32(out var value)
                && value >= 1)
            {
                return value;
            }
        }
        catch (JsonException)
        {
            // Messaggio fisso sotto: mai il contenuto del payload.
        }

        throw new InvalidOperationException("Payload del lavoro non valido (page).");
    }
}

/// <summary>Registrazione del recupero storico (T10).</summary>
public static class StravaBackfillServiceCollectionExtensions
{
    /// <summary>
    /// Registra <see cref="BackfillPageHandler"/> (<c>backfill_page</c>), <see cref="StravaSyncStarter"/> (avvio di una sincronizzazione, condiviso con T11),
    /// <see cref="StravaSyncReader"/> (stato per l'utente) e SOSTITUISCE (RemoveAll + una sola registrazione) l'hook di default <see cref="IJobLifecycle"/> con quello che aggiorna i
    /// conteggi e chiude la sincronizzazione. Richiede <c>AddSyncJobs</c>, <c>AddStravaClients</c> e <c>AddStravaImportJobs</c>; <c>Sync:Enabled</c>
    /// resta falso di default (nessuno accoda <c>backfill_page</c> finche' non lo fanno <c>POST /strava/sync</c> o T11).
    /// </summary>
    public static IServiceCollection AddStravaBackfill(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddEnumerable(ServiceDescriptor.Scoped<ISyncJobHandler, BackfillPageHandler>());
        services.TryAddScoped<StravaSyncStarter>();
        services.TryAddScoped<StravaSyncReader>();
        services.RemoveAll<IJobLifecycle>();   // una sola registrazione: quella di default di AddSyncJobs e' tolta
        services.AddScoped<IJobLifecycle, SyncLifecycle>();
        return services;
    }
}
