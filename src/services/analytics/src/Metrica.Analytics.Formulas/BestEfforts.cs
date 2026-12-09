namespace Metrica.Analytics.Formulas;

/// <summary>Tipo di record (colonna <c>kind</c> di <c>best_efforts</c>).</summary>
public static class RecordKinds
{
    /// <summary>Potenza media migliore su una durata (watt).</summary>
    public const string Power = "power";

    /// <summary>Miglior tempo su una distanza (secondi).</summary>
    public const string Time = "time";
}

/// <summary>
/// Valore di un record (watt medi o secondi) e indici dei campioni della finestra: <see cref="StartIndex"/> e' l'ultimo
/// campione non successivo all'inizio, <see cref="EndIndex"/> il primo non precedente alla fine.
/// </summary>
public sealed record BestEffortValue(double Value, int StartIndex, int EndIndex);

/// <summary>Un record con la sua chiave stabile (<c>kind</c>, <c>window_key</c>, al massimo 16 caratteri) e il risultato, omesso con motivo se manca il dato.</summary>
public sealed record BestEffort(string Kind, string WindowKey, MetricResult<BestEffortValue> Result);

/// <summary>
/// Curve di miglior sforzo (REQ-014): potenza media migliore (bici) e miglior tempo su distanza (corsa, nuoto) con finestra
/// scorrevole sulla serie.
/// </summary>
/// <remarks>
/// Regola delle pause (coerente con le altre formule): una finestra e' sempre fatta di tempo continuo e valido. Non attraversa
/// una pausa (scarto oltre <see cref="AnomalyRules.MaxGapSeconds"/>), istanti all'indietro, un valore mancante o fuori scala
/// ne' un salto di posizione: il tempo di pausa non e' mai tempo di sforzo, e un record di 20 minuti non si compone di due
/// tratti separati. Scarto 0: nessuna durata e nessuna interruzione. Il campionamento puo' essere irregolare (si usano gli
/// scarti reali). La parita' si risolve col primo istante.
/// </remarks>
public static class BestEfforts
{
    private const double Epsilon = 1e-9;

    private static readonly (string Key, double Seconds)[] PowerWindows =
    [
        ("5s", 5), ("1min", 60), ("5min", 300), ("20min", 1200), ("60min", 3600),
    ];

    private static readonly (string Key, double Meters)[] RunWindows =
    [
        ("1km", 1000), ("5km", 5000), ("10km", 10_000), ("half", 21_097.5), ("marathon", 42_195),
    ];

    private static readonly (string Key, double Meters)[] SwimWindows =
    [
        ("100m", 100), ("400m", 400), ("1500m", 1500),
    ];

    /// <summary>
    /// Record dello sport: bici = potenza (5 s, 1, 5, 20, 60 min), corsa = tempo su 1 km, 5 km, 10 km, mezza (21097,5 m) e maratona
    /// (42195 m), nuoto = tempo su 100 m, 400 m e 1500 m; altri sport nessun record. I record su distanza usano la distanza
    /// ricostruita da <see cref="Distance"/> (posizione, poi velocita'); se manca, ogni record e' omesso col motivo.
    /// </summary>
    public static IReadOnlyList<BestEffort> Compute(
        FormulaSport sport,
        IReadOnlyList<double>? times,
        IReadOnlyList<double?>? power,
        IReadOnlyList<double?>? latitude,
        IReadOnlyList<double?>? longitude,
        IReadOnlyList<double?>? speed)
    {
        switch (sport)
        {
            case FormulaSport.Ride:
                return Power(times, power);
            case FormulaSport.Run:
                return FastestTimes(RunWindows, Distance.Reconstruct(sport, times, latitude, longitude, speed), times);
            case FormulaSport.Swim:
                return FastestTimes(SwimWindows, Distance.Reconstruct(sport, times, latitude, longitude, speed), times);
            default:
                return [];
        }
    }

    /// <summary>Potenza media migliore a 5 s, 1, 5, 20 e 60 minuti: media pesata sul tempo su finestre continue, calcolo esatto sul segnale a tratti costanti.</summary>
    public static IReadOnlyList<BestEffort> Power(IReadOnlyList<double>? times, IReadOnlyList<double?>? power) =>
        Power(times, power, windowKeys: null);

    /// <summary>
    /// Come <see cref="Power(IReadOnlyList{double}?, IReadOnlyList{double?}?)"/> ma calcola solo le finestre indicate
    /// (<paramref name="windowKeys"/>: "5s", "1min", "5min", "20min", "60min"; <c>null</c> = tutte), nell'ordine canonico.
    /// Il valore di ogni finestra non dipende dalle altre.
    /// </summary>
    public static IReadOnlyList<BestEffort> Power(
        IReadOnlyList<double>? times, IReadOnlyList<double?>? power, IReadOnlyCollection<string>? windowKeys)
    {
        const string method = "best-power-sliding-window";
        var anomalies = new AnomalyCollector();
        var (segments, reason) = BuildPowerSegments(times, power, anomalies);
        var list = anomalies.ToList();
        var records = new List<BestEffort>(PowerWindows.Length);
        foreach (var (key, seconds) in PowerWindows)
        {
            if (windowKeys is not null && !windowKeys.Contains(key))
            {
                continue;
            }

            if (segments is null)
            {
                records.Add(new BestEffort(RecordKinds.Power, key, Result.Omitted<BestEffortValue>(method, reason!, list)));
                continue;
            }

            var best = BestPowerWindow(segments, seconds);
            records.Add(new BestEffort(
                RecordKinds.Power,
                key,
                best is null
                    ? Result.Omitted<BestEffortValue>(method, OmissionReasons.InsufficientData, list)
                    : Result.Ok(best, method, list)));
        }

        return records;
    }

    private static List<BestEffort> FastestTimes(
        (string Key, double Meters)[] windows, MetricResult<DistanceSeries> distance, IReadOnlyList<double>? times)
    {
        const string method = "best-time-sliding-window";
        var records = new List<BestEffort>(windows.Length);
        foreach (var (key, meters) in windows)
        {
            if (distance.IsOmitted || times is null)
            {
                records.Add(new BestEffort(
                    RecordKinds.Time,
                    key,
                    Result.Omitted<BestEffortValue>(method, distance.OmissionReason ?? OmissionReasons.MissingDistance, distance.Anomalies)));
                continue;
            }

            var best = FastestTime(times, distance.Value!, meters);
            records.Add(new BestEffort(
                RecordKinds.Time,
                key,
                best is null
                    ? Result.Omitted<BestEffortValue>(method, OmissionReasons.InsufficientData, distance.Anomalies)
                    : Result.Ok(best, method, distance.Anomalies)));
        }

        return records;
    }

    // ------------------------------------------------------------------ Tempo su distanza

    /// <summary>
    /// Tempo minimo per coprire <paramref name="meters"/> dentro un tratto continuo: per ogni campione di partenza la fine e' il
    /// primo campione in cui la distanza raggiunge il valore, con interpolazione lineare nell'ultimo intervallo (distanza
    /// costante tra due campioni). Gli inizi sono i campioni: con campionamento fitto l'errore e' sotto lo scarto di tempo.
    /// </summary>
    private static BestEffortValue? FastestTime(IReadOnlyList<double> times, DistanceSeries series, double meters)
    {
        var cum = series.CumulativeMeters;
        var seg = series.SegmentIds;
        var n = cum.Count;
        BestEffortValue? best = null;
        var start = 0;
        while (start < n)
        {
            var end = start;
            while (end + 1 < n && seg[end + 1] == seg[start])
            {
                end++;
            }

            var j = start;
            for (var i = start; i <= end; i++)
            {
                if (j < i)
                {
                    j = i;
                }

                while (j <= end && cum[j] - cum[i] < meters - Epsilon)
                {
                    j++;
                }

                if (j > end)
                {
                    break;
                }

                var target = cum[i] + meters;
                var tEnd = times[j];
                if (j > i && cum[j] - cum[j - 1] > 0 && cum[j] > target + Epsilon)
                {
                    tEnd = times[j - 1] + (target - cum[j - 1]) / (cum[j] - cum[j - 1]) * (times[j] - times[j - 1]);
                }

                var duration = tEnd - times[i];
                if (best is null || duration < best.Value - Epsilon)
                {
                    best = new BestEffortValue(duration, i, j);
                }
            }

            start = end + 1;
        }

        return best;
    }

    // ------------------------------------------------------------------ Potenza

    /// <summary>Tratto continuo: istanti dei confini, energia cumulata (W x s) ai confini e indice del campione di ogni confine.</summary>
    private sealed record PowerSegment(double[] Times, double[] Energy, int[] SampleIndex);

    private static (List<PowerSegment>? Segments, string? Reason) BuildPowerSegments(
        IReadOnlyList<double>? times, IReadOnlyList<double?>? power, AnomalyCollector anomalies)
    {
        if (times is null || power is null || times.Count == 0 || power.Count == 0)
        {
            return (null, OmissionReasons.MissingStream);
        }

        if (times.Count != power.Count)
        {
            return (null, OmissionReasons.InvalidInput);
        }

        if (!power.Any(p => p.HasValue))
        {
            return (null, OmissionReasons.MissingStream);
        }

        var segments = new List<PowerSegment>();
        List<double> t = [];
        List<double> e = [];
        List<int> idx = [];

        void Flush()
        {
            if (t.Count >= 2)
            {
                segments.Add(new PowerSegment([.. t], [.. e], [.. idx]));
            }

            t.Clear();
            e.Clear();
            idx.Clear();
        }

        for (var i = 0; i < times.Count - 1; i++)
        {
            var dt = times[i + 1] - times[i];
            if (double.IsNaN(dt) || dt < 0)
            {
                anomalies.Add(AnomalyKinds.TimeNotMonotonic, times[i], 0);
                Flush();
            }
            else if (dt == 0)
            {
                // Stesso istante ripetuto: nessuna durata e nessuna interruzione.
            }
            else if (dt > AnomalyRules.MaxGapSeconds)
            {
                anomalies.Add(AnomalyKinds.Pause, times[i], dt);
                Flush();
            }
            else if (power[i] is not { } p)
            {
                Flush();
            }
            else if (double.IsNaN(p) || double.IsInfinity(p) || p < AnomalyRules.PowerMin || p > AnomalyRules.PowerMax)
            {
                anomalies.Add(AnomalyKinds.OutOfRange, times[i], dt);
                Flush();
            }
            else
            {
                if (t.Count == 0)
                {
                    t.Add(times[i]);
                    e.Add(0);
                    idx.Add(i);
                }

                t.Add(times[i + 1]);
                e.Add(e[^1] + p * dt);
                idx.Add(i + 1);
            }
        }

        Flush();
        return segments.Count == 0 ? (null, OmissionReasons.InsufficientData) : (segments, null);
    }

    /// <summary>
    /// Massimo della media su finestre di durata <paramref name="window"/>. La media in funzione dell'inizio e' lineare a tratti
    /// con cambi di pendenza solo quando l'inizio o la fine toccano un confine: basta provare gli inizi nei confini e
    /// (confine - finestra), cosi' il risultato e' esatto.
    /// </summary>
    private static BestEffortValue? BestPowerWindow(List<PowerSegment> segments, double window)
    {
        // Gli indici si calcolano una sola volta, per il vincitore (O(log n)), non a ogni nuovo massimo.
        PowerSegment? bestSegment = null;
        var bestStart = 0.0;
        var bestValue = 0.0;
        foreach (var s in segments)
        {
            var first = s.Times[0];
            var last = s.Times[^1];
            if (last - first < window - Epsilon)
            {
                continue;
            }

            // Candidati = confini e (confine - finestra): due sequenze gia' crescenti, fuse in modo lineare (a parita' vale il
            // primo istante, perche' il massimo cambia solo se strettamente maggiore).
            var t = s.Times;
            int a = 0, b = 0;
            while (a < t.Length || b < t.Length)
            {
                double start;
                if (b >= t.Length || (a < t.Length && t[a] <= t[b] - window))
                {
                    start = t[a++];
                }
                else
                {
                    start = t[b++] - window;
                }

                if (start < first - Epsilon || start + window > last + Epsilon)
                {
                    continue;
                }

                var average = (EnergyAt(s, Math.Min(start + window, last)) - EnergyAt(s, Math.Max(start, first))) / window;
                if (bestSegment is null || average > bestValue + Epsilon)
                {
                    bestSegment = s;
                    bestStart = start;
                    bestValue = average;
                }
            }
        }

        return bestSegment is null
            ? null
            : new BestEffortValue(bestValue, StartIndexOf(bestSegment, bestStart), EndIndexOf(bestSegment, bestStart + window));
    }

    private static double EnergyAt(PowerSegment s, double time)
    {
        var k = Array.BinarySearch(s.Times, time);
        if (k >= 0)
        {
            return s.Energy[k];
        }

        var hi = ~k;
        var lo = hi - 1;
        var fraction = (time - s.Times[lo]) / (s.Times[hi] - s.Times[lo]);
        return s.Energy[lo] + fraction * (s.Energy[hi] - s.Energy[lo]);
    }

    // Ricerca binaria sui confini (istanti strettamente crescenti nel tratto): ultimo confine non successivo all'inizio.
    private static int StartIndexOf(PowerSegment s, double start)
    {
        var k = Array.BinarySearch(s.Times, start + Epsilon);
        if (k < 0)
        {
            k = Math.Max(~k - 1, 0);
        }

        return s.SampleIndex[k];
    }

    // Primo confine non precedente alla fine.
    private static int EndIndexOf(PowerSegment s, double end)
    {
        var k = Array.BinarySearch(s.Times, end - Epsilon);
        if (k < 0)
        {
            k = Math.Min(~k, s.Times.Length - 1);
        }

        return s.SampleIndex[k];
    }
}
