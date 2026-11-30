namespace Metrica.Contracts;

/// <summary>
/// Evento "ActivityImported" (versione 1, <c>EventEnvelope.Version = 1</c>), pubblicato da ingestion.
/// Unita' SI: metri, secondi, watt, metri al secondo; istanti UTC.
/// </summary>
/// <param name="Source">Origine dell'importazione (ad esempio "file").</param>
/// <param name="ExternalId">Identificatore dell'attivita' nella sorgente, usato per la deduplicazione.</param>
/// <param name="Sport">Sport dell'attivita'.</param>
/// <param name="StartTime">Istante UTC di inizio.</param>
/// <param name="ElapsedSeconds">Durata totale in secondi.</param>
/// <param name="MovingSeconds">Durata in movimento in secondi.</param>
/// <param name="DistanceMeters">Distanza in metri.</param>
/// <param name="ElevationGainMeters">Dislivello positivo in metri, se noto.</param>
/// <param name="Summary">Valori di sintesi.</param>
/// <param name="Laps">Giri dell'attivita'.</param>
/// <param name="Stream">Punti dello stream in formato a colonne (al massimo <see cref="StreamLimits.MaxPoints"/>).</param>
/// <param name="SourceUpdatedAt">Facoltativo: istante UTC di versione dell'attivita' nella sorgente (per Strava, quando ingestion inizia a recuperarla, DEC-017). Assente nei messaggi di file.</param>
/// <param name="Segments">Facoltativo: sforzi sui segmenti (al massimo <see cref="SegmentEffortData.MaxSegmentsPerActivity"/>); assente o <c>null</c> se la sorgente non li fornisce.</param>
public sealed record ActivityImported(
    string Source,
    string ExternalId,
    Sport Sport,
    DateTimeOffset StartTime,
    double ElapsedSeconds,
    double MovingSeconds,
    double DistanceMeters,
    double? ElevationGainMeters,
    ActivitySummary Summary,
    IReadOnlyList<LapData> Laps,
    StreamColumns Stream,
    DateTimeOffset? SourceUpdatedAt = null,
    IReadOnlyList<SegmentEffortData>? Segments = null);

/// <summary>
/// Sforzo di un'attivita' su un segmento. Gli offset sono secondi dall'inizio dell'attivita'.
/// </summary>
/// <param name="ExternalSegmentId">Identificatore del segmento nella sorgente (al massimo <see cref="MaxExternalSegmentIdLength"/> caratteri).</param>
/// <param name="Name">Nome del segmento (al massimo <see cref="MaxNameLength"/> caratteri).</param>
/// <param name="DistanceMeters">Distanza del segmento in metri.</param>
/// <param name="ElapsedSeconds">Tempo dello sforzo in secondi.</param>
/// <param name="StartOffsetSeconds">Secondi dall'inizio dell'attivita' all'inizio dello sforzo.</param>
/// <param name="EndOffsetSeconds">Secondi dall'inizio dell'attivita' alla fine dello sforzo.</param>
/// <param name="PrRank">Posizione nei record personali (1 = record personale), se nota.</param>
/// <param name="KomRank">Posizione nella classifica KOM/QOM, se nota.</param>
public sealed record SegmentEffortData(
    string ExternalSegmentId,
    string Name,
    double DistanceMeters,
    double ElapsedSeconds,
    double StartOffsetSeconds,
    double EndOffsetSeconds,
    int? PrRank,
    int? KomRank)
{
    /// <summary>Lunghezza massima dell'identificatore esterno del segmento.</summary>
    public const int MaxExternalSegmentIdLength = 64;

    /// <summary>Lunghezza massima del nome del segmento.</summary>
    public const int MaxNameLength = 200;

    /// <summary>
    /// Numero massimo di segmenti per attivita': molto sopra il caso reale (centinaia nelle uscite piu'
    /// lunghe) e abbastanza basso da tenere l'evento ben sotto gli 8 MB (circa 300 byte per sforzo).
    /// </summary>
    public const int MaxSegmentsPerActivity = 1000;
}

/// <summary>
/// Valori di sintesi di un'attivita'; <c>null</c> se non disponibili.
/// </summary>
/// <param name="AvgHeartRate">Frequenza cardiaca media (battiti al minuto).</param>
/// <param name="MaxHeartRate">Frequenza cardiaca massima (battiti al minuto).</param>
/// <param name="AvgPowerWatts">Potenza media in watt.</param>
/// <param name="AvgCadence">Cadenza media (giri o passi al minuto).</param>
public sealed record ActivitySummary(
    double? AvgHeartRate,
    double? MaxHeartRate,
    double? AvgPowerWatts,
    double? AvgCadence);

/// <summary>
/// Un giro (lap) dell'attivita'.
/// </summary>
/// <param name="StartTime">Istante UTC di inizio del giro.</param>
/// <param name="ElapsedSeconds">Durata del giro in secondi.</param>
/// <param name="DistanceMeters">Distanza del giro in metri.</param>
public sealed record LapData(
    DateTimeOffset StartTime,
    double ElapsedSeconds,
    double DistanceMeters);
