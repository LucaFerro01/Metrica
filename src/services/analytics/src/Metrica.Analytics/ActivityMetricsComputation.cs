using System.Text.Json;
using Metrica.Analytics.Formulas;
using FormulaBestEffort = Metrica.Analytics.Formulas.BestEffort;

namespace Metrica.Analytics;

/// <summary>Risultato del calcolo di un'attivita': la riga di metriche e i record da scrivere (solo quelli non omessi).</summary>
internal sealed record ComputedMetrics(ActivityMetric Metric, IReadOnlyList<BestEffort> BestEfforts);

/// <summary>Tempo nelle zone di una metrica come salvato in <c>zone_seconds</c>: metodo, limiti superiori delle zone (tutte tranne l'ultima), secondi per zona e totale.</summary>
internal sealed record ZoneEntry(string Method, double[] Limits, double[] Seconds, double TotalSeconds);

/// <summary>Anomalia come salvata in <c>anomalies</c>: stream da cui viene, tipo, conteggio, primo e ultimo istante e tempo coinvolto. Nessun valore misurato.</summary>
internal sealed record AnomalyEntry(string Stream, string Kind, int Count, double FirstOffsetSeconds, double LastOffsetSeconds, double AffectedSeconds);

/// <summary>
/// Il calcolo puro delle metriche di un'attivita' (nessun accesso al database): mappa la copia dello stream, il profilo in vigore e i
/// limiti di zona dell'utente sui tipi della libreria <c>Metrica.Analytics.Formulas</c> e ne compone le formule.
/// </summary>
/// <remarks>
/// <para><b>Omissioni.</b> <c>omitted</c> e' un oggetto JSON <c>chiave -> motivo</c> con le chiavi <c>tss</c>, <c>tss.primary</c> (metodo
/// primario omesso quando il carico ripiega sulla FC), <c>intensity_factor</c>, <c>normalized_power</c> (bici), <c>pace_per_100m</c>
/// (nuoto), <c>vo2max</c> (corsa e bici), <c>energy</c>, <c>zones.&lt;metrica&gt;</c> e <c>record.&lt;tipo&gt;.&lt;finestra&gt;</c>. Una metrica
/// che lo sport non prevede (la potenza nella corsa) non compare: non e' omessa, non esiste. I motivi sono i codici di
/// <see cref="OmissionReasons"/>; mai valori.</para>
/// <para><b>Zone.</b> Predefinite dalle soglie in vigore, oppure con i limiti sostituiti dall'utente. I limiti sostitutivi dei ritmi sono in
/// secondi al km (corsa) o ogni 100 m (nuoto): si convertono in velocita' (m/s) e si ordinano in senso crescente, come richiede la libreria.
/// Con limiti sostitutivi le soglie non servono: il modello predefinito e' usato solo per numero e nomi delle zone.</para>
/// <para><b>Anomalie.</b> Si raccolgono da zone, carico, record e dislivello; la stessa anomalia dello stesso stream, rilevata da piu'
/// formule che ripuliscono la stessa serie, e' riportata una sola volta. Il dislivello non si salva (la colonna dell'attivita' e' quella
/// della fonte): lo si calcola per segnalare i salti di quota.</para>
/// </remarks>
internal static class ActivityMetricsComputation
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static ComputedMetrics Compute(
        StoredActivity activity,
        ProfileInForce profile,
        IReadOnlyDictionary<string, double[]> zoneOverrides,
        int algorithmVersion,
        DateTimeOffset computedAt)
    {
        var sport = ToFormulaSport(activity.Sport);
        var day = DateOnly.FromDateTime(activity.StartTime.UtcDateTime);
        IReadOnlyList<double> times = activity.TimeOffsetSeconds;
        var omitted = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var anomalies = new AnomalyAggregator();

        var hrMax = profile.Number(ProfileKinds.HeartRateMax);
        var hrRest = profile.Number(ProfileKinds.HeartRateRest);
        var ftp = profile.Number(ProfileKinds.Ftp);
        var runThreshold = profile.Number(ProfileKinds.RunThresholdPace);
        var css = profile.Number(ProfileKinds.Css);
        var weight = profile.Number(ProfileKinds.Weight);
        var sex = profile.Sex;
        var age = profile.AgeYearsAt(day);

        var zones = ComputeZones(activity, sport, times, profile, zoneOverrides, omitted, anomalies);

        // Carico: il metodo primario dello sport, con ripiego sulla FC.
        var load = LoadFormulas.Compute(new LoadInput(
            sport, times, activity.PowerWatts, activity.HeartRate, activity.SpeedMps,
            ftp, PaceSeconds(runThreshold, 1000), PaceSeconds(css, 100), hrMax, hrRest, sex));
        double? tss = null, intensity = null, normalizedPower = null;
        string? tssMethod = null;
        if (load.IsOmitted)
        {
            omitted["tss"] = load.OmissionReason!;
            anomalies.Add(PrimaryStream(sport), load.Anomalies);
            if (sport is FormulaSport.Ride or FormulaSport.Run or FormulaSport.Swim)
            {
                omitted["intensity_factor"] = load.OmissionReason!;
            }
        }
        else
        {
            var value = load.Value!;
            tss = value.Tss;
            tssMethod = MethodCodes.Encode(load.Method);
            intensity = value.IntensityFactor;
            normalizedPower = value.NormalizedPower;
            anomalies.Add(load.Method.StartsWith("hr-", StringComparison.Ordinal) ? "heart_rate" : PrimaryStream(sport), load.Anomalies);
            if (value.PrimaryOmittedReason is { } primary)
            {
                omitted["tss.primary"] = primary;
                if (sport is FormulaSport.Ride or FormulaSport.Run or FormulaSport.Swim)
                {
                    omitted["intensity_factor"] = primary;
                }
            }
        }

        if (sport == FormulaSport.Ride && normalizedPower is null)
        {
            // La NP non dipende dall'FTP: si calcola anche quando manca la soglia.
            var np = LoadFormulas.NormalizedPower(times, activity.PowerWatts);
            if (np.IsOmitted)
            {
                omitted["normalized_power"] = np.OmissionReason!;
            }
            else
            {
                normalizedPower = np.Value;
            }
        }

        double? pace100 = null;
        if (sport == FormulaSport.Swim)
        {
            var pace = LoadFormulas.PacePer100m(sport, activity.DistanceMeters, activity.MovingSeconds);
            if (pace.IsOmitted)
            {
                omitted["pace_per_100m"] = pace.OmissionReason!;
            }
            else
            {
                pace100 = pace.Value;
            }
        }

        // Campioni per le stime (DEC-016).
        double? vo2 = null;
        string? vo2Method = null;
        if (sport is FormulaSport.Ride or FormulaSport.Run)
        {
            var sample = Estimates.Vo2maxSample(new Vo2maxInput(sport, times, activity.SpeedMps, activity.HeartRate, activity.PowerWatts, weight, hrRest, hrMax));
            if (sample.IsOmitted)
            {
                omitted["vo2max"] = sample.OmissionReason!;
            }
            else
            {
                vo2 = sample.Value!.Value;
                vo2Method = MethodCodes.Encode(sample.Method);
            }
        }

        double? energy = null;
        string? energyMethod = null;
        var energyResult = Estimates.ActivityEnergy(new EnergyInput(
            sport, times, activity.PowerWatts, activity.SpeedMps, activity.Latitude, activity.Longitude, activity.HeartRate, weight, age, sex));
        if (energyResult.IsOmitted)
        {
            omitted["energy"] = energyResult.OmissionReason!;
        }
        else
        {
            energy = energyResult.Value!.Value;
            energyMethod = MethodCodes.Encode(energyResult.Method);
        }

        if (activity.AltitudeMeters is not null)
        {
            anomalies.Add("altitude", ElevationFormulas.Gain(times, activity.AltitudeMeters).Anomalies);
        }

        var efforts = ComputeBestEfforts(activity, sport, times, omitted, anomalies);

        var metric = new ActivityMetric
        {
            ActivityId = activity.Id,
            UserId = activity.UserId,
            AlgorithmVersion = algorithmVersion,
            ComputedAt = computedAt,
            Day = day,
            Sport = activity.Sport,
            Tss = tss,
            TssMethod = tssMethod,
            NormalizedPower = normalizedPower,
            IntensityFactor = intensity,
            PacePer100m = pace100,
            Vo2maxSample = vo2,
            Vo2maxMethod = vo2Method,
            EnergyKj = energy,
            EnergyMethod = energyMethod,
            ZoneSeconds = JsonSerializer.Serialize(zones, Json),
            Omitted = JsonSerializer.Serialize(omitted, Json),
            Anomalies = JsonSerializer.Serialize(anomalies.ToList(), Json),
        };
        return new ComputedMetrics(metric, efforts);
    }

    private static SortedDictionary<string, ZoneEntry> ComputeZones(
        StoredActivity activity,
        FormulaSport sport,
        IReadOnlyList<double> times,
        ProfileInForce profile,
        IReadOnlyDictionary<string, double[]> overrides,
        SortedDictionary<string, string> omitted,
        AnomalyAggregator anomalies)
    {
        var result = new SortedDictionary<string, ZoneEntry>(StringComparer.Ordinal);
        foreach (var metric in MetricsOf(sport))
        {
            var (values, stream) = metric switch
            {
                ZoneMetrics.HeartRate => (activity.HeartRate, "heart_rate"),
                ZoneMetrics.Power => (activity.PowerWatts, "power"),
                _ => (activity.SpeedMps, "speed"),
            };

            // Prima lo stream: un'attivita' senza stream dice "missing-stream" anche quando manca pure la soglia.
            if (times.Count == 0 || values is null || !values.Any(v => v.HasValue))
            {
                omitted["zones." + metric] = OmissionReasons.MissingStream;
                continue;
            }

            var model = BuildModel(metric, profile, overrides);
            if (model.IsOmitted)
            {
                omitted["zones." + metric] = model.OmissionReason!;
                continue;
            }

            var inZones = Zones.TimeInZones(model.Value!, times, values);
            anomalies.Add(stream, inZones.Anomalies);
            if (inZones.IsOmitted)
            {
                omitted["zones." + metric] = inZones.OmissionReason!;
                continue;
            }

            result[metric] = new ZoneEntry(
                model.Method,
                [.. model.Value!.Bands.Where(b => b.UpperBound.HasValue).Select(b => b.UpperBound!.Value)],
                [.. inZones.Value!.SecondsPerZone],
                inZones.Value.TotalSeconds);
        }

        return result;
    }

    /// <summary>Le metriche di zona che lo sport prevede: la FC sempre, in piu' potenza (bici) o ritmo (corsa, nuoto).</summary>
    private static string[] MetricsOf(FormulaSport sport) => sport switch
    {
        FormulaSport.Ride => [ZoneMetrics.HeartRate, ZoneMetrics.Power],
        FormulaSport.Run => [ZoneMetrics.HeartRate, ZoneMetrics.RunPace],
        FormulaSport.Swim => [ZoneMetrics.HeartRate, ZoneMetrics.SwimPace],
        _ => [ZoneMetrics.HeartRate],
    };

    internal static MetricResult<ZoneModel> BuildModel(string metric, ProfileInForce profile, IReadOnlyDictionary<string, double[]> overrides)
    {
        var baseModel = metric switch
        {
            ZoneMetrics.HeartRate => Zones.HeartRate(profile.Number(ProfileKinds.HeartRateMax), profile.Number(ProfileKinds.HeartRateRest)),
            ZoneMetrics.Power => Zones.Power(profile.Number(ProfileKinds.Ftp)),
            ZoneMetrics.RunPace => Zones.RunPace(PaceSeconds(profile.Number(ProfileKinds.RunThresholdPace), 1000)),
            _ => Zones.SwimPace(PaceSeconds(profile.Number(ProfileKinds.Css), 100)),
        };
        if (!overrides.TryGetValue(metric, out var limits))
        {
            return baseModel;
        }

        // Limiti sostituiti dall'utente: le soglie non servono, il modello predefinito da' solo numero e nomi delle zone.
        var template = baseModel.IsOmitted ? Template(metric) : baseModel.Value!;
        double[] converted = metric switch
        {
            ZoneMetrics.RunPace => ToSortedSpeeds(limits, 1000),
            ZoneMetrics.SwimPace => ToSortedSpeeds(limits, 100),
            _ => limits,
        };
        return Zones.WithCustomLimits(template, converted);
    }

    /// <summary>Modello con soglie fittizie e valide: serve solo per numero e nomi delle zone quando i limiti li dice l'utente.</summary>
    internal static ZoneModel Template(string metric) => metric switch
    {
        ZoneMetrics.HeartRate => Zones.HeartRate(200, 100).Value!,
        ZoneMetrics.Power => Zones.Power(100).Value!,
        ZoneMetrics.RunPace => Zones.RunPace(300).Value!,
        _ => Zones.SwimPace(100).Value!,
    };

    /// <summary>Secondi per unita' di distanza -> velocita' in m/s, in ordine crescente; un limite non positivo o non finito resta non valido (NaN) e la libreria lo rifiuta.</summary>
    private static double[] ToSortedSpeeds(double[] secondsPerUnit, double meters)
    {
        var speeds = secondsPerUnit.Select(s => double.IsFinite(s) && s > 0 ? meters / s : double.NaN).ToArray();
        Array.Sort(speeds);
        return speeds;
    }

    /// <summary>
    /// Velocita' del profilo (m/s) -> ritmo in secondi per <paramref name="meters"/>, come lo vogliono le formule. Un valore non positivo
    /// o non finito diventa 0 (la libreria lo giudica soglia non valida); l'assenza resta assenza.
    /// </summary>
    private static double? PaceSeconds(double? speed, double meters) =>
        speed is not { } v ? null : double.IsFinite(v) && v > 0 ? meters / v : 0;

    private static IReadOnlyList<BestEffort> ComputeBestEfforts(
        StoredActivity activity, FormulaSport sport, IReadOnlyList<double> times, SortedDictionary<string, string> omitted, AnomalyAggregator anomalies)
    {
        var records = BestEfforts.Compute(sport, times, activity.PowerWatts, activity.Latitude, activity.Longitude, activity.SpeedMps);

        // Etichetta delle anomalie dei record su distanza: dipende da come la distanza e' stata davvero ricostruita (posizione, poi
        // velocita'), non da quali colonne esistono. Ricostruzione rapida e deterministica, la stessa usata dai record.
        var distanceSource = "speed";
        if (sport is FormulaSport.Run or FormulaSport.Swim)
        {
            var distance = Distance.Reconstruct(sport, times, activity.Latitude, activity.Longitude, activity.SpeedMps);
            distanceSource = distance.Method == Distance.MethodHaversine ? "position" : "speed";
        }

        var written = new List<BestEffort>(records.Count);
        foreach (FormulaBestEffort record in records)
        {
            anomalies.Add(
                record.Kind == RecordKinds.Power ? "power" : distanceSource,
                record.Result.Anomalies);
            if (record.Result.IsOmitted)
            {
                omitted[$"record.{record.Kind}.{record.WindowKey}"] = record.Result.OmissionReason!;
                continue;
            }

            written.Add(new BestEffort
            {
                ActivityId = activity.Id,
                Kind = record.Kind,
                WindowKey = record.WindowKey,
                UserId = activity.UserId,
                Sport = activity.Sport,
                Value = record.Result.Value!.Value,
            });
        }

        return written;
    }

    private static string PrimaryStream(FormulaSport sport) => sport switch
    {
        FormulaSport.Ride => "power",
        FormulaSport.Run or FormulaSport.Swim => "speed",
        _ => "heart_rate",
    };

    private static FormulaSport ToFormulaSport(string sport) => sport switch
    {
        "run" => FormulaSport.Run,
        "ride" => FormulaSport.Ride,
        "swim" => FormulaSport.Swim,
        _ => FormulaSport.Other,
    };

    /// <summary>Raccoglie le anomalie per (stream, tipo): la prima rilevata vince (le formule che ripuliscono la stessa serie trovano le stesse).</summary>
    private sealed class AnomalyAggregator
    {
        private readonly Dictionary<(string Stream, string Kind), AnomalyEntry> _items = new();

        public void Add(string stream, IEnumerable<Anomaly> anomalies)
        {
            foreach (var a in anomalies)
            {
                _items.TryAdd((stream, a.Kind), new AnomalyEntry(stream, a.Kind, a.Count, a.FirstOffsetSeconds, a.LastOffsetSeconds, a.AffectedSeconds));
            }
        }

        public List<AnomalyEntry> ToList() =>
            [.. _items.Values.OrderBy(a => a.Stream, StringComparer.Ordinal).ThenBy(a => a.Kind, StringComparer.Ordinal)];
    }
}
