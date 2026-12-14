namespace Metrica.Activities;

/// <summary>
/// Stato della ripubblicazione dello storico delle attivita' (riga unica, <see cref="SingleRowId"/>, creata a runtime dal servizio di
/// ripubblicazione): giro, stato e cursore <c>(user_id, id)</c> dell'ultima attivita' trattata (DEC-005).
/// </summary>
public sealed class RepublishState
{
    /// <summary>Chiave della riga unica.</summary>
    public const short SingleRowId = 1;

    /// <summary>Lunghezza massima di <see cref="Status"/>.</summary>
    public const int MaxStatusLength = 16;

    public short Id { get; set; }

    /// <summary>Numero del giro in corso o concluso (<c>Republish:Round</c>).</summary>
    public int Round { get; set; }

    /// <summary>Stato del giro (testo breve, ad esempio <c>running</c> o <c>completed</c>).</summary>
    public required string Status { get; set; }

    public Guid? LastUserId { get; set; }

    public Guid? LastActivityId { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
