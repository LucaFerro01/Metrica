namespace Metrica.Ingestion.Strava;

/// <summary>
/// Evento del webhook di Strava gia' ricevuto (tabella <c>webhook_events</c>): la chiave di deduplica rende idempotente la
/// ricezione. Non contiene il corpo della richiesta, solo i campi che servono a decidere cosa fare (T12).
/// </summary>
public sealed class WebhookEvent
{
    public Guid Id { get; set; }

    public required string DedupKey { get; set; }

    /// <summary>Identificativo dell'atleta Strava (non quello dell'utente di Metrica).</summary>
    public long OwnerId { get; set; }

    public required string ObjectType { get; set; }

    public long ObjectId { get; set; }

    public required string AspectType { get; set; }

    public long EventTime { get; set; }

    public DateTimeOffset ReceivedAt { get; set; }

    public DateTimeOffset? ProcessedAt { get; set; }
}
