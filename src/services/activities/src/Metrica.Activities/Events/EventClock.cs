namespace Metrica.Activities;

/// <summary>
/// Ultimo <c>OccurredAt</c> pubblicato per la coppia (utente, fonte): rende l'istante degli eventi di <c>activities</c> strettamente
/// crescente anche se l'orologio va indietro, dopo una cancellazione e nella ripubblicazione (DEC-002). Si legge e si aggiorna nella
/// stessa transazione dell'evento, sotto il blocco consultivo di <see cref="SourceEventSupport.LockSourceAsync"/>.
/// </summary>
public sealed class EventClock
{
    public Guid UserId { get; set; }

    /// <summary>Fonte (al massimo <see cref="ActivitiesDbContext.MaxSourceLength"/> caratteri).</summary>
    public required string Source { get; set; }

    /// <summary>Ultimo istante UTC pubblicato, alla risoluzione di <c>timestamptz</c> (il microsecondo).</summary>
    public DateTimeOffset LastOccurredAt { get; set; }
}
