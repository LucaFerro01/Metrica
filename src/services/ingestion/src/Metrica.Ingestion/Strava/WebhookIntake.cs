using Microsoft.EntityFrameworkCore;
using Metrica.Ingestion.Jobs;

namespace Metrica.Ingestion.Strava;

/// <summary>
/// Evento del webhook gia' validato nella forma. Solo identificativi: mai titoli o altri campi di <c>updates</c> (REQ-008);
/// <paramref name="Deauthorized"/> e' vero per <c>athlete</c> <c>update</c> con <c>updates.authorized=false</c>.
/// </summary>
public sealed record WebhookNotification(
    string ObjectType, long ObjectId, string AspectType, long OwnerId, long EventTime, bool Deauthorized);

/// <summary>
/// Ricezione durevole di un evento del webhook (T12, REQ-007, DEC-012): nella STESSA transazione salva la riga in <c>webhook_events</c> con la chiave di
/// deduplica <c>(object_type, object_id, aspect_type, event_time)</c> e accoda il lavoro <c>webhook_event</c> (priorita' alta, senza utente). Nessuna
/// chiamata esterna: si usa solo il database. Un duplicato non ha effetti (nemmeno con copie concorrenti: l'indice univoco decide, le altre transazioni
/// attendono la prima e poi non inseriscono nulla). Nessun log.
/// </summary>
public sealed class WebhookIntake(IngestionDbContext db, SyncJobQueue queue, TimeProvider clock)
{
    /// <summary>
    /// Chiave di deduplica di un evento (al massimo 128 caratteri: vedi il modello). Scarto rispetto a DEC-012: per <c>athlete</c> con
    /// <c>authorized=false</c> la chiave ha il suffisso <c>:deauthorized</c>, altrimenti un altro <c>athlete update</c> dello stesso secondo, arrivato
    /// prima, scarterebbe come duplicato il vero evento di deautorizzazione (<c>updates</c> non fa parte della chiave).
    /// </summary>
    public static string DedupKeyOf(WebhookNotification n) => string.Create(
        System.Globalization.CultureInfo.InvariantCulture,
        $"{n.ObjectType}:{n.ObjectId}:{n.AspectType}:{n.EventTime}{(n.Deauthorized ? ":deauthorized" : string.Empty)}");

    /// <returns><c>true</c> se l'evento e' nuovo (salvato e accodato), <c>false</c> se era gia' stato ricevuto.</returns>
    public async Task<bool> AcceptAsync(WebhookNotification notification, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notification);

        var id = Guid.NewGuid();
        var dedupKey = DedupKeyOf(notification);
        var now = clock.GetUtcNow();

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO ingestion.webhook_events (id, dedup_key, owner_id, object_type, object_id, aspect_type, event_time, received_at)
            VALUES ({id}, {dedupKey}, {notification.OwnerId}, {notification.ObjectType}, {notification.ObjectId}, {notification.AspectType}, {notification.EventTime}, {now})
            ON CONFLICT (dedup_key) DO NOTHING
            """,
            cancellationToken);
        if (inserted == 0)
        {
            return false;   // la transazione si annulla alla chiusura: nessun effetto
        }

        await queue.EnqueueAsync(StravaWebhookJobs.WebhookEvent(id, notification.Deauthorized), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
