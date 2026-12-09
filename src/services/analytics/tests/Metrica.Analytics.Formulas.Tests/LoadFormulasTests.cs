namespace Metrica.Analytics.Formulas.Tests;

/// <summary>NP, IF, TSS per sport, carico da FC, ritmo per 100 m, quota e anomalie (REQ-011, REQ-012, REQ-013, AC-010..AC-012).</summary>
[Trait("Category", "Load")]
public sealed class LoadFormulasTests
{
    /// <summary>Serie a 1 Hz da 0 a <paramref name="seconds"/> compresi (seconds + 1 campioni) con valore costante.</summary>
    private static (double[] Times, double?[] Values) Constant(int seconds, double value) =>
        (Enumerable.Range(0, seconds + 1).Select(i => (double)i).ToArray(), Enumerable.Repeat<double?>(value, seconds + 1).ToArray());

    [Fact]
    public void OneHourAtFtp_IsTss100AndIf1()
    {
        // 3600 s a 250 W con FTP 250: NP = 250, IF = 250/250 = 1, TSS = 3600 * 250 * 1 / (250 * 3600) * 100 = 100.
        var (t, p) = Constant(3600, 250);

        var r = LoadFormulas.PowerLoad(t, p, 250);

        Assert.False(r.IsOmitted);
        Assert.Equal(250, r.Value!.NormalizedPower!.Value, 6);
        Assert.Equal(1.0, r.Value.IntensityFactor!.Value, 9);
        Assert.Equal(100.0, r.Value.Tss, 6);
        Assert.Equal(3600, r.Value.DurationSeconds, 9);
        Assert.Equal("power-np-coggan", r.Method);
        Assert.Equal(AlgorithmInfo.Version, r.AlgorithmVersion);
        Assert.Empty(r.Anomalies);
    }

    [Fact]
    public void ConstantSeries_NpEqualsAverage()
    {
        var (t, p) = Constant(300, 200);

        var np = LoadFormulas.NormalizedPower(t, p);

        Assert.Equal(200, np.Value, 9);
    }

    [Fact]
    public void VariableSeries_NpMatchesHandComputation()
    {
        // 60 s: 100 W per i primi 30 s, 300 W per gli altri 30 s (campioni a 1 Hz, t = 0..60).
        // Media mobile a 30 s calcolata ai secondi g = 30..60: m(30) = 100 e, con k = g - 30, m = (30-k)*100/30 + k*300/30 =
        // 100 + 20k/3. Quindi mean(m^4) = (20/3)^4 * sum_{n=15..45} n^4 / 31 = (20/3)^4 * 38.858.624 / 31 = 2.476.057.284
        // e NP = radice quarta = 223,0695 W (la media aritmetica delle m e' 200 W: la quarta potenza pesa i picchi).
        double[] t = Enumerable.Range(0, 61).Select(i => (double)i).ToArray();
        double?[] p = t.Select(x => (double?)(x < 30 ? 100 : 300)).ToArray();

        var np = LoadFormulas.NormalizedPower(t, p);

        Assert.Equal(223.0695, np.Value, 2);
    }

    [Fact]
    public void ShortSeries_UnderTheWindow_IsOmitted()
    {
        var (t, p) = Constant(20, 200);

        Assert.Equal("insufficient-data", LoadFormulas.NormalizedPower(t, p).OmissionReason);
    }

    [Fact]
    public void ImpossiblePowerPeak_IsDiscardedAndReported()
    {
        // 120 s a 200 W con un picco di 4500 W a t = 60: fuori scala (> 2500 W), l'intervallo e' scartato; restano 119 s
        // a 200 W, NP = 200 e il picco non distorce il risultato. FTP 200: IF 1, TSS = 119 / 3600 * 100 = 3,3056.
        var (t, p) = Constant(120, 200);
        p[60] = 4500;

        var r = LoadFormulas.PowerLoad(t, p, 200);

        Assert.Equal(200, r.Value!.NormalizedPower!.Value, 6);
        Assert.Equal(119, r.Value.DurationSeconds, 9);
        Assert.Equal(119.0 / 3600 * 100, r.Value.Tss, 6);
        var anomaly = Assert.Single(r.Anomalies);
        Assert.Equal("out-of-range", anomaly.Kind);
        Assert.Equal(1, anomaly.Count);
        Assert.Equal(60, anomaly.FirstOffsetSeconds);
    }

    [Fact]
    public void LargeTimeGaps_AreTreatedAsPauses()
    {
        // 200 W costanti: t = 0..59 e poi t = 300..359. Lo scarto 59 -> 300 (241 s) e' una pausa: esclusa.
        // Durata attiva = 59 + 59 = 118 s; NP = 200; FTP 200: TSS = 118 / 3600 * 100 = 3,2778.
        var t = Enumerable.Range(0, 60).Concat(Enumerable.Range(300, 60)).Select(i => (double)i).ToArray();
        var p = t.Select(_ => (double?)200).ToArray();

        var r = LoadFormulas.PowerLoad(t, p, 200);

        Assert.Equal(118, r.Value!.DurationSeconds, 9);
        Assert.Equal(200, r.Value.NormalizedPower!.Value, 6);
        Assert.Equal(118.0 / 3600 * 100, r.Value.Tss, 6);
        var pause = Assert.Single(r.Anomalies);
        Assert.Equal("pause", pause.Kind);
        Assert.Equal(1, pause.Count);
        Assert.Equal(241, pause.AffectedSeconds, 9);
    }

    [Fact]
    public void IrregularSampling_DoesNotAssumeOneHertz()
    {
        // Un campione ogni 2 s a 250 W per un'ora (t = 0, 2, ..., 3600): stessa durata e stesso TSS di 1 Hz.
        var t = Enumerable.Range(0, 1801).Select(i => i * 2.0).ToArray();
        var p = t.Select(_ => (double?)250).ToArray();

        var r = LoadFormulas.PowerLoad(t, p, 250);

        Assert.Equal(100.0, r.Value!.Tss, 6);
    }

    [Fact]
    public void PowerLoad_MissingData_IsOmittedWithReason()
    {
        var (t, p) = Constant(100, 200);

        Assert.Equal("missing-stream", LoadFormulas.PowerLoad(t, null, 200).OmissionReason);
        Assert.Equal("missing-stream", LoadFormulas.PowerLoad(null, p, 200).OmissionReason);
        Assert.Equal("missing-stream", LoadFormulas.PowerLoad(t, new double?[101], 200).OmissionReason);
        Assert.Equal("missing-threshold", LoadFormulas.PowerLoad(t, p, null).OmissionReason);
        Assert.Equal("invalid-threshold", LoadFormulas.PowerLoad(t, p, 0).OmissionReason);
        Assert.Null(LoadFormulas.PowerLoad(t, p, null).Value);
    }

    [Fact]
    public void RunLoad_FromPaceAndThresholdPace()
    {
        // Soglia di ritmo 300 s/km = 3,3333 m/s; un'ora a 3,0 m/s: IF = 3,0 / 3,3333 = 0,9; rTSS = 1 h * 0,9^2 * 100 = 81.
        // Nessuna correzione per la pendenza: si usa la velocita' media (documentato).
        var (t, v) = Constant(3600, 3.0);

        var r = LoadFormulas.RunLoad(t, v, 300);

        Assert.Equal(0.9, r.Value!.IntensityFactor!.Value, 9);
        Assert.Equal(81.0, r.Value.Tss, 6);
        Assert.Equal("pace-run-rtss", r.Method);
        Assert.Null(r.Value.NormalizedPower);
    }

    [Fact]
    public void RunLoad_StoppedTimeAndSpeedSpikes_AreExcluded()
    {
        // 3600 s a 3,0 m/s piu' 100 s fermi (0 m/s) e un picco di 20 m/s (> 12,5): ne' i fermi ne' il picco entrano.
        var t = Enumerable.Range(0, 3702).Select(i => (double)i).ToArray();
        var v = t.Select((x, i) => (double?)(i < 3600 ? 3.0 : 0.0)).ToArray();
        v[10] = 20;

        var r = LoadFormulas.RunLoad(t, v, 300);

        Assert.Equal(3599, r.Value!.DurationSeconds, 9);
        Assert.Equal(0.9, r.Value.IntensityFactor!.Value, 9);
        var anomaly = Assert.Single(r.Anomalies);
        Assert.Equal("out-of-range", anomaly.Kind);
    }

    [Fact]
    public void RunLoad_MissingThresholdOrStream()
    {
        var (t, v) = Constant(60, 3.0);

        Assert.Equal("missing-threshold", LoadFormulas.RunLoad(t, v, null).OmissionReason);
        Assert.Equal("missing-stream", LoadFormulas.RunLoad(t, null, 300).OmissionReason);
    }

    [Fact]
    public void SwimLoad_FromCss_IsCubicOnIntensity()
    {
        // CSS 100 s/100 m = 1 m/s; 1800 s a 0,9 m/s: IF = 0,9; sTSS = IF^3 * 0,5 h * 100 = 0,729 * 50 = 36,45.
        var (t, v) = Constant(1800, 0.9);

        var r = LoadFormulas.SwimLoad(t, v, 100);

        Assert.Equal(0.9, r.Value!.IntensityFactor!.Value, 9);
        Assert.Equal(36.45, r.Value.Tss, 6);
        Assert.Equal("pace-swim-stss", r.Method);
    }

    [Fact]
    public void SwimLoad_MissingCss_IsOmitted()
    {
        var (t, v) = Constant(60, 0.9);

        Assert.Equal("missing-threshold", LoadFormulas.SwimLoad(t, v, null).OmissionReason);
    }

    [Fact]
    public void HeartRateLoad_KnownCase_Banister()
    {
        // FC massima 190, a riposo 50 (riserva 140); un'ora a 148 bpm: x = (148 - 50) / 140 = 0,7.
        // TRIMP = 60 min * 0,7 * 0,64 * e^(1,92 * 0,7) = 103,067. Riferimento (1 h a x = 0,85) = 60 * 0,85 * 0,64 * e^(1,92 * 0,85)
        // = 166,924. hrTSS = 103,067 / 166,924 * 100 = 61,745.
        var (t, hr) = Constant(3600, 148);

        var r = LoadFormulas.HeartRateLoad(t, hr, 190, 50);

        Assert.Equal(61.745, r.Value!.Tss, 3);
        Assert.Equal("hr-banister-trimp", r.Method);
        Assert.Null(r.Value.IntensityFactor);
    }

    [Fact]
    public void HeartRateLoad_OneHourAtReferenceIntensity_Is100()
    {
        var (t, hr) = Constant(3600, 50 + 0.85 * 140);

        Assert.Equal(100.0, LoadFormulas.HeartRateLoad(t, hr, 190, 50).Value!.Tss, 6);
        Assert.Equal(100.0, LoadFormulas.HeartRateLoad(t, hr, 190, 50, FormulaSex.Female).Value!.Tss, 6);
    }

    [Fact]
    public void HeartRateLoad_SexSelectsCoefficientsAndDeclaresTheMethod()
    {
        var (t, hr) = Constant(3600, 148);

        var male = LoadFormulas.HeartRateLoad(t, hr, 190, 50, FormulaSex.Male);
        var female = LoadFormulas.HeartRateLoad(t, hr, 190, 50, FormulaSex.Female);

        Assert.Equal("hr-banister-trimp-male", male.Method);
        Assert.Equal("hr-banister-trimp-female", female.Method);
        // femmina: 60 * 0,7 * 0,86 * e^(1,67 * 0,7) / (60 * 0,85 * 0,86 * e^(1,67 * 0,85)) * 100 = 0,7/0,85 * e^(-0,2505) * 100
        Assert.Equal(0.7 / 0.85 * Math.Exp(-1.67 * 0.15) * 100, female.Value!.Tss, 6);
        Assert.Equal(61.745, male.Value!.Tss, 3);
    }

    [Fact]
    public void HeartRateLoad_MissingMaxOrRestingHr_IsOmitted()
    {
        var (t, hr) = Constant(600, 148);

        Assert.Equal("missing-threshold", LoadFormulas.HeartRateLoad(t, hr, 190, null).OmissionReason);
        Assert.Equal("missing-threshold", LoadFormulas.HeartRateLoad(t, hr, null, 50).OmissionReason);
        Assert.Equal("invalid-threshold", LoadFormulas.HeartRateLoad(t, hr, 50, 190).OmissionReason);
        Assert.Equal("missing-stream", LoadFormulas.HeartRateLoad(t, null, 190, 50).OmissionReason);
    }

    [Fact]
    public void HeartRateLoad_AboveMax_UsesMaxAndReportsAnomaly()
    {
        // 600 s a 200 bpm con FC massima 190: x limitato a 1; l'anomalia e' indicata con il conteggio.
        var (t, hr) = Constant(600, 200);

        var r = LoadFormulas.HeartRateLoad(t, hr, 190, 50);

        var anomaly = Assert.Single(r.Anomalies);
        Assert.Equal("heart-rate-above-max", anomaly.Kind);
        Assert.Equal(600, anomaly.Count);
        Assert.Equal(10.0 * 1.0 * Math.Exp(1.92) / (60 * 0.85 * Math.Exp(1.92 * 0.85)) * 100, r.Value!.Tss, 6);
    }

    [Fact]
    public void Per100m_FromDistanceAndMovingTime()
    {
        // 1500 m in 1800 s: 1800 / 1500 * 100 = 120 s ogni 100 m.
        var r = LoadFormulas.PacePer100m(FormulaSport.Swim, 1500, 1800);

        Assert.Equal(120, r.Value, 9);
        Assert.Equal("swim-pace-per-100m", r.Method);
        Assert.Equal("unsupported-sport", LoadFormulas.PacePer100m(FormulaSport.Run, 1500, 1800).OmissionReason);
        Assert.Equal("missing-distance", LoadFormulas.PacePer100m(FormulaSport.Swim, null, 1800).OmissionReason);
        Assert.Equal("missing-distance", LoadFormulas.PacePer100m(FormulaSport.Swim, 0, 1800).OmissionReason);
        Assert.Equal("insufficient-data", LoadFormulas.PacePer100m(FormulaSport.Swim, 1500, 0).OmissionReason);
    }

    [Fact]
    public void ElevationGain_AltitudeJump_IsExcludedAndReported()
    {
        // quota: 100, 101, 102, 500, 501, 502 a 1 Hz. La differenza +398 m in 1 s supera 10 m/s: salto, escluso.
        // Dislivello positivo = 1 + 1 + 1 + 1 = 4 m (non 402), negativo 0.
        var r = ElevationFormulas.Gain([0, 1, 2, 3, 4, 5], [100, 101, 102, 500, 501, 502]);

        Assert.Equal(4, r.Value!.GainMeters, 9);
        Assert.Equal(0, r.Value.LossMeters, 9);
        var jump = Assert.Single(r.Anomalies);
        Assert.Equal("altitude-jump", jump.Kind);
        Assert.Equal(1, jump.Count);
        Assert.Equal(2, jump.FirstOffsetSeconds);
    }

    [Fact]
    public void ElevationGain_RegularClimbAndDescent_AndMissingStream()
    {
        var r = ElevationFormulas.Gain([0, 1, 2, 3], [100, 103, 101, 105]);

        Assert.Equal(7, r.Value!.GainMeters, 9);   // +3, +4
        Assert.Equal(2, r.Value.LossMeters, 9);    // -2
        Assert.Empty(r.Anomalies);
        Assert.Equal("missing-stream", ElevationFormulas.Gain([0, 1], null).OmissionReason);
    }

    [Fact]
    public void Compute_Ride_UsesPower()
    {
        var (t, p) = Constant(3600, 250);

        var r = LoadFormulas.Compute(new LoadInput(FormulaSport.Ride, t, p, null, null, FtpWatts: 250));

        Assert.Equal("power-np-coggan", r.Method);
        Assert.Equal(100.0, r.Value!.Tss, 6);
        Assert.Null(r.Value.PrimaryOmittedReason);
    }

    [Fact]
    public void Compute_RunWithoutThreshold_FallsBackToHeartRateAndDeclaresIt()
    {
        var (t, v) = Constant(3600, 3.0);
        var (_, hr) = Constant(3600, 148);

        var r = LoadFormulas.Compute(new LoadInput(FormulaSport.Run, t, null, hr, v, MaxHeartRate: 190, RestingHeartRate: 50));

        Assert.Equal("hr-banister-trimp", r.Method);
        Assert.Equal(61.745, r.Value!.Tss, 3);
        Assert.Equal("missing-threshold", r.Value.PrimaryOmittedReason);
    }

    [Fact]
    public void Compute_NoPrimaryAndNoHeartRateThresholds_IsOmittedWithPrimaryReason()
    {
        var (t, p) = Constant(600, 200);

        var noFtp = LoadFormulas.Compute(new LoadInput(FormulaSport.Ride, t, p, null, null));
        var noPower = LoadFormulas.Compute(new LoadInput(FormulaSport.Ride, t, null, null, null, FtpWatts: 200));
        var noStream = LoadFormulas.Compute(new LoadInput(FormulaSport.Run, null, null, null, null, ThresholdPaceSecondsPerKm: 300));

        Assert.Equal("missing-threshold", noFtp.OmissionReason);
        Assert.Equal("missing-stream", noPower.OmissionReason);
        Assert.Equal("missing-stream", noStream.OmissionReason);
        Assert.Null(noFtp.Value);
    }

    [Fact]
    public void Compute_OtherSport_PrimaryIsUnsupported_ButHeartRateIsAvailable()
    {
        var (t, hr) = Constant(3600, 148);

        var withHr = LoadFormulas.Compute(new LoadInput(FormulaSport.Other, t, null, hr, null, MaxHeartRate: 190, RestingHeartRate: 50));
        var without = LoadFormulas.Compute(new LoadInput(FormulaSport.Other, t, null, hr, null));

        Assert.Equal("unsupported-sport", withHr.Value!.PrimaryOmittedReason);
        Assert.Equal("hr-banister-trimp", withHr.Method);
        Assert.Equal("unsupported-sport", without.OmissionReason);
    }

    [Fact]
    public void AlgorithmVersion_IsPresentAndStartsAtOne()
    {
        Assert.Equal(1, AlgorithmInfo.Version);
        var (t, p) = Constant(100, 200);
        Assert.Equal(AlgorithmInfo.Version, LoadFormulas.NormalizedPower(t, p).AlgorithmVersion);
        Assert.Equal(AlgorithmInfo.Version, LoadFormulas.PowerLoad(t, null, 200).AlgorithmVersion);   // anche quando omessa
    }
}
