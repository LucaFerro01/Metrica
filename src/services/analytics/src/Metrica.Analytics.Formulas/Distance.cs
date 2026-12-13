namespace Metrica.Analytics.Formulas;

/// <summary>
/// Distanza cumulativa ricostruita: <see cref="CumulativeMeters"/> ha un valore per campione (0 al primo, mai decrescente) e
/// <see cref="SegmentIds"/> il numero del tratto continuo a cui il campione appartiene. Il tratto cambia dopo ogni intervallo
/// scartato (pausa, salto di posizione, istanti all'indietro, velocita' mancante o fuori scala): un record non lo attraversa.
/// </summary>
public sealed record DistanceSeries(IReadOnlyList<double> CumulativeMeters, IReadOnlyList<int> SegmentIds);

/// <summary>
/// Ricostruzione della distanza cumulativa (lo stream non la contiene).
/// </summary>
/// <remarks>
/// Ordine di preferenza: <c>haversine</c> dalla posizione, altrimenti <c>speed-integration</c> dalla velocita', altrimenti
/// omessa con <see cref="OmissionReasons.MissingDistance"/>. Regole comuni alle altre formule: nessun campionamento regolare
/// assunto (si usano gli scarti reali), scarto 0 = nessuna distanza e nessuna interruzione, scarto oltre
/// <see cref="AnomalyRules.MaxGapSeconds"/> = pausa (intervallo escluso), istanti all'indietro = intervallo scartato.
/// Con la velocita' il campione i vale fino al campione i+1 (tenuta a ordine zero). Le anomalie riportano solo tipo,
/// conteggio e istanti.
/// </remarks>
public static class Distance
{
    /// <summary>Raggio medio terrestre in metri (IUGG, R1 = (2a + b) / 3 = 6.371.008,8 m): l'errore della sfera sull'ellissoide e' sotto lo 0,5%.</summary>
    public const double EarthMeanRadiusMeters = 6_371_008.8;

    public const string MethodHaversine = "haversine";

    public const string MethodSpeedIntegration = "speed-integration";

    public static MetricResult<DistanceSeries> Reconstruct(
        FormulaSport sport,
        IReadOnlyList<double>? times,
        IReadOnlyList<double?>? latitude,
        IReadOnlyList<double?>? longitude,
        IReadOnlyList<double?>? speed)
    {
        const string none = "none";
        if (times is null || times.Count == 0)
        {
            return Result.Omitted<DistanceSeries>(none, OmissionReasons.MissingStream);
        }

        var n = times.Count;
        if ((latitude is not null && latitude.Count != n) || (longitude is not null && longitude.Count != n) || (speed is not null && speed.Count != n))
        {
            return Result.Omitted<DistanceSeries>(none, OmissionReasons.InvalidInput);
        }

        var maxSpeed = MaxSpeed(sport);
        var hasPosition = latitude is not null && longitude is not null && CountPairs(latitude, longitude) >= 2;
        var hasSpeed = speed is not null && speed.Any(s => s.HasValue);
        if (!hasPosition && !hasSpeed)
        {
            return Result.Omitted<DistanceSeries>(none, OmissionReasons.MissingDistance);
        }

        IReadOnlyList<Anomaly> positionAnomalies = [];
        if (hasPosition)
        {
            var collector = new AnomalyCollector();
            var (series, valid) = FromPosition(times, latitude!, longitude!, maxSpeed, collector);
            positionAnomalies = collector.ToList();
            if (valid > 0)
            {
                return Result.Ok(series, MethodHaversine, positionAnomalies);
            }
        }

        if (hasSpeed)
        {
            // Posizione presente ma senza alcun intervallo utilizzabile (tutto salti o pause): si ripiega sulla velocita'.
            var collector = new AnomalyCollector();
            var (series, valid) = FromSpeed(times, speed!, maxSpeed, collector);
            return valid > 0
                ? Result.Ok(series, MethodSpeedIntegration, collector.ToList())
                : Result.Omitted<DistanceSeries>(MethodSpeedIntegration, OmissionReasons.InsufficientData, collector.ToList());
        }

        return Result.Omitted<DistanceSeries>(MethodHaversine, OmissionReasons.InsufficientData, positionAnomalies);
    }

    /// <summary>Distanza sulla sfera tra due punti in gradi (formula dell'haversine, stabile anche per distanze piccole).</summary>
    public static double HaversineMeters(double lat1, double lon1, double lat2, double lon2)
    {
        const double toRadians = Math.PI / 180;
        var p1 = lat1 * toRadians;
        var p2 = lat2 * toRadians;
        var dp = p2 - p1;
        var dl = (lon2 - lon1) * toRadians;
        var a = Math.Pow(Math.Sin(dp / 2), 2) + Math.Cos(p1) * Math.Cos(p2) * Math.Pow(Math.Sin(dl / 2), 2);
        return 2 * EarthMeanRadiusMeters * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    /// <summary>Velocita' massima plausibile dello sport (m/s): oltre, uno spostamento tra due campioni e' un salto di posizione.</summary>
    internal static double MaxSpeed(FormulaSport sport) => sport switch
    {
        FormulaSport.Run => AnomalyRules.RunSpeedMax,
        FormulaSport.Swim => AnomalyRules.SwimSpeedMax,
        _ => AnomalyRules.RideSpeedMax,
    };

    private static int CountPairs(IReadOnlyList<double?> latitude, IReadOnlyList<double?> longitude)
    {
        var count = 0;
        for (var i = 0; i < latitude.Count; i++)
        {
            if (latitude[i].HasValue && longitude[i].HasValue)
            {
                count++;
            }
        }

        return count;
    }

    private static bool IsValidCoordinate(double lat, double lon) =>
        !double.IsNaN(lat) && !double.IsNaN(lon) && lat is >= -90 and <= 90 && lon is >= -180 and <= 180;

    /// <summary>
    /// Haversine tra campioni con posizione valida consecutivi. Un campione senza posizione (o con una non valida) e' saltato e
    /// la distanza si misura dal precedente valido; coordinate non valide (NaN, fuori intervallo) sono anomalia
    /// <see cref="AnomalyKinds.PositionJump"/>; se la velocita' implicita supera il massimo dello sport l'intervallo e' scartato
    /// (stessa anomalia) e il punto e' scartato senza interrompere il tratto: il riferimento resta l'ultimo punto buono.
    /// </summary>
    private static (DistanceSeries Series, int Valid) FromPosition(
        IReadOnlyList<double> times, IReadOnlyList<double?> latitude, IReadOnlyList<double?> longitude, double maxSpeed, AnomalyCollector anomalies)
    {
        var n = times.Count;
        var cumulative = new double[n];
        var segments = new int[n];
        var running = 0.0;
        var segment = 0;
        var valid = 0;
        int? last = null;
        for (var i = 0; i < n; i++)
        {
            if (latitude[i] is { } lat && longitude[i] is { } lon)
            {
                if (!IsValidCoordinate(lat, lon))
                {
                    anomalies.Add(AnomalyKinds.PositionJump, times[i], 0);
                }
                else if (last is not { } l)
                {
                    last = i;
                }
                else
                {
                    var dt = times[i] - times[l];
                    if (double.IsNaN(dt) || dt < 0)
                    {
                        anomalies.Add(AnomalyKinds.TimeNotMonotonic, times[l], 0);
                        segment++;
                        last = i;
                    }
                    else if (dt > AnomalyRules.MaxGapSeconds)
                    {
                        // La pausa e' sempre segnalata. Se e' breve e la posizione e' plausibile il tratto prosegue (la
                        // distanza e' lo spostamento in linea retta, ~0 se fermo); altrimenti si interrompe.
                        anomalies.Add(AnomalyKinds.Pause, times[l], dt);
                        var meters = HaversineMeters(latitude[l]!.Value, longitude[l]!.Value, lat, lon);
                        if (dt <= AnomalyRules.MaxRecordBridgeSeconds && meters / dt <= maxSpeed)
                        {
                            running += meters;
                            valid++;
                        }
                        else
                        {
                            segment++;
                        }

                        last = i;
                    }
                    else if (dt > 0)
                    {
                        var meters = HaversineMeters(latitude[l]!.Value, longitude[l]!.Value, lat, lon);
                        if (meters / dt > maxSpeed)
                        {
                            // Punto spurio (salto del GPS): scartato senza interrompere il tratto. Il riferimento resta l'ultimo
                            // punto buono, cosi' il campione successivo credibile misura la distanza anche sull'intervallo del
                            // salto; se il segnale non rientra entro MaxGapSeconds scatta la pausa e il tratto si interrompe.
                            anomalies.Add(AnomalyKinds.PositionJump, times[i], 0);
                        }
                        else
                        {
                            running += meters;
                            valid++;
                            last = i;
                        }
                    }
                }
            }

            cumulative[i] = running;
            segments[i] = segment;
        }

        return (new DistanceSeries(cumulative, segments), valid);
    }

    /// <summary>Somma velocita' x scarto di tempo reale per intervallo; un intervallo senza velocita' o scartato interrompe il tratto.</summary>
    private static (DistanceSeries Series, int Valid) FromSpeed(
        IReadOnlyList<double> times, IReadOnlyList<double?> speed, double maxSpeed, AnomalyCollector anomalies)
    {
        var n = times.Count;
        var cumulative = new double[n];
        var segments = new int[n];
        var running = 0.0;
        var segment = 0;
        var valid = 0;
        for (var i = 0; i < n - 1; i++)
        {
            var dt = times[i + 1] - times[i];
            if (double.IsNaN(dt) || dt < 0)
            {
                anomalies.Add(AnomalyKinds.TimeNotMonotonic, times[i], 0);
                segment++;
            }
            else if (dt == 0)
            {
                // Stesso istante ripetuto: nessuna durata, nessuna distanza, nessuna interruzione.
            }
            else if (dt > AnomalyRules.MaxGapSeconds)
            {
                anomalies.Add(AnomalyKinds.Pause, times[i], dt);
                segment++;
            }
            else if (speed[i] is not { } v)
            {
                segment++;
            }
            else if (double.IsNaN(v) || double.IsInfinity(v) || v < 0 || v > maxSpeed)
            {
                anomalies.Add(AnomalyKinds.OutOfRange, times[i], dt);
                segment++;
            }
            else
            {
                running += v * dt;
                valid++;
            }

            cumulative[i + 1] = running;
            segments[i + 1] = segment;
        }

        return (new DistanceSeries(cumulative, segments), valid);
    }
}
