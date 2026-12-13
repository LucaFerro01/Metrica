namespace Metrica.Analytics.Formulas;

/// <summary>
/// Soglie esplicite del trattamento delle anomalie (REQ-013). Sono limiti di plausibilita' fisica, non di allenamento:
/// scartano solo cio' che i sensori non possono misurare davvero. Cambiarle cambia i risultati: incrementare
/// <see cref="AlgorithmInfo.Version"/>.
/// </summary>
public static class AnomalyRules
{
    /// <summary>
    /// Scarto di tempo massimo tra due campioni consecutivi per attribuire all'intervallo il valore del primo (tenuta a
    /// ordine zero). Oltre, l'intervallo e' una pausa: escluso da zone, NP e carico. 30 s e' la finestra della media mobile
    /// della potenza normalizzata: una registrazione a campionamento intelligente resta sotto, uno stop no.
    /// </summary>
    public const double MaxGapSeconds = 30;

    /// <summary>
    /// Pausa breve (s) che i record su distanza attraversano quando la posizione e' plausibile (velocita' implicita entro il
    /// massimo dello sport): semaforo, auto-pausa, soste in cui l'atleta resta quasi fermo. Il tempo del record e' trascorso
    /// (comprende la sosta). Oltre questa durata, o con salto di posizione, il tratto si interrompe.
    /// </summary>
    public const double MaxRecordBridgeSeconds = 300;

    /// <summary>FC plausibile in bpm. Sotto 30 e' un'interruzione del sensore (spesso 0), sopra 240 e' un artefatto (record fisiologici ~220).</summary>
    public const double HeartRateMin = 30, HeartRateMax = 240;

    /// <summary>Potenza plausibile in W. Negativa e' un errore del misuratore; oltre 2500 W supera i picchi di sprint dei professionisti (~2000 W).</summary>
    public const double PowerMin = 0, PowerMax = 2500;

    /// <summary>Velocita' di corsa massima in m/s (12,5: oltre il picco di Bolt, 12,4 m/s).</summary>
    public const double RunSpeedMax = 12.5;

    /// <summary>Velocita' di nuoto massima in m/s (3,0: oltre il ritmo medio del record dei 50 m stile libero, ~2,4 m/s, con la spinta).</summary>
    public const double SwimSpeedMax = 3.0;

    /// <summary>
    /// Velocita' massima in m/s per la bici e per gli sport non specificati (30 m/s = 108 km/h: sopra le discese piu' veloci su
    /// strada, ~28 m/s). Serve alla distanza ricostruita per riconoscere i salti di posizione.
    /// </summary>
    public const double RideSpeedMax = 30.0;

    /// <summary>Sotto questa velocita' (m/s) la corsa e' considerata ferma e non entra nel calcolo del ritmo.</summary>
    public const double RunMinMovingSpeed = 0.5;

    /// <summary>Sotto questa velocita' (m/s) il nuoto e' considerato fermo (riposo tra le serie).</summary>
    public const double SwimMinMovingSpeed = 0.2;

    /// <summary>Quota plausibile in metri sul livello del mare (dal Mar Morto, -430 m, oltre l'Everest, 8849 m).</summary>
    public const double AltitudeMin = -500, AltitudeMax = 9000;

    /// <summary>
    /// Velocita' verticale massima plausibile in m/s: una differenza di quota maggiore di questo valore per i secondi
    /// trascorsi (almeno 1) e' un salto (baro o GPS) e non conta come dislivello. 10 m/s supera le discese e le salite
    /// in bici piu' ripide.
    /// </summary>
    public const double MaxVerticalSpeed = 10;
}

/// <summary>Intervallo della serie con un valore valido, la sua durata e l'istante di inizio (secondi).</summary>
internal readonly record struct Interval(double Seconds, double Value, double Start);

/// <summary>Raccoglie le anomalie per tipo (conteggio, primo e ultimo istante, tempo coinvolto).</summary>
internal sealed class AnomalyCollector
{
    private readonly SortedDictionary<string, (int Count, double First, double Last, double Seconds)> _items = new(StringComparer.Ordinal);

    public void Add(string kind, double offset, double seconds)
    {
        _items[kind] = _items.TryGetValue(kind, out var x)
            ? (x.Count + 1, Math.Min(x.First, offset), Math.Max(x.Last, offset), x.Seconds + seconds)
            : (1, offset, offset, seconds);
    }

    public IReadOnlyList<Anomaly> ToList() =>
        _items.Select(p => new Anomaly(p.Key, p.Value.Count, p.Value.First, p.Value.Last, p.Value.Seconds)).ToList();
}

internal static class SeriesCleaner
{
    /// <summary>
    /// Trasforma la serie in intervalli validi con tenuta a ordine zero: il campione i vale fino al campione i+1 (l'ultimo
    /// non ha durata). Scarta: istanti non crescenti, pause (scarto oltre <see cref="AnomalyRules.MaxGapSeconds"/>), valori
    /// nulli (nessuna anomalia: e' un campione mancante) e valori fuori scala. Non assume alcun campionamento regolare.
    /// </summary>
    public static (List<Interval>? Intervals, string? Reason) Clean(
        IReadOnlyList<double>? times, IReadOnlyList<double?>? values, double min, double max, AnomalyCollector anomalies)
    {
        if (times is null || values is null || times.Count == 0 || values.Count == 0)
        {
            return (null, OmissionReasons.MissingStream);
        }

        if (times.Count != values.Count)
        {
            return (null, OmissionReasons.InvalidInput);
        }

        var intervals = new List<Interval>();
        var anyValue = false;
        for (var i = 0; i < times.Count - 1; i++)
        {
            var value = values[i];
            anyValue |= value.HasValue;
            var dt = times[i + 1] - times[i];
            if (dt < 0 || double.IsNaN(dt))
            {
                anomalies.Add(AnomalyKinds.TimeNotMonotonic, times[i], 0);
                continue;
            }

            if (dt == 0)
            {
                continue;
            }

            if (dt > AnomalyRules.MaxGapSeconds)
            {
                anomalies.Add(AnomalyKinds.Pause, times[i], dt);
                continue;
            }

            if (value is not { } v)
            {
                continue;
            }

            if (double.IsNaN(v) || double.IsInfinity(v) || v < min || v > max)
            {
                anomalies.Add(AnomalyKinds.OutOfRange, times[i], dt);
                continue;
            }

            intervals.Add(new Interval(dt, v, times[i]));
        }

        anyValue |= values[^1].HasValue;
        if (!anyValue)
        {
            return (null, OmissionReasons.MissingStream);
        }

        return intervals.Count == 0 ? (null, OmissionReasons.InsufficientData) : (intervals, null);
    }
}
