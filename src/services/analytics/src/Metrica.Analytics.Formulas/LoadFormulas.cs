namespace Metrica.Analytics.Formulas;

/// <summary>
/// Carico di un'attivita': TSS, fattore di intensita' e potenza normalizzata (se il metodo le prevede), durata attiva in
/// secondi e, quando il metodo primario e' stato omesso e si e' ripiegato sulla FC, il motivo dell'omissione.
/// </summary>
public sealed record LoadValue(double Tss, double? IntensityFactor, double? NormalizedPower, double DurationSeconds, string? PrimaryOmittedReason = null);

/// <summary>Ingresso del carico: gli array dello stream (tempi in secondi dall'inizio) e le soglie del profilo in vigore.</summary>
public sealed record LoadInput(
    FormulaSport Sport,
    IReadOnlyList<double>? TimeOffsetSeconds,
    IReadOnlyList<double?>? PowerWatts,
    IReadOnlyList<double?>? HeartRate,
    IReadOnlyList<double?>? SpeedMetersPerSecond,
    double? FtpWatts = null,
    double? ThresholdPaceSecondsPerKm = null,
    double? CssSecondsPer100m = null,
    double? MaxHeartRate = null,
    double? RestingHeartRate = null,
    FormulaSex? Sex = null);

/// <summary>
/// Potenza normalizzata, IF, TSS per potenza, ritmo e nuoto, carico da FC e ritmo per 100 m (REQ-011, REQ-012).
/// </summary>
/// <remarks>
/// Tutte le funzioni lavorano sugli intervalli validi della serie (vedi <see cref="AnomalyRules"/>): campione i valido fino al
/// campione i+1, pause e valori fuori scala esclusi e indicati, nessun campionamento regolare assunto. La durata di ogni
/// TSS e' la durata ATTIVA (pause e fermi esclusi).
/// Fonti. Potenza: Coggan e Allen, "Training and Racing with a Power Meter": NP = radice quarta della media della quarta
/// potenza della media mobile a 30 s; IF = NP / FTP; TSS = durata_s * NP * IF / (FTP * 3600) * 100. Ritmo di corsa: rTSS di
/// Coggan (TrainingPeaks) = durata_h * IF^2 * 100 con IF = ritmo normalizzato / ritmo di soglia; SENZA la pendenza non si
/// puo' calcolare il ritmo normalizzato di grado (NGP): si usa la velocita' media dei tratti in movimento, quindi nessuna
/// correzione per il dislivello (il valore sottostima i percorsi in salita e sovrastima quelli in discesa). Nuoto: sTSS di
/// Coggan (TrainingPeaks) = durata_h * IF^3 * 100 con IF = velocita' media / velocita' CSS (la resistenza idrodinamica cresce
/// col cubo della velocita'; CSS: Wakayoshi et al., 1992; ritmo CSS nell'uso di Swim Smooth). FC: TRIMP di Banister (Banister,
/// 1991) = somma(minuti * x * a * e^(b * x)) con x = (FC - FC a riposo) / (FC massima - FC a riposo), a = 0,64 e b = 1,92
/// (uomini) oppure a = 0,86 e b = 1,67 (donne); hrTSS = TRIMP / TRIMP di un'ora a x = 0,85 * 100 (la riserva all'85% sta
/// alla soglia lattacida: convenzione del progetto, perche' la FC di soglia non e' nel profilo; coefficienti uomo se il sesso
/// non e' indicato, e il metodo lo dichiara).
/// </remarks>
public static class LoadFormulas
{
    /// <summary>Finestra della media mobile della potenza normalizzata (Coggan), in secondi.</summary>
    public const double NormalizedPowerWindowSeconds = 30;

    /// <summary>Intensita' relativa (riserva di FC) a cui un'ora vale hrTSS 100.</summary>
    public const double HeartRateReferenceIntensity = 0.85;

    private const string PowerMethod = "power-np-coggan";
    private const string RunMethod = "pace-run-rtss";
    private const string SwimMethod = "pace-swim-stss";
    private const int RunExponent = 2;
    private const int SwimExponent = 3;

    /// <summary>
    /// Potenza normalizzata: media mobile a 30 s sulla linea del tempo ATTIVA (le pause sono tolte come fa WKO), calcolata in
    /// modo esatto sul segnale a tratti costanti con gli scarti reali (finestre a passo di 1 s), poi quarta potenza, media e
    /// radice quarta. Con meno di 30 s di dati attivi e' omessa.
    /// </summary>
    public static MetricResult<double> NormalizedPower(IReadOnlyList<double>? times, IReadOnlyList<double?>? power)
    {
        const string method = PowerMethod;
        var anomalies = new AnomalyCollector();
        var (intervals, reason) = SeriesCleaner.Clean(times, power, AnomalyRules.PowerMin, AnomalyRules.PowerMax, anomalies);
        if (intervals is null)
        {
            return Result.Omitted<double>(method, reason!, anomalies.ToList());
        }

        return ComputeNormalizedPower(intervals) is { } np
            ? Result.Ok(np, method, anomalies.ToList())
            : Result.Omitted<double>(method, OmissionReasons.InsufficientData, anomalies.ToList());
    }

    /// <summary>NP, IF e TSS di potenza da FTP.</summary>
    public static MetricResult<LoadValue> PowerLoad(IReadOnlyList<double>? times, IReadOnlyList<double?>? power, double? ftpWatts)
    {
        const string method = PowerMethod;
        var anomalies = new AnomalyCollector();
        var (intervals, reason) = SeriesCleaner.Clean(times, power, AnomalyRules.PowerMin, AnomalyRules.PowerMax, anomalies);
        if (intervals is null)
        {
            return Result.Omitted<LoadValue>(method, reason!, anomalies.ToList());
        }

        if (ThresholdReason(ftpWatts) is { } thresholdReason)
        {
            return Result.Omitted<LoadValue>(method, thresholdReason, anomalies.ToList());
        }

        if (ComputeNormalizedPower(intervals) is not { } np)
        {
            return Result.Omitted<LoadValue>(method, OmissionReasons.InsufficientData, anomalies.ToList());
        }

        var ftp = ftpWatts!.Value;
        var duration = intervals.Sum(i => i.Seconds);
        var intensity = np / ftp;
        var tss = duration * np * intensity / (ftp * 3600) * 100;
        return Result.Ok(new LoadValue(tss, intensity, np, duration), method, anomalies.ToList());
    }

    /// <summary>rTSS da velocita' (m/s) e soglia di ritmo in s/km; senza correzione per la pendenza.</summary>
    public static MetricResult<LoadValue> RunLoad(IReadOnlyList<double>? times, IReadOnlyList<double?>? speed, double? thresholdPaceSecondsPerKm) =>
        PaceLoad(RunMethod, times, speed, thresholdPaceSecondsPerKm, 1000, AnomalyRules.RunSpeedMax, AnomalyRules.RunMinMovingSpeed, RunExponent);

    /// <summary>sTSS da velocita' (m/s) e CSS in s ogni 100 m; cubico sul rapporto di intensita'.</summary>
    public static MetricResult<LoadValue> SwimLoad(IReadOnlyList<double>? times, IReadOnlyList<double?>? speed, double? cssSecondsPer100m) =>
        PaceLoad(SwimMethod, times, speed, cssSecondsPer100m, 100, AnomalyRules.SwimSpeedMax, AnomalyRules.SwimMinMovingSpeed, SwimExponent);

    /// <summary>
    /// Carico da FC (TRIMP di Banister normalizzato a hrTSS) con FC massima e a riposo. Metodo
    /// <c>hr-banister-trimp</c> (sesso non indicato, coefficienti uomo), <c>-male</c> o <c>-female</c>.
    /// </summary>
    public static MetricResult<LoadValue> HeartRateLoad(
        IReadOnlyList<double>? times, IReadOnlyList<double?>? heartRate, double? maxHeartRate, double? restingHeartRate, FormulaSex? sex = null)
    {
        var method = HeartRateMethod(sex);
        var anomalies = new AnomalyCollector();
        var (intervals, reason) = SeriesCleaner.Clean(times, heartRate, AnomalyRules.HeartRateMin, AnomalyRules.HeartRateMax, anomalies);
        if (intervals is null)
        {
            return Result.Omitted<LoadValue>(method, reason!, anomalies.ToList());
        }

        if (maxHeartRate is null || restingHeartRate is null)
        {
            return Result.Omitted<LoadValue>(method, OmissionReasons.MissingThreshold, anomalies.ToList());
        }

        var max = maxHeartRate.Value;
        var rest = restingHeartRate.Value;
        if (!double.IsFinite(max) || !double.IsFinite(rest) || rest <= 0 || max <= rest)
        {
            return Result.Omitted<LoadValue>(method, OmissionReasons.InvalidThreshold, anomalies.ToList());
        }

        var (a, b) = BanisterCoefficients(sex);
        double trimp = 0, duration = 0;
        foreach (var interval in intervals)
        {
            if (interval.Value > max)
            {
                anomalies.Add(AnomalyKinds.HeartRateAboveMax, interval.Start, interval.Seconds);
            }

            var x = Math.Clamp((interval.Value - rest) / (max - rest), 0, 1);
            trimp += interval.Seconds / 60 * x * a * Math.Exp(b * x);
            duration += interval.Seconds;
        }

        var reference = BanisterReference(a, b);
        return Result.Ok(new LoadValue(trimp / reference * 100, null, null, duration), method, anomalies.ToList());
    }

    /// <summary>
    /// TSS pianificato di uno step a potenza COSTANTE (bici), stesso metodo di <see cref="PowerLoad"/> (<c>power-np-coggan</c>):
    /// con potenza costante NP = potenza media, quindi TSS = durata_h * IF^2 * 100 (identico a
    /// durata_s * NP * IF / (FTP * 3600) * 100). La potenza normalizzata non si ricava dai soli ingressi (manca la FTP) e resta
    /// <c>null</c>. Durata non finita o non positiva, o fattore di intensita' non finito o non positivo: <c>invalid-input</c>.
    /// </summary>
    public static MetricResult<LoadValue> PlannedPowerLoad(double durationSeconds, double intensityFactor) =>
        PlannedIntensityLoad(PowerMethod, durationSeconds, intensityFactor, exponent: 2);

    /// <summary>
    /// TSS pianificato di uno step a ritmo COSTANTE: corsa (<c>pace-run-rtss</c>, IF^2) o nuoto (<c>pace-swim-stss</c>, IF^3),
    /// con IF = velocita' dello step / velocita' di soglia (o CSS), stessi esponenti di <see cref="RunLoad"/> e
    /// <see cref="SwimLoad"/>. Altri sport: <c>unsupported-sport</c>; ingressi non validi: <c>invalid-input</c>.
    /// </summary>
    public static MetricResult<LoadValue> PlannedPaceLoad(FormulaSport sport, double durationSeconds, double intensityFactor) =>
        sport switch
        {
            FormulaSport.Run => PlannedIntensityLoad(RunMethod, durationSeconds, intensityFactor, RunExponent),
            FormulaSport.Swim => PlannedIntensityLoad(SwimMethod, durationSeconds, intensityFactor, SwimExponent),
            _ => Result.Omitted<LoadValue>("load", OmissionReasons.UnsupportedSport),
        };

    /// <summary>
    /// hrTSS pianificato di uno step a FC COSTANTE: stessi coefficienti per sesso, normalizzazione e metodi di
    /// <see cref="HeartRateLoad"/>. <paramref name="heartRate"/> e' la FC dello step (per un intervallo o una zona, il punto
    /// medio scelto dal chiamante: stima piu' grossolana del dato reale); x = clamp((FC - riposo)/(max - riposo), 0, 1).
    /// FC massima o a riposo assenti: <c>missing-threshold</c>; non valide: <c>invalid-threshold</c>; durata o FC non finite,
    /// durata non positiva: <c>invalid-input</c>.
    /// </summary>
    public static MetricResult<LoadValue> PlannedHeartRateLoad(
        double durationSeconds, double heartRate, double? maxHeartRate, double? restingHeartRate, FormulaSex? sex = null)
    {
        var method = HeartRateMethod(sex);
        if (maxHeartRate is null || restingHeartRate is null)
        {
            return Result.Omitted<LoadValue>(method, OmissionReasons.MissingThreshold);
        }

        var max = maxHeartRate.Value;
        var rest = restingHeartRate.Value;
        if (!double.IsFinite(max) || !double.IsFinite(rest) || rest <= 0 || max <= rest)
        {
            return Result.Omitted<LoadValue>(method, OmissionReasons.InvalidThreshold);
        }

        if (!double.IsFinite(durationSeconds) || durationSeconds <= 0 || !double.IsFinite(heartRate))
        {
            return Result.Omitted<LoadValue>(method, OmissionReasons.InvalidInput);
        }

        var (a, b) = BanisterCoefficients(sex);
        var x = Math.Clamp((heartRate - rest) / (max - rest), 0, 1);
        var trimp = durationSeconds / 60 * x * a * Math.Exp(b * x);
        return Result.Ok(new LoadValue(trimp / BanisterReference(a, b) * 100, null, null, durationSeconds), method);
    }

    private static MetricResult<LoadValue> PlannedIntensityLoad(string method, double durationSeconds, double intensityFactor, int exponent)
    {
        if (!double.IsFinite(durationSeconds) || durationSeconds <= 0 || !double.IsFinite(intensityFactor) || intensityFactor <= 0)
        {
            return Result.Omitted<LoadValue>(method, OmissionReasons.InvalidInput);
        }

        var tss = durationSeconds / 3600 * Math.Pow(intensityFactor, exponent) * 100;
        return Result.Ok(new LoadValue(tss, intensityFactor, null, durationSeconds), method);
    }

    /// <summary>
    /// Carico dell'attivita' scegliendo il metodo: bici da potenza e FTP; corsa da ritmo e soglia; nuoto da ritmo e CSS;
    /// se il metodo primario e' omesso (o lo sport non e' coperto) si ripiega sulla FC quando ci sono FC massima e a riposo
    /// e lo stream di FC, indicando il motivo dell'omissione primaria in <see cref="LoadValue.PrimaryOmittedReason"/>.
    /// Se anche la FC e' impossibile il risultato e' omesso con il motivo del metodo primario.
    /// </summary>
    public static MetricResult<LoadValue> Compute(LoadInput input)
    {
        var primary = input.Sport switch
        {
            FormulaSport.Ride => PowerLoad(input.TimeOffsetSeconds, input.PowerWatts, input.FtpWatts),
            FormulaSport.Run => RunLoad(input.TimeOffsetSeconds, input.SpeedMetersPerSecond, input.ThresholdPaceSecondsPerKm),
            FormulaSport.Swim => SwimLoad(input.TimeOffsetSeconds, input.SpeedMetersPerSecond, input.CssSecondsPer100m),
            _ => Result.Omitted<LoadValue>("load", OmissionReasons.UnsupportedSport),
        };
        if (!primary.IsOmitted)
        {
            return primary;
        }

        var fallback = HeartRateLoad(input.TimeOffsetSeconds, input.HeartRate, input.MaxHeartRate, input.RestingHeartRate, input.Sex);
        return fallback.IsOmitted
            ? primary
            : fallback with { Value = fallback.Value! with { PrimaryOmittedReason = primary.OmissionReason } };
    }

    /// <summary>
    /// Ritmo di nuoto per 100 m in secondi: <c>durata / distanza * 100</c>, con la durata in movimento dell'attivita'.
    /// Solo nuoto; altrimenti <c>unsupported-sport</c>.
    /// </summary>
    public static MetricResult<double> PacePer100m(FormulaSport sport, double? distanceMeters, double? movingSeconds)
    {
        const string method = "swim-pace-per-100m";
        if (sport != FormulaSport.Swim)
        {
            return Result.Omitted<double>(method, OmissionReasons.UnsupportedSport);
        }

        if (distanceMeters is not > 0 || !double.IsFinite(distanceMeters.Value))
        {
            return Result.Omitted<double>(method, OmissionReasons.MissingDistance);
        }

        if (movingSeconds is not > 0 || !double.IsFinite(movingSeconds.Value))
        {
            return Result.Omitted<double>(method, OmissionReasons.InsufficientData);
        }

        return Result.Ok(movingSeconds.Value / distanceMeters.Value * 100, method);
    }

    private static MetricResult<LoadValue> PaceLoad(
        string method, IReadOnlyList<double>? times, IReadOnlyList<double?>? speed, double? thresholdPace,
        double metersPerPaceUnit, double maxSpeed, double minMovingSpeed, int exponent)
    {
        var anomalies = new AnomalyCollector();
        var (intervals, reason) = SeriesCleaner.Clean(times, speed, 0, maxSpeed, anomalies);
        if (intervals is null)
        {
            return Result.Omitted<LoadValue>(method, reason!, anomalies.ToList());
        }

        if (ThresholdReason(thresholdPace) is { } thresholdReason)
        {
            return Result.Omitted<LoadValue>(method, thresholdReason, anomalies.ToList());
        }

        var moving = intervals.Where(i => i.Value >= minMovingSpeed).ToList();
        if (moving.Count == 0)
        {
            return Result.Omitted<LoadValue>(method, OmissionReasons.InsufficientData, anomalies.ToList());
        }

        var duration = moving.Sum(i => i.Seconds);
        var meanSpeed = moving.Sum(i => i.Seconds * i.Value) / duration;
        var intensity = meanSpeed / (metersPerPaceUnit / thresholdPace!.Value);
        var tss = duration / 3600 * Math.Pow(intensity, exponent) * 100;
        return Result.Ok(new LoadValue(tss, intensity, null, duration), method, anomalies.ToList());
    }

    private static string HeartRateMethod(FormulaSex? sex) => sex switch
    {
        FormulaSex.Male => "hr-banister-trimp-male",
        FormulaSex.Female => "hr-banister-trimp-female",
        _ => "hr-banister-trimp",
    };

    /// <summary>Coefficienti (a, b) del TRIMP di Banister: donne 0,86 e 1,67; uomini (e sesso non indicato) 0,64 e 1,92.</summary>
    private static (double A, double B) BanisterCoefficients(FormulaSex? sex) =>
        sex == FormulaSex.Female ? (0.86, 1.67) : (0.64, 1.92);

    /// <summary>TRIMP di un'ora alla riserva di riferimento (<see cref="HeartRateReferenceIntensity"/>): vale hrTSS 100.</summary>
    private static double BanisterReference(double a, double b) =>
        60 * HeartRateReferenceIntensity * a * Math.Exp(b * HeartRateReferenceIntensity);

    private static string? ThresholdReason(double? value) =>
        value is null ? OmissionReasons.MissingThreshold : double.IsFinite(value.Value) && value.Value > 0 ? null : OmissionReasons.InvalidThreshold;

    /// <summary>NP sugli intervalli validi, o <c>null</c> se la durata attiva e' sotto la finestra.</summary>
    private static double? ComputeNormalizedPower(List<Interval> intervals)
    {
        var n = intervals.Count;
        var cumulativeTime = new double[n + 1];
        var cumulativeArea = new double[n + 1];
        for (var i = 0; i < n; i++)
        {
            cumulativeTime[i + 1] = cumulativeTime[i] + intervals[i].Seconds;
            cumulativeArea[i + 1] = cumulativeArea[i] + intervals[i].Seconds * intervals[i].Value;
        }

        var total = cumulativeTime[n];
        if (total < NormalizedPowerWindowSeconds)
        {
            return null;
        }

        double Area(double x)
        {
            var lo = 0;
            var hi = n;   // ultimo indice con cumulativeTime[idx] <= x
            while (lo < hi)
            {
                var mid = (lo + hi + 1) / 2;
                if (cumulativeTime[mid] <= x)
                {
                    lo = mid;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            return lo == n ? cumulativeArea[n] : cumulativeArea[lo] + intervals[lo].Value * (x - cumulativeTime[lo]);
        }

        double sumFourth = 0;
        var windows = 0;
        for (var g = NormalizedPowerWindowSeconds; g <= total; g++)
        {
            var mean = (Area(g) - Area(g - NormalizedPowerWindowSeconds)) / NormalizedPowerWindowSeconds;
            sumFourth += Math.Pow(mean, 4);
            windows++;
        }

        return Math.Pow(sumFourth / windows, 0.25);
    }
}
