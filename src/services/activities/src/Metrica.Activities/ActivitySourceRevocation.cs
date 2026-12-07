namespace Metrica.Activities;

/// <summary>
/// Marcatore di revoca di una fonte per un utente (REQ-020; DEC-014, DEC-017): da <see cref="RevokedAt"/> in poi ogni import
/// con <c>SourceUpdatedAt</c> non successivo e' ignorato (chiude la corsa con un backlog di <c>ActivityImported</c>).
/// </summary>
public sealed class ActivitySourceRevocation
{
    public Guid UserId { get; set; }

    public required string Source { get; set; }

    /// <summary><c>OccurredAt</c> dell'envelope di <c>ActivitySourceRevoked</c> (il valore piu' recente se la revoca e' ripetuta).</summary>
    public DateTimeOffset RevokedAt { get; set; }
}
