namespace Metrica.Contracts;

/// <summary>
/// Payload (versione 1, <c>EventEnvelope.Version = 1</c>) degli eventi <c>ActivityStored</c> e
/// <c>ActivityUpdated</c> pubblicati da activities: la stessa fotografia dell'attivita' accettata, per
/// salvataggio e aggiornamento. Il tipo di evento sta nel <c>Type</c> della busta (<see cref="EventNames.ActivityStored"/>,
/// <see cref="EventNames.ActivityUpdated"/>). Unita' SI; istanti UTC. I tipi di dettaglio sono quelli di
/// <see cref="ActivityImported"/>.
/// </summary>
/// <param name="ActivityId">Identificatore dell'attivita' in activities (serve ai collegamenti; la chiave stabile e' fonte + id esterno).</param>
/// <param name="Source">Origine dell'attivita' (ad esempio "file", "strava").</param>
/// <param name="ExternalId">Identificatore dell'attivita' nella sorgente.</param>
/// <param name="Sport">Sport dell'attivita'.</param>
/// <param name="StartTime">Istante UTC di inizio.</param>
/// <param name="ElapsedSeconds">Durata totale in secondi.</param>
/// <param name="MovingSeconds">Durata in movimento in secondi.</param>
/// <param name="DistanceMeters">Distanza in metri.</param>
/// <param name="ElevationGainMeters">Dislivello positivo in metri, se noto.</param>
/// <param name="Summary">Valori di sintesi.</param>
/// <param name="Laps">Giri dell'attivita'.</param>
/// <param name="Stream">Stream a colonne (al massimo <see cref="StreamLimits.MaxPoints"/> punti), altitudine compresa.</param>
/// <param name="SourceUpdatedAt">Istante UTC di versione nella sorgente; assente per i file.</param>
public sealed record ActivitySnapshot(
    Guid ActivityId,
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
    DateTimeOffset? SourceUpdatedAt);
