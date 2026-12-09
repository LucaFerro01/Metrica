namespace Metrica.Analytics.Formulas;

/// <summary>Sport come lo vedono le formule (la libreria non conosce i contratti: il servizio mappa i propri tipi).</summary>
public enum FormulaSport
{
    Run,
    Ride,
    Swim,
    Other,
}

/// <summary>Sesso per i coefficienti del TRIMP di Banister (dato facoltativo del profilo).</summary>
public enum FormulaSex
{
    Male,
    Female,
}

/// <summary>Motivi di omissione di una metrica (REQ-013): una metrica mai stimata in silenzio.</summary>
public static class OmissionReasons
{
    /// <summary>Lo stream, o la colonna necessaria, manca o non ha alcun valore.</summary>
    public const string MissingStream = "missing-stream";

    /// <summary>Manca la soglia (FTP, soglia di ritmo, CSS, FC massima o a riposo).</summary>
    public const string MissingThreshold = "missing-threshold";

    /// <summary>Lo sport non e' coperto dalla formula.</summary>
    public const string UnsupportedSport = "unsupported-sport";

    /// <summary>Mancano la distanza o la durata per il ritmo.</summary>
    public const string MissingDistance = "missing-distance";

    /// <summary>I dati validi non bastano (serie troppo corta o interamente scartata come anomala).</summary>
    public const string InsufficientData = "insufficient-data";

    /// <summary>La soglia e' presente ma non e' utilizzabile (zero, negativa, FC massima non sopra quella a riposo).</summary>
    public const string InvalidThreshold = "invalid-threshold";

    /// <summary>I limiti di zona sostitutivi non sono validi.</summary>
    public const string InvalidLimits = "invalid-limits";

    /// <summary>Gli array di ingresso sono incoerenti (lunghezze diverse).</summary>
    public const string InvalidInput = "invalid-input";

    /// <summary>L'intervallo di date supera il limite di ampiezza (<see cref="Fitness.MaxRangeDays"/>).</summary>
    public const string RangeTooLarge = "range-too-large";

    /// <summary>L'intervallo di date e' invertito (<c>from</c> dopo <c>to</c>).</summary>
    public const string InvalidRange = "invalid-range";

    /// <summary>Una costante di configurazione (CTL o ATL) non e' un intero tra 1 e il massimo documentato.</summary>
    public const string InvalidConstant = "invalid-constant";

    /// <summary>Il valore proposto coincide con la soglia in vigore (entro la tolleranza): nessuna proposta.</summary>
    public const string UnchangedThreshold = "unchanged-threshold";
}

/// <summary>Tipi di anomalia indicati nei risultati.</summary>
public static class AnomalyKinds
{
    /// <summary>Valore fuori dall'intervallo fisicamente plausibile: scartato.</summary>
    public const string OutOfRange = "out-of-range";

    /// <summary>Scarto di tempo oltre la soglia di pausa: l'intervallo e' escluso dal calcolo.</summary>
    public const string Pause = "pause";

    /// <summary>Salto di quota incompatibile con una velocita' verticale plausibile: la differenza non conta come dislivello.</summary>
    public const string AltitudeJump = "altitude-jump";

    /// <summary>Istanti di tempo che tornano indietro: l'intervallo e' scartato.</summary>
    public const string TimeNotMonotonic = "time-not-monotonic";

    /// <summary>FC sopra la FC massima del profilo: nel carico si usa la FC massima.</summary>
    public const string HeartRateAboveMax = "heart-rate-above-max";

    /// <summary>Spostamento GPS implausibile tra due campioni (velocita' implicita oltre il massimo dello sport) o coordinata non valida: l'intervallo e' scartato.</summary>
    public const string PositionJump = "position-jump";
}

/// <summary>
/// Anomalia riscontrata: tipo, quante volte, primo e ultimo istante (secondi dall'inizio) e tempo coinvolto.
/// Nessun valore misurato: solo conteggi e intervalli.
/// </summary>
public sealed record Anomaly(string Kind, int Count, double FirstOffsetSeconds, double LastOffsetSeconds, double AffectedSeconds);

/// <summary>
/// Risultato di una funzione: valore, metodo, motivo dell'omissione (quando il valore e' assente), anomalie e versione
/// dell'algoritmo. Se <see cref="OmissionReason"/> e' valorizzato il valore e' assente.
/// </summary>
public sealed record MetricResult<T>(T? Value, string Method, string? OmissionReason, IReadOnlyList<Anomaly> Anomalies, int AlgorithmVersion)
{
    public bool IsOmitted => OmissionReason is not null;
}

internal static class Result
{
    private static readonly IReadOnlyList<Anomaly> NoAnomalies = [];

    public static MetricResult<T> Ok<T>(T value, string method, IReadOnlyList<Anomaly>? anomalies = null) =>
        new(value, method, null, anomalies ?? NoAnomalies, AlgorithmInfo.Version);

    public static MetricResult<T> Omitted<T>(string method, string reason, IReadOnlyList<Anomaly>? anomalies = null) =>
        new(default, method, reason, anomalies ?? NoAnomalies, AlgorithmInfo.Version);
}
