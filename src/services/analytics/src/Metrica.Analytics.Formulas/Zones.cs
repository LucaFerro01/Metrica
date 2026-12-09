namespace Metrica.Analytics.Formulas;

/// <summary>
/// Zona: limite inferiore incluso, superiore escluso (<c>null</c> = aperta). Per le zone di ritmo i limiti sono VELOCITA'
/// in m/s (cosi' crescono con l'intensita' come FC e potenza); il servizio converte i ritmi dell'utente in velocita'.
/// </summary>
public sealed record ZoneBand(int Number, string Name, double LowerBound, double? UpperBound);

/// <summary>Modello di zone per una grandezza (<c>hr</c>, <c>power</c>, <c>run_pace</c>, <c>swim_pace</c>).</summary>
public sealed record ZoneModel(string Metric, IReadOnlyList<ZoneBand> Bands);

/// <summary>Secondi in ciascuna zona (stesso ordine delle zone del modello) e totale attribuito.</summary>
public sealed record ZoneTimes(IReadOnlyList<double> SecondsPerZone, double TotalSeconds);

/// <summary>
/// Modelli di zone predefiniti da soglie, sostituzione dei limiti e tempo nelle zone (REQ-010).
/// </summary>
/// <remarks>
/// Fonti. FC: metodo di Karvonen (Karvonen, Kentala e Mustala, 1957): intensita' = (FC - FC a riposo) / (FC massima - FC a
/// riposo); cinque zone al 60, 70, 80, 90% della riserva (la Z1 comprende tutto cio' che sta sotto il 60%). Potenza: sette
/// zone di Coggan sull'FTP (Allen e Coggan, "Training and Racing with a Power Meter"): 55, 75, 90, 105, 120, 150%. Ritmo di
/// corsa: cinque zone sulla soglia di ritmo, percentuali del ritmo di soglia 129, 114, 106, 99% (adattamento a cinque zone
/// delle zone di ritmo di Friel, "The Triathlete's Training Bible"). Nuoto: stesse percentuali sul ritmo CSS (Wakayoshi et
/// al., 1992; non esiste una tabella unica pubblicata: scelta del progetto, vedi FORMULAS.md).
/// Regola ai bordi: il valore uguale a un limite appartiene alla zona superiore. Le percentuali sono intere e i limiti si
/// calcolano come <c>soglia * pct / 100</c> per evitare errori di arrotondamento (200 * 55 / 100 = 110 esatto).
/// </remarks>
public static class Zones
{
    private static readonly int[] HeartRatePercent = [60, 70, 80, 90];
    private static readonly string[] HeartRateNames = ["Molto leggera", "Leggera", "Moderata", "Intensa", "Massimale"];
    private static readonly int[] PowerPercent = [55, 75, 90, 105, 120, 150];
    private static readonly string[] PowerNames = ["Recupero attivo", "Resistenza", "Tempo", "Soglia", "VO2max", "Capacita' anaerobica", "Neuromuscolare"];
    private static readonly int[] PacePercent = [129, 114, 106, 99];
    private static readonly string[] PaceNames = ["Recupero", "Facile", "Tempo", "Soglia", "Veloce"];

    /// <summary>Zone di FC da FC massima e a riposo (Karvonen, 5 zone).</summary>
    public static MetricResult<ZoneModel> HeartRate(double? maxHeartRate, double? restingHeartRate)
    {
        const string method = "hr-karvonen-5";
        if (maxHeartRate is null || restingHeartRate is null)
        {
            return Result.Omitted<ZoneModel>(method, OmissionReasons.MissingThreshold);
        }

        var max = maxHeartRate.Value;
        var rest = restingHeartRate.Value;
        if (!Valid(max) || !Valid(rest) || max <= rest)
        {
            return Result.Omitted<ZoneModel>(method, OmissionReasons.InvalidThreshold);
        }

        var reserve = max - rest;
        return Result.Ok(Build("hr", HeartRateNames, HeartRatePercent.Select(p => rest + reserve * p / 100).ToArray()), method);
    }

    /// <summary>Zone di potenza da FTP (Coggan, 7 zone).</summary>
    public static MetricResult<ZoneModel> Power(double? ftpWatts)
    {
        const string method = "power-coggan-7";
        return Threshold(ftpWatts) is { } reason
            ? Result.Omitted<ZoneModel>(method, reason)
            : Result.Ok(Build("power", PowerNames, PowerPercent.Select(p => ftpWatts!.Value * p / 100).ToArray()), method);
    }

    /// <summary>Zone di ritmo di corsa dalla soglia di ritmo in secondi al chilometro (limiti in m/s).</summary>
    public static MetricResult<ZoneModel> RunPace(double? thresholdSecondsPerKm) =>
        PaceModel("run_pace", "run-pace-friel-5", thresholdSecondsPerKm, 1000);

    /// <summary>Zone di ritmo di nuoto dal CSS in secondi ogni 100 m (limiti in m/s).</summary>
    public static MetricResult<ZoneModel> SwimPace(double? cssSecondsPer100m) =>
        PaceModel("swim_pace", "swim-pace-css-5", cssSecondsPer100m, 100);

    /// <summary>
    /// Zone di ritmo per sport: corsa (soglia in s/km) o nuoto (CSS in s/100 m); gli altri sport sono
    /// <c>unsupported-sport</c>.
    /// </summary>
    public static MetricResult<ZoneModel> Pace(FormulaSport sport, double? thresholdPace) => sport switch
    {
        FormulaSport.Run => RunPace(thresholdPace),
        FormulaSport.Swim => SwimPace(thresholdPace),
        _ => Result.Omitted<ZoneModel>("pace-zones", OmissionReasons.UnsupportedSport),
    };

    /// <summary>
    /// Sostituisce i limiti del modello con quelli dell'utente: servono N-1 limiti (N zone) finiti, positivi e strettamente
    /// crescenti, nell'unita' del modello (bpm, watt, m/s per il ritmo). Metodo risultante <c>custom</c>.
    /// </summary>
    public static MetricResult<ZoneModel> WithCustomLimits(ZoneModel model, IReadOnlyList<double>? limits)
    {
        const string method = "custom";
        if (limits is null || limits.Count != model.Bands.Count - 1 || !limits.All(Valid)
            || limits.Zip(limits.Skip(1), (a, b) => b <= a).Any(x => x))
        {
            return Result.Omitted<ZoneModel>(method, OmissionReasons.InvalidLimits);
        }

        var names = model.Bands.Select(b => b.Name).ToArray();
        return Result.Ok(Build(model.Metric, names, limits.ToArray()), method);
    }

    /// <summary>
    /// Tempo nelle zone da una serie con gli scarti reali di tempo (nessun campionamento a 1 Hz assunto): il campione i
    /// vale fino al campione i+1; l'ultimo non ha durata. Per il ritmo i valori sono velocita' in m/s. Anomalie (pause oltre
    /// <see cref="AnomalyRules.MaxGapSeconds"/>, valori fuori scala, istanti non crescenti) sono escluse e indicate.
    /// </summary>
    public static MetricResult<ZoneTimes> TimeInZones(ZoneModel model, IReadOnlyList<double>? times, IReadOnlyList<double?>? values)
    {
        var method = "time-in-zones-" + model.Metric;
        var range = model.Metric switch
        {
            "hr" => (AnomalyRules.HeartRateMin, AnomalyRules.HeartRateMax),
            "power" => (AnomalyRules.PowerMin, AnomalyRules.PowerMax),
            "run_pace" => (0, AnomalyRules.RunSpeedMax),
            "swim_pace" => (0, AnomalyRules.SwimSpeedMax),
            _ => ((double, double)?)null,
        };
        if (range is null)
        {
            return Result.Omitted<ZoneTimes>(method, OmissionReasons.InvalidInput);
        }

        var anomalies = new AnomalyCollector();
        var (intervals, reason) = SeriesCleaner.Clean(times, values, range.Value.Item1, range.Value.Item2, anomalies);
        if (intervals is null)
        {
            return Result.Omitted<ZoneTimes>(method, reason!, anomalies.ToList());
        }

        var seconds = new double[model.Bands.Count];
        foreach (var interval in intervals)
        {
            seconds[ZoneIndex(model, interval.Value)] += interval.Seconds;
        }

        return Result.Ok(new ZoneTimes(seconds, seconds.Sum()), method, anomalies.ToList());
    }

    private static int ZoneIndex(ZoneModel model, double value)
    {
        for (var i = 0; i < model.Bands.Count; i++)
        {
            if (model.Bands[i].UpperBound is not { } upper || value < upper)
            {
                return i;
            }
        }

        return model.Bands.Count - 1;
    }

    private static MetricResult<ZoneModel> PaceModel(string metric, string method, double? thresholdPace, double metersPerPaceUnit)
    {
        if (Threshold(thresholdPace) is { } reason)
        {
            return Result.Omitted<ZoneModel>(method, reason);
        }

        var thresholdSpeed = metersPerPaceUnit / thresholdPace!.Value;
        return Result.Ok(Build(metric, PaceNames, PacePercent.Select(p => thresholdSpeed * 100 / p).ToArray()), method);
    }

    private static string? Threshold(double? value) =>
        value is null ? OmissionReasons.MissingThreshold : Valid(value.Value) ? null : OmissionReasons.InvalidThreshold;

    private static bool Valid(double v) => double.IsFinite(v) && v > 0;

    /// <summary>Costruisce le zone dai limiti strettamente crescenti (N-1 per N nomi): la prima parte da 0, l'ultima e' aperta.</summary>
    private static ZoneModel Build(string metric, string[] names, double[] limits)
    {
        var bands = new List<ZoneBand>(names.Length);
        for (var i = 0; i < names.Length; i++)
        {
            var lower = i == 0 ? 0 : limits[i - 1];
            double? upper = i == names.Length - 1 ? null : limits[i];
            bands.Add(new ZoneBand(i + 1, names[i], lower, upper));
        }

        return new ZoneModel(metric, bands);
    }
}
