namespace Metrica.Analytics.Formulas.Tests;

/// <summary>Distanza ricostruita e record di miglior sforzo (REQ-013, REQ-014, REQ-019; AC-011, AC-013).</summary>
[Trait("Category", "Records")]
public sealed class RecordsTests
{
    /// <summary>Gradi di latitudine per metro con il raggio medio terrestre di 6.371.008,8 m: 180 / (pi * R).</summary>
    private const double DegreesPerMeter = 180.0 / (Math.PI * 6_371_008.8);

    private static double[] Seconds(int last, double step = 1) =>
        Enumerable.Range(0, last + 1).Select(i => i * step).ToArray();

    private static double?[] Const(int count, double value) => Enumerable.Repeat<double?>(value, count).ToArray();

    private static BestEffort Find(IReadOnlyList<BestEffort> records, string key) => records.Single(r => r.WindowKey == key);

    // ---------------------------------------------------------------- Distance

    [Fact]
    public void Haversine_OneDegreeOfLatitude_IsAbout111Km()
    {
        // 1001 campioni a 30 s (scarto = soglia di pausa, ammesso) con passo di 0,001 grado di latitudine (~111,2 m, ~3,7 m/s):
        // 1000 passi * 0,001 = 1 grado = pi/180 * 6.371.008,8 = 111.195,08 m.
        var t = Seconds(1000, 30);
        var lat = t.Select((_, i) => (double?)(i * 0.001)).ToArray();
        var lon = Const(t.Length, 0);

        var r = Distance.Reconstruct(FormulaSport.Run, t, lat, lon, null);

        Assert.False(r.IsOmitted);
        Assert.Equal("haversine", r.Method);
        Assert.Equal(AlgorithmInfo.Version, r.AlgorithmVersion);
        Assert.Equal(t.Length, r.Value!.CumulativeMeters.Count);
        Assert.Equal(0, r.Value.CumulativeMeters[0]);
        Assert.Equal(111_195.08, r.Value.CumulativeMeters[^1], 0);
        Assert.Empty(r.Anomalies);
    }

    [Fact]
    public void Haversine_LongitudeShrinksWithLatitude()
    {
        // A 60 gradi di latitudine un grado di longitudine misura cos(60) = 0,5 volte quello dell'equatore: 55.597,54 m.
        var t = Seconds(1000, 30);
        var lat = Const(t.Length, 60);
        var lon = t.Select((_, i) => (double?)(i * 0.001)).ToArray();

        var r = Distance.Reconstruct(FormulaSport.Ride, t, lat, lon, null);

        Assert.Equal(55_597.54, r.Value!.CumulativeMeters[^1], 0);
    }

    [Fact]
    public void Haversine_IsPreferredOverSpeed()
    {
        // La velocita' dice 100 m/s e verrebbe scartata; la posizione dice 4 m/s per 100 s = 400 m e vince.
        var t = Seconds(100);
        var lat = t.Select((_, i) => (double?)(i * 4 * DegreesPerMeter)).ToArray();
        var lon = Const(t.Length, 10);

        var r = Distance.Reconstruct(FormulaSport.Run, t, lat, lon, Const(t.Length, 100));

        Assert.Equal("haversine", r.Method);
        Assert.Equal(400, r.Value!.CumulativeMeters[^1], 3);
    }

    [Fact]
    public void SpeedIntegration_WithoutPosition_UsesRealTimeDeltas()
    {
        // t = 0, 2, 5, 6 s con velocita' 3, 4, 10, (ultimo) m/s: 3*2 + 4*3 + 10*1 = 28 m; tenuta a ordine zero come per le altre formule.
        double[] t = [0, 2, 5, 6];
        double?[] v = [3, 4, 10, 10];

        var r = Distance.Reconstruct(FormulaSport.Ride, t, null, null, v);

        Assert.Equal("speed-integration", r.Method);
        Assert.Equal(new double[] { 0, 6, 18, 28 }, r.Value!.CumulativeMeters.ToArray());
    }

    [Fact]
    public void SpeedIntegration_PauseIsExcluded_AndReported()
    {
        // 0..10 s a 5 m/s (50 m), scarto di 100 s (pausa), 110..120 s a 5 m/s (50 m): totale 100 m, anomalia pause.
        double[] t = [.. Seconds(10), .. Seconds(10).Select(x => x + 110)];
        var v = Const(t.Length, 5);

        var r = Distance.Reconstruct(FormulaSport.Ride, t, null, null, v);

        Assert.Equal(100, r.Value!.CumulativeMeters[^1], 9);
        var pause = Assert.Single(r.Anomalies);
        Assert.Equal(AnomalyKinds.Pause, pause.Kind);
        Assert.Equal(1, pause.Count);
        Assert.Equal(10, pause.FirstOffsetSeconds);
        Assert.Equal(100, pause.AffectedSeconds);
        Assert.NotEqual(r.Value.SegmentIds[10], r.Value.SegmentIds[11]);
    }

    [Fact]
    public void RepeatedInstants_AddNothing_AndDoNotBreak()
    {
        // t = 0, 1, 1, 2 con 4 m/s: lo scarto 0 non da' distanza e non interrompe: 4 + 0 + 4 = 8 m in un solo tratto.
        double[] t = [0, 1, 1, 2];

        var r = Distance.Reconstruct(FormulaSport.Run, t, null, null, Const(4, 4));

        Assert.Equal(8, r.Value!.CumulativeMeters[^1], 9);
        Assert.All(r.Value.SegmentIds, s => Assert.Equal(0, s));
        Assert.Empty(r.Anomalies);
    }

    [Fact]
    public void OutOfRangeSpeed_IsDiscardedAndReported()
    {
        // Un campione a 50 m/s in corsa (massimo 12,5): intervallo scartato; gli altri 9 intervalli a 4 m/s = 36 m.
        var t = Seconds(10);
        var v = Const(t.Length, 4);
        v[5] = 50;

        var r = Distance.Reconstruct(FormulaSport.Run, t, null, null, v);

        Assert.Equal(36, r.Value!.CumulativeMeters[^1], 9);
        Assert.Equal(AnomalyKinds.OutOfRange, Assert.Single(r.Anomalies).Kind);
    }

    [Fact]
    public void GpsSpike_IsDiscardedWithoutBreakingTheSegment_AndTheDistanceStaysContinuous()
    {
        // 200 passi da 4 m (4 m/s); il solo campione 100 e' spostato di 1 grado (111 km in 1 s): e' un punto spurio.
        // Il punto e' scartato ma il tratto continua dal punto buono 99 al 101 (8 m): totale 200 * 4 = 800 m, un solo tratto.
        var t = Seconds(200);
        var lat = t.Select((_, i) => (double?)(i * 4 * DegreesPerMeter + (i == 100 ? 1.0 : 0.0))).ToArray();
        var lon = Const(t.Length, 0);

        var r = Distance.Reconstruct(FormulaSport.Run, t, lat, lon, null);

        Assert.Equal("haversine", r.Method);
        Assert.Equal(800, r.Value!.CumulativeMeters[^1], 3);
        var jump = Assert.Single(r.Anomalies);
        Assert.Equal(AnomalyKinds.PositionJump, jump.Kind);
        Assert.Equal(1, jump.Count);
        Assert.Equal(100, jump.FirstOffsetSeconds);
        Assert.Single(r.Value.SegmentIds.Distinct());
    }

    [Fact]
    public void GpsRelocation_BreaksTheSegmentOnceTheSignalHasBeenGoneLongerThanTheMaximumGap()
    {
        // Da 100 in poi la posizione e' spostata di 1 grado in modo permanente: i punti sono scartati finche' dall'ultimo
        // buono (99) non passano piu' di MaxGapSeconds (30 s); poi il tratto si interrompe e riparte da li'.
        var t = Seconds(200);
        var lat = t.Select((_, i) => (double?)(i * 4 * DegreesPerMeter + (i >= 100 ? 1.0 : 0.0))).ToArray();
        var lon = Const(t.Length, 0);

        var r = Distance.Reconstruct(FormulaSport.Run, t, lat, lon, null);

        // 99 passi prima del salto (396 m) + 70 passi da 130 a 200 (280 m).
        Assert.Equal(676, r.Value!.CumulativeMeters[^1], 3);
        Assert.NotEqual(r.Value.SegmentIds[99], r.Value.SegmentIds[199]);
        Assert.Contains(r.Anomalies, a => a.Kind == AnomalyKinds.PositionJump && a.Count == 30);
        Assert.Contains(r.Anomalies, a => a.Kind == AnomalyKinds.Pause);
    }

    [Fact]
    public void ShortStationaryPause_IsBridged_ButStillReported_AndTheTenKmRecordIncludesIt()
    {
        // 6 km a 4 m/s (1500 s), sosta ferma di 120 s, altri 6 km: la pausa e' segnalata ma il tratto e' unico.
        // Il record dei 10 km attraversa la sosta: 10000 m / 4 m/s = 2500 s di movimento + 120 s di sosta = 2620 s.
        double[] t = [.. Seconds(1500), .. Seconds(1500).Select(x => x + 1500 + 120)];
        // Il campione 1501 e' la ripartenza: stessa posizione del 1500.
        var lat = t.Select((_, i) => (double?)((i <= 1500 ? i : i - 1) * 4 * DegreesPerMeter)).ToArray();
        var lon = Const(t.Length, 0);

        var d = Distance.Reconstruct(FormulaSport.Run, t, lat, lon, null);

        Assert.Single(d.Value!.SegmentIds.Distinct());
        Assert.Contains(d.Anomalies, a => a.Kind == AnomalyKinds.Pause);
        var records = BestEfforts.Compute(FormulaSport.Run, t, null, lat, lon, null);
        Assert.Equal(2620, Find(records, "10km").Result.Value!.Value, 3);
    }

    [Fact]
    public void LongPause_BreaksTheSegment()
    {
        // Sosta di 400 s (oltre MaxRecordBridgeSeconds): il tratto si interrompe.
        double[] t = [.. Seconds(100), .. Seconds(100).Select(x => x + 100 + 400)];
        var lat = t.Select((_, i) => (double?)((i <= 100 ? i : i - 1) * 4 * DegreesPerMeter)).ToArray();

        var d = Distance.Reconstruct(FormulaSport.Run, t, lat, Const(t.Length, 0), null);

        Assert.NotEqual(d.Value!.SegmentIds[100], d.Value.SegmentIds[^1]);
    }

    [Fact]
    public void ShortPause_WithImplausibleDisplacement_BreaksTheSegment()
    {
        // Sosta di 60 s con spostamento di 1 grado (111 km): non e' una sosta ma un salto di posizione.
        double[] t = [.. Seconds(100), .. Seconds(100).Select(x => x + 100 + 60)];
        var lat = t.Select((_, i) => (double?)((i <= 100 ? i : i - 1) * 4 * DegreesPerMeter + (i > 100 ? 1.0 : 0.0))).ToArray();

        var d = Distance.Reconstruct(FormulaSport.Run, t, lat, Const(t.Length, 0), null);

        Assert.NotEqual(d.Value!.SegmentIds[100], d.Value.SegmentIds[^1]);
    }

    [Fact]
    public void InvalidCoordinates_AreReportedAsPositionJump_AndSkipped()
    {
        // Campione 50 con latitudine NaN e campione 80 con latitudine 95 (fuori da [-90, 90]): saltati, anomalia con conteggio 2.
        // Restano passi da 4 m a 4 m/s: i tratti attraverso i campioni saltati durano 2 s e valgono 8 m, totale 400 m.
        var t = Seconds(100);
        var lat = t.Select((_, i) => (double?)(i * 4 * DegreesPerMeter)).ToArray();
        lat[50] = double.NaN;
        lat[80] = 95;

        var r = Distance.Reconstruct(FormulaSport.Run, t, lat, Const(t.Length, 0), null);

        Assert.Equal(400, r.Value!.CumulativeMeters[^1], 3);
        var jump = Assert.Single(r.Anomalies);
        Assert.Equal(AnomalyKinds.PositionJump, jump.Kind);
        Assert.Equal(2, jump.Count);
        Assert.Equal(50, jump.FirstOffsetSeconds);
        Assert.Equal(80, jump.LastOffsetSeconds);
    }

    [Fact]
    public void NoPositionAndNoSpeed_IsOmittedWithMissingDistance()
    {
        var t = Seconds(60);

        var none = Distance.Reconstruct(FormulaSport.Run, t, null, null, null);
        var allNull = Distance.Reconstruct(FormulaSport.Run, t, new double?[t.Length], new double?[t.Length], new double?[t.Length]);

        Assert.Equal(OmissionReasons.MissingDistance, none.OmissionReason);
        Assert.Equal(OmissionReasons.MissingDistance, allNull.OmissionReason);
        Assert.Null(none.Value);
        Assert.Equal(AlgorithmInfo.Version, none.AlgorithmVersion);
    }

    [Fact]
    public void MissingTimes_AndMismatchedLengths_AreOmitted()
    {
        Assert.Equal(OmissionReasons.MissingStream, Distance.Reconstruct(FormulaSport.Run, null, null, null, Const(3, 1)).OmissionReason);
        Assert.Equal(OmissionReasons.InvalidInput, Distance.Reconstruct(FormulaSport.Run, Seconds(5), null, null, Const(3, 1)).OmissionReason);
    }

    [Fact]
    public void AllPositionIntervalsDiscarded_FallsBackToSpeed()
    {
        // Due campioni lontani 1 grado a 1 s di distanza: salto, nessun intervallo utile dalla posizione; la velocita' (4 m/s * 1 s) fa da riserva.
        double[] t = [0, 1];
        double?[] lat = [0, 1];

        var r = Distance.Reconstruct(FormulaSport.Run, t, lat, Const(2, 0), Const(2, 4));

        Assert.Equal("speed-integration", r.Method);
        Assert.Equal(4, r.Value!.CumulativeMeters[^1], 9);
    }

    // ---------------------------------------------------------------- Potenza

    [Fact]
    public void FlatPower_EveryWindowHasTheConstantPower()
    {
        // 3600 s a 200 W (3601 campioni a 1 Hz): ogni finestra da 5 s a 60 min vale 200 W; la migliore e' la prima (parita' = istante piu' basso).
        var t = Seconds(3600);

        var records = BestEfforts.Power(t, Const(t.Length, 200));

        Assert.Equal(["5s", "1min", "5min", "20min", "60min"], records.Select(r => r.WindowKey));
        Assert.All(records, r => Assert.Equal(RecordKinds.Power, r.Kind));
        Assert.All(records, r =>
        {
            Assert.False(r.Result.IsOmitted);
            Assert.Equal(200, r.Result.Value!.Value, 9);
            Assert.Equal(0, r.Result.Value.StartIndex);
            Assert.Equal("best-power-sliding-window", r.Result.Method);
            Assert.Equal(AlgorithmInfo.Version, r.Result.AlgorithmVersion);
        });
        Assert.Equal(5, Find(records, "5s").Result.Value!.EndIndex);
        Assert.Equal(1200, Find(records, "20min").Result.Value!.EndIndex);
        Assert.Equal(3600, Find(records, "60min").Result.Value!.EndIndex);
    }

    [Fact]
    public void StrongerBlock_IsFoundWithKnownIndexes()
    {
        // 601 campioni a 1 Hz (0..600 s): 100 W, tranne i campioni 300..359 a 300 W (l'intervallo 300-360 s, 60 s a 300 W).
        // 5 s e 1 min: 300 W, la prima finestra e' [300, 305] e [300, 360].
        // 5 min: il blocco intero (60 s) + 240 s a 100 W = (60*300 + 240*100)/300 = 140 W; finestra piu' precoce [60, 360].
        var t = Seconds(600);
        var p = Const(t.Length, 100);
        for (var i = 300; i < 360; i++)
        {
            p[i] = 300;
        }

        var records = BestEfforts.Power(t, p);

        var s5 = Find(records, "5s").Result.Value!;
        Assert.Equal(300, s5.Value, 9);
        Assert.Equal((300, 305), (s5.StartIndex, s5.EndIndex));
        var m1 = Find(records, "1min").Result.Value!;
        Assert.Equal(300, m1.Value, 9);
        Assert.Equal((300, 360), (m1.StartIndex, m1.EndIndex));
        var m5 = Find(records, "5min").Result.Value!;
        Assert.Equal(140, m5.Value, 9);
        Assert.Equal((60, 360), (m5.StartIndex, m5.EndIndex));
        Assert.True(Find(records, "20min").Result.IsOmitted);
    }

    [Fact]
    public void ShorterThanWindow_IsOmittedWithInsufficientData()
    {
        // 90 s: 5 s e 1 min esistono, 5, 20 e 60 minuti no.
        var t = Seconds(90);

        var records = BestEfforts.Power(t, Const(t.Length, 250));

        Assert.False(Find(records, "5s").Result.IsOmitted);
        Assert.False(Find(records, "1min").Result.IsOmitted);
        foreach (var key in new[] { "5min", "20min", "60min" })
        {
            var r = Find(records, key).Result;
            Assert.Equal(OmissionReasons.InsufficientData, r.OmissionReason);
            Assert.Null(r.Value);
            Assert.Equal(AlgorithmInfo.Version, r.AlgorithmVersion);
        }
    }

    [Fact]
    public void WindowsAreTimeWeighted_NotSampleCounted()
    {
        // Campionamento irregolare: 100 W da 0 a 10 s, 400 W da 10 a 12 s, 100 W da 12 a 20 s (campioni a 0, 10, 12, 20 s).
        // Una finestra da 5 s che contiene tutto il blocco da 2 s a 400 W vale (3*100 + 2*400)/5 = 220 W: e' il massimo
        // e vale per ogni inizio tra 7 e 10 s; la prima e' [7, 12], dal campione 0 (t = 0) al campione 2 (t = 12).
        double[] t = [0, 10, 12, 20];
        double?[] p = [100, 400, 100, 100];

        var r = Find(BestEfforts.Power(t, p), "5s").Result;

        Assert.Equal(220, r.Value!.Value, 9);
        Assert.Equal(0, r.Value.StartIndex);
        Assert.Equal(2, r.Value.EndIndex);
    }

    [Fact]
    public void PauseInsideRide_WindowsDoNotSpanIt()
    {
        // 0..100 s a 200 W, pausa di 500 s, 600..700 s a 300 W. 5 min (300 s) non esiste in nessuno dei due tratti (100 s ciascuno):
        // anche se il tempo di movimento totale e' 200 s, nessuna finestra attraversa la pausa. 1 min: 300 W nel secondo tratto.
        double[] t = [.. Seconds(100), .. Seconds(100).Select(x => x + 600)];
        var p = Const(t.Length, 200);
        for (var i = 101; i < p.Length; i++)
        {
            p[i] = 300;
        }

        var r = BestEfforts.Power(t, p);

        var min1 = Find(r, "1min").Result;
        Assert.Equal(300, min1.Value!.Value, 9);
        Assert.Equal(101, min1.Value.StartIndex);
        Assert.Equal(OmissionReasons.InsufficientData, Find(r, "5min").Result.OmissionReason);
        var pause = Assert.Single(min1.Anomalies);
        Assert.Equal(AnomalyKinds.Pause, pause.Kind);
    }

    [Fact]
    public void RepeatedInstants_AreIgnoredInPowerWindows()
    {
        // L'istante 1 e' ripetuto: scarto 0, nessuna durata e nessuna interruzione.
        double[] t = [0, 1, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
        var p = Const(t.Length, 150);

        var r = Find(BestEfforts.Power(t, p), "5s").Result;

        Assert.Equal(150, r.Value!.Value, 9);
        Assert.Empty(r.Anomalies);
    }

    [Fact]
    public void PowerOutOfRange_BreaksTheWindow_AndIsReported()
    {
        // 0..200 s a 200 W con un picco impossibile di 9000 W al campione 100: l'intervallo e' scartato (anomalia) e la
        // finestra da 1 min non lo attraversa; la migliore e' la prima, [0, 60].
        var t = Seconds(200);
        var p = Const(t.Length, 200);
        p[100] = 9000;

        var r = Find(BestEfforts.Power(t, p), "1min").Result;

        Assert.Equal(200, r.Value!.Value, 9);
        Assert.Equal((0, 60), (r.Value.StartIndex, r.Value.EndIndex));
        Assert.Equal(AnomalyKinds.OutOfRange, Assert.Single(r.Anomalies).Kind);
    }

    [Fact]
    public void NoPowerStream_IsOmittedWithMissingStream()
    {
        var t = Seconds(100);

        foreach (var records in new[] { BestEfforts.Power(t, null), BestEfforts.Power(t, new double?[t.Length]), BestEfforts.Power(null, null) })
        {
            Assert.Equal(5, records.Count);
            Assert.All(records, r => Assert.Equal(OmissionReasons.MissingStream, r.Result.OmissionReason));
        }
    }

    // ---------------------------------------------------------------- Tempo su distanza

    [Fact]
    public void Run_ConstantFourMetersPerSecond_OneKmIs250Seconds()
    {
        // 1500 s a 4 m/s da velocita': 6000 m. 1 km = 1000/4 = 250 s; 5 km = 1250 s; 10 km, mezza e maratona non ci stanno.
        var t = Seconds(1500);

        var records = BestEfforts.Compute(FormulaSport.Run, t, null, null, null, Const(t.Length, 4));

        Assert.Equal(["1km", "5km", "10km", "half", "marathon"], records.Select(r => r.WindowKey));
        Assert.All(records, r => Assert.Equal(RecordKinds.Time, r.Kind));
        var km1 = Find(records, "1km").Result;
        Assert.Equal(250, km1.Value!.Value, 9);
        Assert.Equal((0, 250), (km1.Value.StartIndex, km1.Value.EndIndex));
        Assert.Equal("best-time-sliding-window", km1.Method);
        Assert.Equal(AlgorithmInfo.Version, km1.AlgorithmVersion);
        var km5 = Find(records, "5km").Result;
        Assert.Equal(1250, km5.Value!.Value, 9);
        Assert.Equal((0, 1250), (km5.Value.StartIndex, km5.Value.EndIndex));
        foreach (var key in new[] { "10km", "half", "marathon" })
        {
            Assert.Equal(OmissionReasons.InsufficientData, Find(records, key).Result.OmissionReason);
        }
    }

    [Fact]
    public void Run_FasterMiddleBlock_BestKmIsInTheBlock()
    {
        // Da velocita': 0..400 s a 3 m/s, 400..650 s a 5 m/s (1250 m), 650..1000 s a 3 m/s.
        // Il km piu' veloce sta nel blocco a 5 m/s: 1000/5 = 200 s; la prima finestra parte da 400 s (campione 400) e arriva a 600 (campione 600).
        var t = Seconds(1000);
        var v = t.Select(x => (double?)(x >= 400 && x < 650 ? 5 : 3)).ToArray();

        var r = Find(BestEfforts.Compute(FormulaSport.Run, t, null, null, null, v), "1km").Result;

        Assert.Equal(200, r.Value!.Value, 9);
        Assert.Equal((400, 600), (r.Value.StartIndex, r.Value.EndIndex));
    }

    [Fact]
    public void Run_FromPosition_UsesHaversineDistance()
    {
        // 4 m/s da posizione per 300 s = 1200 m: 1 km in 250 s (tolleranza per l'arrotondamento dei gradi).
        var t = Seconds(300);
        var lat = t.Select((_, i) => (double?)(i * 4 * DegreesPerMeter)).ToArray();

        var records = BestEfforts.Compute(FormulaSport.Run, t, null, lat, Const(t.Length, 5), null);

        Assert.Equal(250, Find(records, "1km").Result.Value!.Value, 3);
        Assert.Equal(OmissionReasons.InsufficientData, Find(records, "5km").Result.OmissionReason);
    }

    [Fact]
    public void Run_HalfMarathon_ExistsOnlyWhenLongEnough()
    {
        // 3 m/s per 7100 s (campioni ogni 10 s, scarto ammesso) = 21.300 m: la mezza (21097,5 m) c'e', 21097,5/3 = 7032,5 s;
        // la maratona (42195 m) no.
        var t = Seconds(710, 10);

        var records = BestEfforts.Compute(FormulaSport.Run, t, null, null, null, Const(t.Length, 3));

        Assert.Equal(7032.5, Find(records, "half").Result.Value!.Value, 6);
        Assert.Equal(OmissionReasons.InsufficientData, Find(records, "marathon").Result.OmissionReason);
    }

    [Fact]
    public void Marathon_IsFoundOnALongEnoughRun()
    {
        // 4 m/s per 11000 s (campioni ogni 10 s) = 44.000 m: la maratona dura 42195/4 = 10548,75 s.
        var t = Seconds(1100, 10);

        var records = BestEfforts.Compute(FormulaSport.Run, t, null, null, null, Const(t.Length, 4));

        Assert.Equal(10_548.75, Find(records, "marathon").Result.Value!.Value, 6);
    }

    [Fact]
    public void Run_PauseInTheMiddle_WindowDoesNotSpanIt()
    {
        // Due tratti da 400 s a 4 m/s (1600 m) separati da 100 s di pausa: 1 km = 250 s in ciascun tratto, ma 3 km (3200 m totali) non esiste.
        double[] t = [.. Seconds(400), .. Seconds(400).Select(x => x + 500)];

        var records = BestEfforts.Compute(FormulaSport.Run, t, null, null, null, Const(t.Length, 4));

        Assert.Equal(250, Find(records, "1km").Result.Value!.Value, 9);
        Assert.Equal(OmissionReasons.InsufficientData, Find(records, "5km").Result.OmissionReason);
        Assert.Contains(Find(records, "1km").Result.Anomalies, a => a.Kind == AnomalyKinds.Pause);
    }

    [Fact]
    public void Swim_100And400Metres_FromSpeed()
    {
        // 1 m/s per 500 s = 500 m: 100 m in 100 s, 400 m in 400 s, 1500 m non ci sta.
        var t = Seconds(500);

        var records = BestEfforts.Compute(FormulaSport.Swim, t, null, null, null, Const(t.Length, 1));

        Assert.Equal(["100m", "400m", "1500m"], records.Select(r => r.WindowKey));
        Assert.Equal(100, Find(records, "100m").Result.Value!.Value, 9);
        var m400 = Find(records, "400m").Result.Value!;
        Assert.Equal(400, m400.Value, 9);
        Assert.Equal((0, 400), (m400.StartIndex, m400.EndIndex));
        Assert.Equal(OmissionReasons.InsufficientData, Find(records, "1500m").Result.OmissionReason);
    }

    [Fact]
    public void Swim_FractionalCrossingIsInterpolated()
    {
        // 0,7 m/s: 100 m si raggiungono a 100/0,7 = 142,857 s, tra i campioni 142 (99,4 m) e 143 (100,1 m):
        // il tempo e' interpolato linearmente nell'ultimo secondo e l'indice di fine e' il primo campione oltre i 100 m.
        var t = Seconds(200);

        var r = Find(BestEfforts.Compute(FormulaSport.Swim, t, null, null, null, Const(t.Length, 0.7)), "100m").Result;

        Assert.Equal(100 / 0.7, r.Value!.Value, 6);
        Assert.Equal(143, r.Value.EndIndex);
    }

    [Fact]
    public void DistanceRecords_WithoutPositionAndSpeed_AreOmittedWithMissingDistance()
    {
        var t = Seconds(600);

        foreach (var sport in new[] { FormulaSport.Run, FormulaSport.Swim })
        {
            var records = BestEfforts.Compute(sport, t, null, null, null, null);

            Assert.NotEmpty(records);
            Assert.All(records, r => Assert.Equal(OmissionReasons.MissingDistance, r.Result.OmissionReason));
        }
    }

    [Fact]
    public void Ride_GivesPowerRecordsOnly_AndOtherSportsNone()
    {
        var t = Seconds(400);

        var records = BestEfforts.Compute(FormulaSport.Ride, t, Const(t.Length, 180), null, null, Const(t.Length, 8));

        Assert.Equal(["5s", "1min", "5min", "20min", "60min"], records.Select(r => r.WindowKey));
        Assert.Equal(180, Find(records, "5min").Result.Value!.Value, 9);
        Assert.Empty(BestEfforts.Compute(FormulaSport.Other, t, Const(t.Length, 180), null, null, Const(t.Length, 1)));
    }

    [Fact]
    public void WindowKeys_FitTheTableColumn()
    {
        // PK (activity_id, kind, window_key) con varchar(16): chiavi brevi e distinte.
        var t = Seconds(60);
        var keys = new[] { FormulaSport.Ride, FormulaSport.Run, FormulaSport.Swim }
            .SelectMany(s => BestEfforts.Compute(s, t, null, null, null, Const(t.Length, 1)))
            .Select(r => (r.Kind, r.WindowKey))
            .ToList();

        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.All(keys, k => Assert.InRange(k.WindowKey.Length, 1, 16));
    }

    // ---------------------------------------------------------------- Prestazioni (casi in rampa: ogni finestra e' un nuovo massimo)

    [Fact]
    public void RampingPower_With100000Points_IsComputedInUnderFiveSeconds()
    {
        const int n = 100_000;
        var t = Seconds(n - 1);
        // da 0 a 2500 W a passi crescenti (andamento quadratico): ogni finestra successiva e' un nuovo massimo.
        var power = t.Select((_, i) => (double?)(2500.0 * i * i / ((double)(n - 1) * (n - 1)))).ToArray();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var records = BestEfforts.Compute(FormulaSport.Ride, t, power, null, null, null);
        watch.Stop();

        Assert.Equal(5, records.Count);
        Assert.All(records, r => Assert.False(r.Result.IsOmitted));
        // il record e' alla fine della serie
        Assert.Equal(n - 1, Find(records, "60min").Result.Value!.EndIndex);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"troppo lento: {watch.Elapsed.TotalSeconds:F2} s");
    }

    [Fact]
    public void RampingRunSpeed_With100000Points_IsComputedInUnderFiveSeconds()
    {
        const int n = 100_000;
        var t = Seconds(n - 1);
        // da 1 a 6 m/s: ogni distanza e' coperta piu' in fretta alla fine.
        var speed = t.Select((_, i) => (double?)(1.0 + 5.0 * i / (n - 1))).ToArray();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var records = BestEfforts.Compute(FormulaSport.Run, t, null, null, null, speed);
        watch.Stop();

        Assert.Equal(5, records.Count);
        Assert.False(Find(records, "1km").Result.IsOmitted);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"troppo lento: {watch.Elapsed.TotalSeconds:F2} s");
    }

    [Fact]
    public void PowerWithASubsetOfWindows_GivesTheSameValuesAsTheFullSet()
    {
        var t = Seconds(4000);
        var power = t.Select((_, i) => (double?)(150 + (i % 97) * 3)).ToArray();

        var all = BestEfforts.Power(t, power);
        var only = BestEfforts.Power(t, power, ["5min", "20min"]);

        Assert.Equal(["5min", "20min"], only.Select(r => r.WindowKey));
        foreach (var r in only)
        {
            Assert.Equal(Find(all, r.WindowKey).Result.Value, r.Result.Value);
        }
    }
}
