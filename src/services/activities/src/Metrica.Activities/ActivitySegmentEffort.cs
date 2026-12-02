namespace Metrica.Activities;

/// <summary>
/// Sforzo dell'atleta su un segmento durante un'attivita' (REQ-017). Si elimina insieme all'attivita' (ON DELETE CASCADE).
/// Solo i dati dello sforzo dell'atleta: nessuna classifica e nessun dato di altri atleti.
/// </summary>
public sealed class ActivitySegmentEffort
{
    public Guid Id { get; set; }

    /// <summary>Attivita' a cui appartiene lo sforzo (chiave esterna verso <see cref="Activity.Id"/>).</summary>
    public Guid ActivityId { get; set; }

    /// <summary>Identificativo del segmento nella fonte (al massimo 64 caratteri).</summary>
    public required string ExternalSegmentId { get; set; }

    /// <summary>Nome del segmento (al massimo 200 caratteri).</summary>
    public required string Name { get; set; }

    public double DistanceMeters { get; set; }

    public double ElapsedSeconds { get; set; }

    /// <summary>Secondi dall'inizio dell'attivita' all'inizio dello sforzo.</summary>
    public double StartOffsetSeconds { get; set; }

    /// <summary>Secondi dall'inizio dell'attivita' alla fine dello sforzo.</summary>
    public double EndOffsetSeconds { get; set; }

    /// <summary>Posizione nei record personali (1 = record personale), se nota.</summary>
    public short? PrRank { get; set; }

    /// <summary>Posizione nella classifica KOM/QOM dello sforzo dell'atleta, se nota.</summary>
    public short? KomRank { get; set; }
}
