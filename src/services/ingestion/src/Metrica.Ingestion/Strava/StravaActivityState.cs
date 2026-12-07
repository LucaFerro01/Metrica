namespace Metrica.Ingestion.Strava;

/// <summary>
/// Ultimo stato pubblicato di un'attivita' Strava di un utente (tabella <c>strava_activity_state</c>): l'impronta del contenuto
/// evita di ripubblicare un'attivita' invariata (T09).
/// </summary>
public sealed class StravaActivityState
{
    public Guid UserId { get; set; }

    public required string ExternalId { get; set; }

    public required string ContentHash { get; set; }

    public DateTimeOffset PublishedAt { get; set; }
}
