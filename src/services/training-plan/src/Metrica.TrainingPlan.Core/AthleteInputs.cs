using Metrica.Analytics.Formulas;

namespace Metrica.TrainingPlan.Core;

/// <summary>
/// Soglie dell'atleta come dati in ingresso (il <c>Core</c> non chiama nulla: le legge il servizio da <c>GET /profile</c> di analytics).
/// FTP in watt; soglia di corsa e CSS in <b>m/s</b> (come nel profilo); FC massima e a riposo in bpm. Un valore assente e' <c>null</c>.
/// </summary>
public sealed record AthleteThresholds(
    double? FtpWatts = null,
    double? RunThresholdSpeedMetersPerSecond = null,
    double? CssMetersPerSecond = null,
    double? HrMax = null,
    double? HrRest = null,
    FormulaSex? Sex = null)
{
    /// <summary>Nessuna soglia nota: i target relativi restano non risolti, quelli assoluti e le durate si calcolano comunque.</summary>
    public static AthleteThresholds Empty { get; } = new();
}

/// <summary>Una fascia di zona: numero e limiti nell'unita' del set. Per i ritmi il limite inferiore e' il valore numericamente MAGGIORE (il piu' lento). Un limite <c>null</c> e' aperto.</summary>
public sealed record ZoneBand(int Number, double? Lower, double? Upper);

/// <summary>
/// Le zone di una grandezza come le restituisce <c>GET /zones</c>: unita' (FC bpm, potenza watt, ritmo di corsa s/km, ritmo di nuoto s/100 m),
/// fasce e, se il set e' omesso, il motivo (<paramref name="Bands"/> allora e' <c>null</c>).
/// </summary>
public sealed record ZoneSetInput(TargetUnit Unit, IReadOnlyList<ZoneBand>? Bands, string? OmittedReason = null);

/// <summary>Zone dell'atleta per grandezza, come dati in ingresso.</summary>
public sealed record AthleteZones(IReadOnlyDictionary<ZoneMetric, ZoneSetInput> Sets)
{
    /// <summary>Nessuna zona nota.</summary>
    public static AthleteZones Empty { get; } = new(new Dictionary<ZoneMetric, ZoneSetInput>());

    /// <summary>Crea l'insieme dalle coppie grandezza/set.</summary>
    public static AthleteZones Of(params (ZoneMetric Metric, ZoneSetInput Set)[] sets) =>
        new(sets.ToDictionary(s => s.Metric, s => s.Set));

    /// <summary>Il set della grandezza, o <c>null</c> se assente.</summary>
    public ZoneSetInput? Get(ZoneMetric metric) => Sets is not null && Sets.TryGetValue(metric, out var set) ? set : null;
}
