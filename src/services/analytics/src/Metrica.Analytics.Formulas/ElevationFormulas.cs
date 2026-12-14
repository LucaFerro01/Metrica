namespace Metrica.Analytics.Formulas;

/// <summary>Dislivello positivo e negativo in metri.</summary>
public sealed record ElevationValue(double GainMeters, double LossMeters);

/// <summary>
/// Dislivello dalla serie di quota con trattamento dei salti (REQ-013).
/// </summary>
/// <remarks>
/// Regola: tra due quote valide consecutive la differenza conta come salita o discesa; se supera
/// <see cref="AnomalyRules.MaxVerticalSpeed"/> per i secondi trascorsi (almeno 1) e' un salto di quota (baro o GPS) e la
/// differenza NON conta, mentre la quota successiva diventa il nuovo riferimento. Una differenza attraverso una pausa
/// (scarto oltre <see cref="AnomalyRules.MaxGapSeconds"/>) non conta ed e' indicata come pausa. Le quote fuori scala sono
/// scartate. Nessuna soglia di rumore ne' livellamento: sul rumore del GPS il dislivello e' sovrastimato (documentato).
/// </remarks>
public static class ElevationFormulas
{
    public static MetricResult<ElevationValue> Gain(IReadOnlyList<double>? times, IReadOnlyList<double?>? altitude)
    {
        const string method = "elevation-gain-raw";
        if (times is null || altitude is null || times.Count == 0 || altitude.Count == 0)
        {
            return Result.Omitted<ElevationValue>(method, OmissionReasons.MissingStream);
        }

        if (times.Count != altitude.Count)
        {
            return Result.Omitted<ElevationValue>(method, OmissionReasons.InvalidInput);
        }

        var anomalies = new AnomalyCollector();
        double gain = 0, loss = 0;
        double? previousTime = null, previousAltitude = null;
        var anyValue = false;
        for (var i = 0; i < times.Count; i++)
        {
            if (altitude[i] is not { } a)
            {
                continue;
            }

            anyValue = true;
            if (double.IsNaN(a) || a < AnomalyRules.AltitudeMin || a > AnomalyRules.AltitudeMax)
            {
                anomalies.Add(AnomalyKinds.OutOfRange, times[i], 0);
                continue;
            }

            if (previousTime is { } t0 && previousAltitude is { } a0)
            {
                var dt = times[i] - t0;
                var delta = a - a0;
                if (dt < 0 || double.IsNaN(dt))
                {
                    anomalies.Add(AnomalyKinds.TimeNotMonotonic, t0, 0);
                }
                else if (dt > AnomalyRules.MaxGapSeconds)
                {
                    anomalies.Add(AnomalyKinds.Pause, t0, dt);
                }
                else if (Math.Abs(delta) > AnomalyRules.MaxVerticalSpeed * Math.Max(dt, 1))
                {
                    anomalies.Add(AnomalyKinds.AltitudeJump, t0, dt);
                }
                else if (delta > 0)
                {
                    gain += delta;
                }
                else
                {
                    loss -= delta;
                }
            }

            previousTime = times[i];
            previousAltitude = a;
        }

        return anyValue
            ? Result.Ok(new ElevationValue(gain, loss), method, anomalies.ToList())
            : Result.Omitted<ElevationValue>(method, OmissionReasons.MissingStream, anomalies.ToList());
    }
}
