namespace Metrica.Analytics.Formulas;

/// <summary>
/// Stime indicative di VO2max, energia, TDEE e FTP (REQ-018, DEC-011, DEC-016). Ogni risultato dichiara metodo, dati usati,
/// confidenza e limiti, oppure il motivo dell'assenza; nessuna stima e' un consiglio medico ne' un test di laboratorio.
/// </summary>
/// <remarks>
/// Fonti e regole (le stesse in FORMULAS.md). FTP: 95% della migliore potenza media su 20 minuti negli ultimi 90 giorni (Allen e
/// Coggan, "Training and Racing with a Power Meter"). VO2max in corsa: equazione ACSM della corsa, VO2 = 0,2 * v + 0,9 * v *
/// pendenza + 3,5 (v in m/min; ACSM's Guidelines for Exercise Testing and Prescription) SENZA il termine della pendenza (non
/// c'e' nello stream), scalata per la percentuale della riserva di FC: VO2max = (VO2 - 3,5) / %HRR + 3,5 (ACSM: la riserva di
/// FC e la riserva di VO2 hanno la stessa percentuale; Swain e Leutholtz, 1997). In bici: equazione ACSM del ciclismo con la
/// potenza, VO2 = 10,8 * W / kg + 7 (ACSM: 1,8 * kgm/min / kg + 7 con 1 W ~ 6 kgm/min), sul miglior sforzo di 5 minuti
/// (assunto massimale, quindi VO2max). Energia: potenza / 0,24 (efficienza ~24%, Coyle e altri; con questa efficienza 1 kJ
/// meccanico ~ 1 kcal consumata), corsa 1 kcal/kg/km netta (Margaria et al., 1963), Keytel et al. (2005) dalla FC.
/// Metabolismo basale: Mifflin-St Jeor (Mifflin et al., 1990). Quando cambia un risultato si incrementa <see cref="AlgorithmInfo.Version"/>.
/// </remarks>
public static class Estimates
{
    // ------------------------------------------------------------------ Metodi e limiti (codici)

    public const string MethodMifflin = "bmr-mifflin-st-jeor";
    public const string MethodFtp = "ftp-95pct-20min";
    public const string MethodVo2Run = "vo2max-acsm-run-hrr";
    public const string MethodVo2Ride = "vo2max-acsm-cycling-5min";
    public const string MethodVo2Trend = "vo2max-trend-sma-28d";
    public const string MethodEnergyPower = "energy-power-eff24";
    public const string MethodEnergyPace = "energy-pace-1kcal-kg-km";
    public const string MethodEnergyKeytelMale = "energy-hr-keytel-male";
    public const string MethodEnergyKeytelFemale = "energy-hr-keytel-female";
    public const string MethodDaily = "tdee-mifflin-plus-activities";

    /// <summary>Ogni stima e' indicativa: non e' consiglio medico ne' un test di laboratorio.</summary>
    public const string LimitIndicative = "indicative";
    public const string LimitNoGrade = "no-grade";
    public const string LimitHrReserveScaling = "hr-reserve-scaling";
    public const string LimitMaximalEffortAssumed = "maximal-effort-assumed";
    public const string LimitBeyondAcsmRange = "beyond-acsm-power-range";
    public const string LimitFtpNotMaximal = "20min-may-not-be-maximal";
    public const string LimitNoLabTest = "no-lab-test";
    public const string LimitEfficiencyAssumed = "efficiency-assumed";
    public const string LimitPaceNoGrade = "run-cost-flat";
    public const string LimitKeytelHeartRate = "keytel-wide-error";
    public const string LimitMifflinPopulation = "mifflin-population-average";
    public const string LimitNetEnergyApprox = "net-energy-approximation";
    public const string LimitMixedMethods = "methods-not-comparable";

    // ------------------------------------------------------------------ Costanti

    public const double KilojoulesPerKilocalorie = 4.184;

    /// <summary>Finestra dell'FTP in giorni: un record di <c>asOf - 90</c> e' incluso, di <c>asOf - 91</c> escluso.</summary>
    public const int FtpWindowDays = 90;

    public const double FtpFactor = 0.95;

    /// <summary>Uno sforzo e' "vicino al migliore" se vale almeno il 90% del migliore.</summary>
    public const double FtpNearBestFraction = 0.9;

    /// <summary>La confidenza alta dell'FTP richiede che il migliore sia di non oltre 45 giorni prima.</summary>
    public const int FtpHighConfidenceMaxAgeDays = 45;

    /// <summary>Finestra della media mobile del VO2max in giorni (il giorno e i 27 precedenti).</summary>
    public const int TrendWindowDays = 28;

    public const double CyclingEfficiency = 0.24;

    /// <summary>Costo energetico netto della corsa in kcal per kg e per km (Margaria, 1963).</summary>
    public const double RunNetKcalPerKgPerKm = 1.0;

    /// <summary>Metabolismo a riposo in kcal per kg e per ora (1 MET), tolto da Keytel per avere l'energia netta.</summary>
    public const double RestingKcalPerKgPerHour = 1.0;

    /// <summary>Durata del blocco a ritmo costante e dei suoi sotto-blocchi, in secondi.</summary>
    public const int SteadyBlockSeconds = 300, SteadySubBlockSeconds = 60;

    /// <summary>Scostamento massimo (relativo) della velocita' media di un sotto-blocco dalla media del blocco.</summary>
    public const double SteadyTolerance = 0.05;

    /// <summary>Frazione minima della riserva di FC per usare un blocco nel VO2max di corsa.</summary>
    public const double MinHeartRateReserveFraction = 0.7;

    /// <summary>Velocita' minima di corsa per l'equazione ACSM (134 m/min = 8 km/h: sotto vale quella della camminata).</summary>
    public const double AcsmRunMinMetersPerMinute = 134;

    /// <summary>Intervallo di potenza in cui l'equazione del ciclismo e' stata validata (50-200 W circa): oltre e' un'estrapolazione.</summary>
    public const double AcsmCyclingMaxWatts = 200;

    private const double MinWeightKg = 20, MaxWeightKg = 300, MinHeightCm = 100, MaxHeightCm = 250, MinAgeYears = 10, MaxAgeYears = 120;

    // ------------------------------------------------------------------ Metabolismo basale

    /// <summary>
    /// Mifflin-St Jeor: <c>10 * peso(kg) + 6,25 * altezza(cm) - 5 * eta' + 5</c> (uomini) oppure <c>- 161</c> (donne), in kcal/die.
    /// Dati mancanti: <see cref="OmissionReasons.MissingThreshold"/>; non finiti o fuori da 20-300 kg, 100-250 cm, 10-120 anni:
    /// <see cref="OmissionReasons.InvalidThreshold"/>.
    /// </summary>
    public static MetricResult<EstimateValue> BasalMetabolicRateKcal(double? heightCm, double? weightKg, double? ageYears, FormulaSex? sex)
    {
        var reason = CheckRange(heightCm, MinHeightCm, MaxHeightCm)
            ?? CheckRange(weightKg, MinWeightKg, MaxWeightKg)
            ?? CheckRange(ageYears, MinAgeYears, MaxAgeYears)
            ?? (sex is null ? OmissionReasons.MissingThreshold : null);
        if (reason is not null)
        {
            return Result.Omitted<EstimateValue>(MethodMifflin, reason);
        }

        var kcal = 10 * weightKg!.Value + 6.25 * heightCm!.Value - 5 * ageYears!.Value + (sex == FormulaSex.Male ? 5 : -161);
        return Result.Ok(
            new EstimateValue(kcal, ["profile:height", "profile:weight", "profile:age", "profile:sex"], ConfidenceLevels.Medium, [LimitIndicative, LimitMifflinPopulation]),
            MethodMifflin);
    }

    // ------------------------------------------------------------------ TDEE giornaliero

    /// <summary>
    /// TDEE di un giorno = metabolismo basale Mifflin-St Jeor del profilo in vigore (in kJ) + somma dell'energia netta delle
    /// attivita' del giorno. Profilo non completo (altezza, peso, eta', sesso): omesso con <see cref="OmissionReasons.MissingThreshold"/>
    /// (o <see cref="OmissionReasons.InvalidThreshold"/>), mai con valori predefiniti. Energia negativa o non finita: <see cref="OmissionReasons.InvalidInput"/>.
    /// Confidenza: media; bassa se almeno un'attivita' usa Keytel dalla FC.
    /// </summary>
    public static MetricResult<DailyEnergyValue> DailyEnergyExpenditure(DailyEnergyInput input)
    {
        var bmr = BasalMetabolicRateKcal(input.HeightCm, input.WeightKg, input.AgeYears, input.Sex);
        if (bmr.IsOmitted)
        {
            return Result.Omitted<DailyEnergyValue>(MethodDaily, bmr.OmissionReason!);
        }

        var activities = input.Activities ?? [];
        if (activities.Any(a => double.IsNaN(a.Kj) || double.IsInfinity(a.Kj) || a.Kj < 0))
        {
            return Result.Omitted<DailyEnergyValue>(MethodDaily, OmissionReasons.InvalidInput);
        }

        var basalKj = bmr.Value!.Value * KilojoulesPerKilocalorie;
        var activityKj = activities.Sum(a => a.Kj);
        var keytel = activities.Any(a => a.Method.StartsWith("energy-hr-keytel", StringComparison.Ordinal));

        // Limiti: quelli del giorno piu' quelli dei metodi delle attivita' presenti (potenza = efficienza assunta, ritmo = costo di corsa
        // piatto, Keytel = errore ampio), ciascuno una volta e in ordine fisso.
        var limits = new List<string> { LimitIndicative, LimitMifflinPopulation };
        if (activities.Any(a => a.Method == MethodEnergyPower))
        {
            limits.Add(LimitEfficiencyAssumed);
        }

        if (activities.Any(a => a.Method == MethodEnergyPace))
        {
            limits.Add(LimitPaceNoGrade);
        }

        if (keytel)
        {
            limits.Add(LimitKeytelHeartRate);
        }

        limits.Add(LimitNetEnergyApprox);
        return Result.Ok(
            new DailyEnergyValue(
                basalKj + activityKj,
                basalKj,
                activityKj,
                keytel ? ConfidenceLevels.Low : ConfidenceLevels.Medium,
                ["bmr=mifflin-st-jeor", $"activities={activities.Count}"],
                limits),
            MethodDaily);
    }

    // ------------------------------------------------------------------ FTP

    /// <summary>
    /// FTP = 95% della migliore potenza media su 20 minuti tra i record dei <see cref="FtpWindowDays"/> giorni fino a <paramref name="asOf"/>
    /// (estremi inclusi; i record futuri o con potenza non valida, cioe' non in 0-2500 W, sono ignorati). Parita': il piu' vecchio.
    /// Confidenza: alta con almeno 3 sforzi vicini al migliore (&gt;= 90%) e il migliore di non oltre 45 giorni prima; media con
    /// almeno 2 sforzi vicini; bassa con uno solo. Senza record validi: <see cref="OmissionReasons.InsufficientData"/>.
    /// </summary>
    public static MetricResult<FtpEstimateValue> FtpEstimate(IReadOnlyList<PowerRecord>? records, DateOnly asOf)
    {
        var efforts = (records ?? [])
            .Where(r => !double.IsNaN(r.Watts) && r.Watts > AnomalyRules.PowerMin && r.Watts <= AnomalyRules.PowerMax)
            .Where(r => r.Day <= asOf && asOf.DayNumber - r.Day.DayNumber <= FtpWindowDays)
            .ToList();
        if (efforts.Count == 0)
        {
            return Result.Omitted<FtpEstimateValue>(MethodFtp, OmissionReasons.InsufficientData);
        }

        var best = efforts.OrderByDescending(r => r.Watts).ThenBy(r => r.Day).ThenBy(r => r.ActivityId).First();
        var near = efforts.Count(r => r.Watts >= FtpNearBestFraction * best.Watts);
        var ageDays = asOf.DayNumber - best.Day.DayNumber;
        var confidence = near >= 3 && ageDays <= FtpHighConfidenceMaxAgeDays ? ConfidenceLevels.High
            : near >= 2 ? ConfidenceLevels.Medium
            : ConfidenceLevels.Low;
        return Result.Ok(
            new FtpEstimateValue(
                best.Watts * 95.0 / 100.0,
                best.Watts,
                best.ActivityId,
                best.Day,
                efforts.Count,
                near,
                confidence,
                ["window=20min", $"window-days={FtpWindowDays}", $"efforts={efforts.Count}", $"near-best={near}", $"best-age-days={ageDays}"],
                [LimitIndicative, LimitFtpNotMaximal, LimitNoLabTest]),
            MethodFtp);
    }

    // ------------------------------------------------------------------ VO2max nel tempo

    /// <summary>
    /// Andamento del VO2max dai campioni per attivita': per ogni campione il valore della finestra mobile (<see cref="TrendWindowDays"/>
    /// giorni, il giorno e i 27 precedenti) dei campioni dello STESSO metodo (corsa e bici non si mescolano: i due metodi non sono
    /// confrontabili). Convenzione per metodo: CORSA = media dei campioni della finestra (ogni campione e' gia' filtrato su uno sforzo
    /// ad almeno il 70% della riserva di FC); BICI = MASSIMO dei campioni della finestra, perche' ogni uscita con potenza dara' un
    /// campione «assunto massimale» e una uscita facile ne darebbe uno basso: il VO2max e' un massimo e un'uscita facile non deve
    /// abbassare la stima. Il campo <see cref="Vo2maxTrendPoint.Smoothed"/> contiene quindi la media (corsa) o il massimo (bici).
    /// L'ultimo valore e' quello dell'ultimo punto. Confidenza dai campioni nella finestra dell'ultimo punto: 5 o piu' alta, 2-4
    /// media, 1 bassa; se l'ultimo punto e' in bici la confidenza non supera la media (stima per difetto, dipende dall'aver fatto
    /// uno sforzo massimale). Senza campioni: <see cref="OmissionReasons.InsufficientData"/>; valori non finiti o non positivi:
    /// <see cref="OmissionReasons.InvalidInput"/>. Costo lineare nel numero di campioni (dopo l'ordinamento).
    /// </summary>
    public static MetricResult<Vo2maxTrendValue> Vo2maxTrend(IReadOnlyList<Vo2maxPoint>? samples)
    {
        if (samples is null || samples.Count == 0)
        {
            return Result.Omitted<Vo2maxTrendValue>(MethodVo2Trend, OmissionReasons.InsufficientData);
        }

        if (samples.Any(s => double.IsNaN(s.Value) || double.IsInfinity(s.Value) || s.Value <= 0))
        {
            return Result.Omitted<Vo2maxTrendValue>(MethodVo2Trend, OmissionReasons.InvalidInput);
        }

        var ordered = samples.OrderBy(s => s.Day).ThenBy(s => s.Method, StringComparer.Ordinal).ThenBy(s => s.Value).ToList();
        var smoothed = new double[ordered.Count];
        var counts = new int[ordered.Count];

        // Una finestra mobile per metodo: gli indici di ciascun metodo restano in ordine di giorno.
        var byMethod = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < ordered.Count; i++)
        {
            if (!byMethod.TryGetValue(ordered[i].Method, out var list))
            {
                byMethod[ordered[i].Method] = list = [];
            }

            list.Add(i);
        }

        foreach (var (method, indices) in byMethod)
        {
            SlideWindow(ordered, indices, method == MethodVo2Ride, smoothed, counts);
        }

        var points = new List<Vo2maxTrendPoint>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            points.Add(new Vo2maxTrendPoint(ordered[i].Day, ordered[i].Value, ordered[i].Method, smoothed[i], counts[i]));
        }

        var last = points[^1];
        var confidence = last.WindowCount >= 5 ? ConfidenceLevels.High : last.WindowCount >= 2 ? ConfidenceLevels.Medium : ConfidenceLevels.Low;
        if (last.Method == MethodVo2Ride && confidence == ConfidenceLevels.High)
        {
            // Il massimo di campioni «assunti massimali» e' una stima per difetto: piu' uscite aiutano ma non la rendono piu' che media.
            confidence = ConfidenceLevels.Medium;
        }

        // Limiti dei metodi presenti (come dichiarati per il campione: corsa = niente pendenza e scala sulla riserva di FC, bici = sforzo assunto massimale).
        var limits = new List<string> { LimitIndicative };
        if (points.Any(p => p.Method == MethodVo2Run))
        {
            limits.Add(LimitNoGrade);
            limits.Add(LimitHrReserveScaling);
        }

        if (points.Any(p => p.Method == MethodVo2Ride))
        {
            limits.Add(LimitMaximalEffortAssumed);
        }

        limits.Add(LimitNoLabTest);
        if (points.Select(p => p.Method).Distinct().Count() > 1)
        {
            limits.Add(LimitMixedMethods);
        }

        return Result.Ok(
            new Vo2maxTrendValue(points, last.Smoothed, confidence, [$"samples={points.Count}", $"window-days={TrendWindowDays}", $"latest-window-samples={last.WindowCount}"], limits),
            MethodVo2Trend);
    }

    /// <summary>
    /// Finestra mobile lineare su <paramref name="indices"/> (indici in <paramref name="ordered"/> dello stesso metodo, in ordine di
    /// giorno): per ciascuno la finestra e' formata dai campioni con giorno nei <see cref="TrendWindowDays"/> giorni fino al suo
    /// (incluso, compresi quelli dello stesso giorno che lo seguono nell'ordine). Massimo con coda monotona, altrimenti media con somma
    /// prefissa (nessuna deriva da aggiunte e sottrazioni successive).
    /// </summary>
    private static void SlideWindow(List<Vo2maxPoint> ordered, List<int> indices, bool useMax, double[] smoothed, int[] counts)
    {
        var n = indices.Count;
        var prefix = new double[n + 1];
        for (var k = 0; k < n; k++)
        {
            prefix[k + 1] = prefix[k] + ordered[indices[k]].Value;
        }

        var deque = new int[n];   // posizioni (in indices) con valori decrescenti
        int head = 0, tail = 0, lo = 0, hi = 0;
        for (var k = 0; k < n; k++)
        {
            var day = ordered[indices[k]].Day.DayNumber;
            while (hi < n && ordered[indices[hi]].Day.DayNumber <= day)
            {
                if (useMax)
                {
                    var v = ordered[indices[hi]].Value;
                    while (tail > head && ordered[indices[deque[tail - 1]]].Value <= v)
                    {
                        tail--;
                    }

                    deque[tail++] = hi;
                }

                hi++;
            }

            while (day - ordered[indices[lo]].Day.DayNumber >= TrendWindowDays)
            {
                lo++;
            }

            var count = hi - lo;
            counts[indices[k]] = count;
            if (useMax)
            {
                while (deque[head] < lo)
                {
                    head++;
                }

                smoothed[indices[k]] = ordered[indices[deque[head]]].Value;
            }
            else
            {
                smoothed[indices[k]] = (prefix[hi] - prefix[lo]) / count;
            }
        }
    }

    // ------------------------------------------------------------------ Helper condivisi

    private static string? CheckRange(double? value, double min, double max)
    {
        if (value is not { } v)
        {
            return OmissionReasons.MissingThreshold;
        }

        return double.IsNaN(v) || double.IsInfinity(v) || v < min || v > max ? OmissionReasons.InvalidThreshold : null;
    }

    private static string? CheckWeight(double? weightKg) => CheckRange(weightKg, MinWeightKg, MaxWeightKg);

    private static MetricResult<EstimateValue> Done(double value, string method, IReadOnlyList<string> dataUsed, string confidence, IReadOnlyList<string> limits, IReadOnlyList<Anomaly>? anomalies = null) =>
        Result.Ok(new EstimateValue(value, dataUsed, confidence, limits), method, anomalies);

    private static MetricResult<EstimateValue> Missing(string method, string reason, IReadOnlyList<Anomaly>? anomalies = null) =>
        Result.Omitted<EstimateValue>(method, reason, anomalies);

    // ------------------------------------------------------------------ VO2max per attivita'

    /// <summary>
    /// Campione di VO2max (ml/kg/min) di un'attivita'. Corsa: blocchi di 300 s continui e a ritmo costante (le medie al minuto
    /// entro il 5% dalla media del blocco) con velocita' &gt;= 134 m/min e FC media &gt;= 70% della riserva; per ogni blocco
    /// VO2 = 0,2 * v + 3,5 (v in m/min, pendenza assente), %HRR = (FC - riposo) / (max - riposo) (limitata a 1),
    /// VO2max = (VO2 - 3,5) / %HRR + 3,5; il campione e' la mediana dei blocchi. Confidenza: 3 o piu' blocchi alta, 2 media, 1 bassa.
    /// Bici: potenza media migliore su 5 minuti, VO2max = 10,8 * W / kg + 7, confidenza media (lo sforzo e' assunto massimale).
    /// Altri sport: <see cref="OmissionReasons.UnsupportedSport"/>. Mancano peso (bici) o FC a riposo e massima (corsa):
    /// <see cref="OmissionReasons.MissingThreshold"/>; stream assente: <see cref="OmissionReasons.MissingStream"/>; nessun blocco
    /// valido o sforzo di 5 minuti: <see cref="OmissionReasons.InsufficientData"/>.
    /// </summary>
    public static MetricResult<EstimateValue> Vo2maxSample(Vo2maxInput input) => input.Sport switch
    {
        FormulaSport.Run => RunVo2(input),
        FormulaSport.Ride => RideVo2(input),
        _ => Missing("none", OmissionReasons.UnsupportedSport),
    };

    private static MetricResult<EstimateValue> RideVo2(Vo2maxInput input)
    {
        var weightReason = CheckWeight(input.WeightKg);
        if (weightReason is not null)
        {
            return Missing(MethodVo2Ride, weightReason);
        }

        if (input.PowerWatts is null || input.TimeOffsetSeconds is null)
        {
            return Missing(MethodVo2Ride, OmissionReasons.MissingStream);
        }

        var effort = BestEfforts.Power(input.TimeOffsetSeconds, input.PowerWatts, ["5min"]).Single(r => r.WindowKey == "5min").Result;
        if (effort.IsOmitted)
        {
            return Missing(MethodVo2Ride, effort.OmissionReason!, effort.Anomalies);
        }

        var watts = effort.Value!.Value;
        var vo2max = 10.8 * watts / input.WeightKg!.Value + 7;
        var limits = new List<string> { LimitIndicative, LimitMaximalEffortAssumed, LimitNoLabTest };
        if (watts > AcsmCyclingMaxWatts)
        {
            limits.Add(LimitBeyondAcsmRange);
        }

        return Done(vo2max, MethodVo2Ride, ["stream:power", "profile:weight", "best-effort=5min"], ConfidenceLevels.Medium, limits, effort.Anomalies);
    }

    private static MetricResult<EstimateValue> RunVo2(Vo2maxInput input)
    {
        var reason = CheckRange(input.RestingHeartRate, 1, 300) ?? CheckRange(input.MaxHeartRate, 1, 300);
        if (reason is not null)
        {
            return Missing(MethodVo2Run, reason);
        }

        var rest = input.RestingHeartRate!.Value;
        var max = input.MaxHeartRate!.Value;
        if (max <= rest)
        {
            return Missing(MethodVo2Run, OmissionReasons.InvalidThreshold);
        }

        var t = input.TimeOffsetSeconds;
        var speed = input.SpeedMetersPerSecond;
        var hr = input.HeartRate;
        if (t is null || speed is null || hr is null || t.Count == 0 || speed.Count == 0 || hr.Count == 0 || !speed.Any(x => x.HasValue) || !hr.Any(x => x.HasValue))
        {
            return Missing(MethodVo2Run, OmissionReasons.MissingStream);
        }

        if (t.Count != speed.Count || t.Count != hr.Count)
        {
            return Missing(MethodVo2Run, OmissionReasons.InvalidInput);
        }

        var anomalies = new AnomalyCollector();
        var runs = ContinuousRuns(t, speed, hr, anomalies);
        var estimates = new List<double>();
        foreach (var run in runs)
        {
            AddBlockEstimates(run, rest, max, estimates);
        }

        if (estimates.Count == 0)
        {
            return Missing(MethodVo2Run, OmissionReasons.InsufficientData, anomalies.ToList());
        }

        estimates.Sort();
        var mid = estimates.Count / 2;
        var median = estimates.Count % 2 == 1 ? estimates[mid] : (estimates[mid - 1] + estimates[mid]) / 2;
        var confidence = estimates.Count >= 3 ? ConfidenceLevels.High : estimates.Count == 2 ? ConfidenceLevels.Medium : ConfidenceLevels.Low;
        return Done(
            median,
            MethodVo2Run,
            ["stream:speed", "stream:heart-rate", "profile:resting-hr", "profile:max-hr", $"steady-blocks={estimates.Count}", $"block-seconds={SteadyBlockSeconds}"],
            confidence,
            [LimitIndicative, LimitNoGrade, LimitHrReserveScaling, LimitNoLabTest],
            anomalies.ToList());
    }

    /// <summary>Tratti continui (nessuna pausa, salto di tempo o valore mancante/fuori scala) con velocita' e FC valide, ricampionati a 1 Hz con tenuta a ordine zero.</summary>
    private static List<(double[] Speed, double[] Hr)> ContinuousRuns(
        IReadOnlyList<double> t, IReadOnlyList<double?> speed, IReadOnlyList<double?> hr, AnomalyCollector anomalies)
    {
        var runs = new List<(double[], double[])>();
        var current = new List<(double Dt, double Speed, double Hr)>();

        void Flush()
        {
            if (current.Count > 0)
            {
                var s = new List<double>();
                var h = new List<double>();
                double end = 0;
                foreach (var (dt, sp, hh) in current)
                {
                    end += dt;
                    while (s.Count < end - 1e-9)
                    {
                        s.Add(sp);
                        h.Add(hh);
                    }
                }

                runs.Add((s.ToArray(), h.ToArray()));
                current.Clear();
            }
        }

        for (var i = 0; i < t.Count - 1; i++)
        {
            var dt = t[i + 1] - t[i];
            if (double.IsNaN(dt) || dt < 0)
            {
                anomalies.Add(AnomalyKinds.TimeNotMonotonic, t[i], 0);
                Flush();
            }
            else if (dt == 0)
            {
                // Stesso istante ripetuto: nessuna durata e nessuna interruzione.
            }
            else if (dt > AnomalyRules.MaxGapSeconds)
            {
                anomalies.Add(AnomalyKinds.Pause, t[i], dt);
                Flush();
            }
            else if (speed[i] is not { } sp || hr[i] is not { } h)
            {
                Flush();
            }
            else if (double.IsNaN(sp) || double.IsInfinity(sp) || sp < 0 || sp > AnomalyRules.RunSpeedMax
                || double.IsNaN(h) || double.IsInfinity(h) || h < AnomalyRules.HeartRateMin || h > AnomalyRules.HeartRateMax)
            {
                anomalies.Add(AnomalyKinds.OutOfRange, t[i], dt);
                Flush();
            }
            else
            {
                current.Add((dt, sp, h));
            }
        }

        Flush();
        return runs;
    }

    private static void AddBlockEstimates((double[] Speed, double[] Hr) run, double rest, double max, List<double> estimates)
    {
        var blocks = run.Speed.Length / SteadyBlockSeconds;
        for (var b = 0; b < blocks; b++)
        {
            var from = b * SteadyBlockSeconds;
            var meanSpeed = run.Speed.Skip(from).Take(SteadyBlockSeconds).Average();
            var meanHr = run.Hr.Skip(from).Take(SteadyBlockSeconds).Average();
            var steady = true;
            for (var s = from; s < from + SteadyBlockSeconds; s += SteadySubBlockSeconds)
            {
                steady &= Math.Abs(run.Speed.Skip(s).Take(SteadySubBlockSeconds).Average() - meanSpeed) <= SteadyTolerance * meanSpeed;
            }

            var metersPerMinute = meanSpeed * 60;
            var fraction = (meanHr - rest) / (max - rest);
            if (!steady || metersPerMinute < AcsmRunMinMetersPerMinute || fraction < MinHeartRateReserveFraction)
            {
                continue;
            }

            fraction = Math.Min(fraction, 1);
            var vo2 = 0.2 * metersPerMinute + 3.5;
            estimates.Add((vo2 - 3.5) / fraction + 3.5);
        }
    }

    // ------------------------------------------------------------------ Energia per attivita'

    /// <summary>
    /// Energia NETTA di un'attivita' in kJ (sopra il metabolismo a riposo, che il TDEE conta a parte). Bici con potenza: lavoro
    /// meccanico (somma di W * s sugli intervalli validi) / 0,24. Corsa con distanza (velocita' o posizione) e peso: 1 kcal/kg/km
    /// (4,184 kJ). Altrimenti Keytel dalla FC (kJ/min lordi: uomini -55,0969 + 0,6309 FC + 0,1988 peso + 0,2017 eta'; donne
    /// -20,4022 + 0,4472 FC - 0,1263 peso + 0,074 eta') meno il riposo di 1 kcal/kg/h, per intervallo e non sotto zero. Confidenza:
    /// potenza alta, ritmo media, Keytel bassa; per potenza e Keytel scende (copertura dei dati validi sul tempo non in pausa:
    /// &lt; 0,9 al massimo media, &lt; 0,5 bassa). Peso, eta' o sesso mancanti: <see cref="OmissionReasons.MissingThreshold"/>;
    /// nessun dato: il motivo del metodo primario dello sport (<see cref="OmissionReasons.MissingStream"/> senza FC).
    /// </summary>
    public static MetricResult<EstimateValue> ActivityEnergy(EnergyInput input)
    {
        var primaryReason = OmissionReasons.MissingStream;
        IReadOnlyList<Anomaly> primaryAnomalies = [];

        if (input.Sport == FormulaSport.Ride && input.PowerWatts is not null)
        {
            var anomalies = new AnomalyCollector();
            var (intervals, reason) = SeriesCleaner.Clean(input.TimeOffsetSeconds, input.PowerWatts, AnomalyRules.PowerMin, AnomalyRules.PowerMax, anomalies);
            if (intervals is not null)
            {
                var mechanicalKj = intervals.Sum(x => x.Value * x.Seconds) / 1000;
                var list = anomalies.ToList();
                return Done(
                    mechanicalKj / CyclingEfficiency,
                    MethodEnergyPower,
                    ["stream:power", "efficiency=0.24"],
                    CoverageConfidence(ConfidenceLevels.High, intervals.Sum(x => x.Seconds), input.TimeOffsetSeconds!, list),
                    [LimitIndicative, LimitEfficiencyAssumed, LimitNetEnergyApprox],
                    list);
            }

            primaryReason = reason!;
            primaryAnomalies = anomalies.ToList();
        }
        else if (input.Sport == FormulaSport.Run && (input.SpeedMetersPerSecond is not null || (input.Latitude is not null && input.Longitude is not null)))
        {
            var weightReason = CheckWeight(input.WeightKg);
            if (weightReason is not null)
            {
                primaryReason = weightReason;
            }
            else
            {
                var distance = Distance.Reconstruct(input.Sport, input.TimeOffsetSeconds, input.Latitude, input.Longitude, input.SpeedMetersPerSecond);
                if (!distance.IsOmitted)
                {
                    var km = distance.Value!.CumulativeMeters[^1] / 1000;
                    return Done(
                        RunNetKcalPerKgPerKm * input.WeightKg!.Value * km * KilojoulesPerKilocalorie,
                        MethodEnergyPace,
                        [$"distance-method={distance.Method}", "profile:weight"],
                        ConfidenceLevels.Medium,
                        [LimitIndicative, LimitPaceNoGrade, LimitNetEnergyApprox],
                        distance.Anomalies);
                }

                primaryReason = distance.OmissionReason!;
                primaryAnomalies = distance.Anomalies;
            }
        }

        return KeytelEnergy(input, primaryReason, primaryAnomalies);
    }

    private static MetricResult<EstimateValue> KeytelEnergy(EnergyInput input, string primaryReason, IReadOnlyList<Anomaly> primaryAnomalies)
    {
        if (input.HeartRate is null || input.HeartRate.Count == 0)
        {
            return Missing("none", primaryReason, primaryAnomalies);
        }

        var profileReason = CheckWeight(input.WeightKg) ?? CheckRange(input.AgeYears, MinAgeYears, MaxAgeYears) ?? (input.Sex is null ? OmissionReasons.MissingThreshold : null);
        var anomalies = new AnomalyCollector();
        var (intervals, reason) = SeriesCleaner.Clean(input.TimeOffsetSeconds, input.HeartRate, AnomalyRules.HeartRateMin, AnomalyRules.HeartRateMax, anomalies);
        var list = anomalies.ToList();
        var method = input.Sex == FormulaSex.Female ? MethodEnergyKeytelFemale : MethodEnergyKeytelMale;
        if (profileReason is not null)
        {
            return Missing(method, profileReason);
        }

        if (intervals is null)
        {
            return Missing(method, reason!, list);
        }

        var weight = input.WeightKg!.Value;
        var age = input.AgeYears!.Value;
        var restingKjPerMinute = RestingKcalPerKgPerHour * weight * KilojoulesPerKilocalorie / 60;
        var netKj = 0.0;
        foreach (var x in intervals)
        {
            var grossPerMinute = input.Sex == FormulaSex.Female
                ? -20.4022 + 0.4472 * x.Value - 0.1263 * weight + 0.074 * age
                : -55.0969 + 0.6309 * x.Value + 0.1988 * weight + 0.2017 * age;
            netKj += Math.Max(0, grossPerMinute - restingKjPerMinute) * x.Seconds / 60;
        }

        return Done(
            netKj,
            method,
            ["stream:heart-rate", "profile:weight", "profile:age", "profile:sex"],
            CoverageConfidence(ConfidenceLevels.Low, intervals.Sum(x => x.Seconds), input.TimeOffsetSeconds!, list),
            [LimitIndicative, LimitKeytelHeartRate, LimitNetEnergyApprox],
            list);
    }

    /// <summary>Abbassa la confidenza base se i dati validi coprono poco del tempo non in pausa: &lt; 0,9 al massimo media, &lt; 0,5 bassa.</summary>
    private static string CoverageConfidence(string baseLevel, double validSeconds, IReadOnlyList<double> times, IReadOnlyList<Anomaly> anomalies)
    {
        var pause = anomalies.Where(a => a.Kind == AnomalyKinds.Pause).Sum(a => a.AffectedSeconds);
        var total = times[^1] - times[0] - pause;
        var coverage = total > 0 ? validSeconds / total : 1;
        if (coverage < 0.5)
        {
            return ConfidenceLevels.Low;
        }

        if (coverage < 0.9 && baseLevel == ConfidenceLevels.High)
        {
            return ConfidenceLevels.Medium;
        }

        return baseLevel;
    }
}
