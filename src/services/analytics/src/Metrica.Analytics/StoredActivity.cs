using Metrica.Contracts;

namespace Metrica.Analytics;

/// <summary>
/// Copia compatta di un'attivita' di <c>activities</c> (DEC-002, DEC-007): sintesi, giri e colonne dello stream come array PostgreSQL
/// <c>double precision[]</c>, da cui le metriche si ricalcolano in locale. La chiave stabile e' (<see cref="UserId"/>, <see cref="Source"/>,
/// <see cref="ExternalId"/>); <see cref="ActivityId"/> e' l'id in <c>activities</c> (serve ai collegamenti) e si aggiorna se cambia.
/// Contiene dati sulla salute: mai nei log.
/// </summary>
public sealed class StoredActivity
{
    /// <summary>Identificatore in <c>analytics</c> (le metriche e i record puntano a questo, non a <see cref="ActivityId"/>).</summary>
    public Guid Id { get; set; }

    /// <summary>Proprietario, preso dalla busta dell'evento.</summary>
    public Guid UserId { get; set; }

    public required string Source { get; set; }

    public required string ExternalId { get; set; }

    /// <summary>Identificatore dell'attivita' in <c>activities</c>.</summary>
    public Guid ActivityId { get; set; }

    /// <summary>Testo minuscolo (<c>run|ride|swim|other</c>).</summary>
    public required string Sport { get; set; }

    public DateTimeOffset StartTime { get; set; }

    public double ElapsedSeconds { get; set; }

    public double MovingSeconds { get; set; }

    public double DistanceMeters { get; set; }

    public double? ElevationGainMeters { get; set; }

    public double? AvgHeartRate { get; set; }

    public double? MaxHeartRate { get; set; }

    public double? AvgPowerWatts { get; set; }

    public double? AvgCadence { get; set; }

    /// <summary>Giri come testo JSON (colonna <c>jsonb</c>): array di <see cref="LapData"/> in camelCase.</summary>
    public required string Laps { get; set; }

    /// <summary>Secondi dall'inizio dell'attivita' di ogni punto: le altre colonne hanno la stessa lunghezza.</summary>
    public required double[] TimeOffsetSeconds { get; set; }

    /// <summary>Colonna assente = <c>null</c>; valore mancante in un punto = <c>null</c> nell'array.</summary>
    public double?[]? HeartRate { get; set; }

    public double?[]? PowerWatts { get; set; }

    public double?[]? SpeedMps { get; set; }

    public double?[]? Latitude { get; set; }

    public double?[]? Longitude { get; set; }

    public double?[]? AltitudeMeters { get; set; }

    /// <summary>Istante di versione nella fonte; assente per i file.</summary>
    public DateTimeOffset? SourceUpdatedAt { get; set; }

    /// <summary>
    /// <c>OccurredAt</c> (al microsecondo) dell'ultimo evento applicato a questa chiave (DEC-002): un evento piu' vecchio o uguale non
    /// la cambia.
    /// </summary>
    public DateTimeOffset LastEventAt { get; set; }
}
