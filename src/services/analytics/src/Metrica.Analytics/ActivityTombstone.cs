namespace Metrica.Analytics;

/// <summary>
/// Lapide di un'attivita' cancellata da <c>activities</c> (DEC-002). Esiste solo mentre la chiave non ha un'attivita': una nuova versione
/// piu' recente la fa rinascere e toglie la lapide. <see cref="DeletedAt"/> e' l'istante dell'evento di cancellazione piu' recente applicato.
/// </summary>
public sealed class ActivityTombstone
{
    public Guid UserId { get; set; }

    public required string Source { get; set; }

    public required string ExternalId { get; set; }

    public DateTimeOffset DeletedAt { get; set; }
}
