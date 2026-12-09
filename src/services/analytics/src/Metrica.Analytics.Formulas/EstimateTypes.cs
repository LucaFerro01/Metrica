namespace Metrica.Analytics.Formulas;

/// <summary>Fasce di confidenza di una stima. La regola che porta a ciascuna fascia e' documentata su ogni stima e in FORMULAS.md.</summary>
public static class ConfidenceLevels
{
    public const string Low = "low";

    public const string Medium = "medium";

    public const string High = "high";
}

/// <summary>
/// Valore di una stima con i suoi metadati: <see cref="DataUsed"/> e <see cref="Limits"/> sono codici (<c>chiave=valore</c> o
/// parole chiave), mai testo libero e mai dati del profilo: la presentazione li traduce.
/// </summary>
public sealed record EstimateValue(double Value, IReadOnlyList<string> DataUsed, string Confidence, IReadOnlyList<string> Limits);

/// <summary>Ingresso del VO2max per attivita': stream (tempi in secondi dall'inizio) e dati del profilo in vigore.</summary>
public sealed record Vo2maxInput(
    FormulaSport Sport,
    IReadOnlyList<double>? TimeOffsetSeconds,
    IReadOnlyList<double?>? SpeedMetersPerSecond,
    IReadOnlyList<double?>? HeartRate,
    IReadOnlyList<double?>? PowerWatts,
    double? WeightKg,
    double? RestingHeartRate,
    double? MaxHeartRate);

/// <summary>Ingresso dell'energia netta per attivita': stream e dati del profilo in vigore (peso, eta' in anni, sesso).</summary>
public sealed record EnergyInput(
    FormulaSport Sport,
    IReadOnlyList<double>? TimeOffsetSeconds,
    IReadOnlyList<double?>? PowerWatts,
    IReadOnlyList<double?>? SpeedMetersPerSecond,
    IReadOnlyList<double?>? Latitude,
    IReadOnlyList<double?>? Longitude,
    IReadOnlyList<double?>? HeartRate,
    double? WeightKg,
    double? AgeYears,
    FormulaSex? Sex);

/// <summary>Campione di VO2max di un'attivita' (giorno UTC, valore in ml/kg/min, metodo che l'ha prodotto).</summary>
public sealed record Vo2maxPoint(DateOnly Day, double Value, string Method);

/// <summary>Punto dell'andamento: campione grezzo, media mobile dei campioni dello stesso metodo e quanti campioni la compongono.</summary>
public sealed record Vo2maxTrendPoint(DateOnly Day, double Value, string Method, double Smoothed, int WindowCount);

/// <summary>Andamento del VO2max: punti in ordine di data, ultimo valore lisciato, confidenza, dati usati e limiti.</summary>
public sealed record Vo2maxTrendValue(
    IReadOnlyList<Vo2maxTrendPoint> Points, double Latest, string Confidence, IReadOnlyList<string> DataUsed, IReadOnlyList<string> Limits);

/// <summary>Energia netta di un'attivita' (kJ) e metodo che l'ha prodotta, come ingresso del TDEE del giorno.</summary>
public sealed record ActivityEnergySample(double Kj, string Method);

/// <summary>Ingresso del TDEE di un giorno: profilo in vigore quel giorno (altezza in cm, peso in kg, eta' in anni, sesso) e energie delle attivita' del giorno UTC.</summary>
public sealed record DailyEnergyInput(
    double? HeightCm, double? WeightKg, double? AgeYears, FormulaSex? Sex, IReadOnlyList<ActivityEnergySample> Activities);

/// <summary>TDEE giornaliero in kJ: metabolismo basale piu' energia netta delle attivita'.</summary>
public sealed record DailyEnergyValue(
    double TotalKj, double BasalKj, double ActivityKj, string Confidence, IReadOnlyList<string> DataUsed, IReadOnlyList<string> Limits);

/// <summary>Miglior potenza media a 20 minuti di un'attivita' (record <c>20min</c>), con attivita' e giorno UTC.</summary>
public sealed record PowerRecord(Guid ActivityId, DateOnly Day, double Watts);

/// <summary>Stima di FTP: valore (95% del migliore), migliore a 20 minuti e sua origine, sforzi considerati e vicini al migliore.</summary>
public sealed record FtpEstimateValue(
    double Watts,
    double Best20MinWatts,
    Guid ActivityId,
    DateOnly Day,
    int EffortCount,
    int NearBestCount,
    string Confidence,
    IReadOnlyList<string> DataUsed,
    IReadOnlyList<string> Limits);
