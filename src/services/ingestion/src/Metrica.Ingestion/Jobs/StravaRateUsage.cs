namespace Metrica.Ingestion.Jobs;

/// <summary>
/// Utilizzo dei limiti di richieste di Strava (tabella <c>strava_rate_usage</c>, DEC-008): una sola riga, globale perche' i
/// limiti sono per applicazione. La riga si crea alla prima scrittura (<see cref="SingletonId"/>), non con la migrazione.
/// </summary>
public sealed class StravaRateUsage
{
    /// <summary>Chiave della riga unica.</summary>
    public const short SingletonId = 1;

    public short Id { get; set; } = SingletonId;

    /// <summary>Inizio della finestra di 15 minuti a cui si riferisce <see cref="Usage15Minutes"/> (allineata a :00, :15, :30, :45 UTC).</summary>
    public DateTimeOffset WindowStart { get; set; }

    public int Usage15Minutes { get; set; }

    public int Limit15Minutes { get; set; }

    public int UsageDay { get; set; }

    public int LimitDay { get; set; }

    /// <summary>Fino a quando non si fanno richieste (limite raggiunto o 429); assente se non c'e' pausa.</summary>
    public DateTimeOffset? PausedUntil { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
