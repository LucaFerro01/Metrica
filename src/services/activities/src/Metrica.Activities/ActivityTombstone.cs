namespace Metrica.Activities;

/// <summary>
/// Lapide di un'attivita' cancellata nella fonte (REQ-021; DEC-005, DEC-017). Rende commutativi cancellazione e creazione
/// fuori ordine: un import con <c>SourceUpdatedAt</c> non successivo a <see cref="DeletedAt"/> e' ignorato.
/// </summary>
public sealed class ActivityTombstone
{
    public Guid UserId { get; set; }

    public required string Source { get; set; }

    public required string ExternalId { get; set; }

    /// <summary><c>OccurredAt</c> dell'envelope di <c>ActivityDeleted</c> (il valore piu' recente se la cancellazione e' ripetuta).</summary>
    public DateTimeOffset DeletedAt { get; set; }
}
