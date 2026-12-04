using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Metrica.Ingestion.Jobs;

namespace Metrica.Ingestion.Strava;

/// <summary>
/// Tipi dei lavori di importazione, loro costruzione (usata da T10 per il recupero storico e da T12 per il webhook) e lettura del payload.
/// Il payload contiene solo identificativi e istanti: mai token, nomi o contenuti.
/// </summary>
public static class StravaImportJobs
{
    /// <summary>Scarica dettaglio e stream di un'attivita' e la pubblica se nuova o cambiata (<see cref="ActivityFetchHandler"/>).</summary>
    public const string ActivityFetchKind = "activity_fetch";

    /// <summary>Pubblica la cancellazione di un'attivita' (<see cref="ActivityDeleteHandler"/>).</summary>
    public const string ActivityDeleteKind = "activity_delete";

    /// <summary>Chiave di deduplica dei lavori <c>activity_fetch</c> (due in coda per la stessa attivita' non coesistono).</summary>
    public static string FetchDedupKey(long activityId) => string.Create(CultureInfo.InvariantCulture, $"activity:{activityId}");

    /// <summary>Chiave di deduplica dei lavori <c>activity_delete</c>.</summary>
    public static string DeleteDedupKey(long activityId) => string.Create(CultureInfo.InvariantCulture, $"activity-delete:{activityId}");

    /// <summary>
    /// Lavoro <c>activity_fetch</c>. <paramref name="syncId"/> e' quello della sincronizzazione (assente per il webhook: non entra nei conteggi
    /// e non e' confrontato con quello corrente, DEC-018).
    /// </summary>
    public static NewSyncJob Fetch(Guid userId, long activityId, Guid? syncId, short priority) =>
        new(
            ActivityFetchKind,
            JsonSerializer.Serialize(new Dictionary<string, object> { ["activityId"] = activityId }),
            priority,
            userId,
            syncId,
            FetchDedupKey(activityId));

    /// <summary>
    /// Lavoro <c>activity_delete</c>. <paramref name="occurredAt"/> e' fissato qui, alla creazione, e finisce nel payload: un retry dopo il commit
    /// ricalcola lo stesso id di envelope (<c>EnvelopeIds.ForDeletion</c>) e l'outbox non duplica la riga.
    /// </summary>
    public static NewSyncJob Delete(Guid userId, long activityId, DateTimeOffset occurredAt, short priority = SyncJobPriority.High) =>
        new(
            ActivityDeleteKind,
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["activityId"] = activityId,
                ["occurredAt"] = occurredAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            }),
            priority,
            userId,
            null,
            DeleteDedupKey(activityId));

    internal static long ReadActivityId(SyncJob job)
    {
        using var document = Parse(job);
        return document.RootElement.TryGetProperty("activityId", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var value) && value > 0
            ? value
            : throw new InvalidOperationException("Payload del lavoro non valido (activityId).");
    }

    internal static DateTimeOffset ReadOccurredAt(SyncJob job)
    {
        using var document = Parse(job);
        return document.RootElement.TryGetProperty("occurredAt", out var at)
            && at.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(at.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value)
                ? value.ToUniversalTime()
                : throw new InvalidOperationException("Payload del lavoro non valido (occurredAt).");
    }

    private static JsonDocument Parse(SyncJob job)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(job.Payload);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("Payload del lavoro non valido.");   // messaggio fisso: mai il contenuto
        }

        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            throw new InvalidOperationException("Payload del lavoro non valido.");
        }

        return document;
    }
}

/// <summary>Registrazione dei gestori dei lavori di importazione.</summary>
public static class StravaImportServiceCollectionExtensions
{
    /// <summary>
    /// Registra <see cref="ActivityFetchHandler"/> e <see cref="ActivityDeleteHandler"/> come <see cref="ISyncJobHandler"/> (scoped). Richiede
    /// <c>AddSyncJobs</c>, <c>AddStravaClients</c> e <c>AddOutbox&lt;IngestionDbContext&gt;</c>. Da questo punto i due tipi di lavoro hanno un
    /// gestore e possono essere accodati; <c>Sync:Enabled</c> resta falso di default.
    /// </summary>
    public static IServiceCollection AddStravaImportJobs(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(new StravaImportLimits());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ISyncJobHandler, ActivityFetchHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ISyncJobHandler, ActivityDeleteHandler>());
        return services;
    }
}
