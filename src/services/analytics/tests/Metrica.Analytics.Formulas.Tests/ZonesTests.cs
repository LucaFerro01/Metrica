namespace Metrica.Analytics.Formulas.Tests;

/// <summary>Zone predefinite dalle soglie, limiti sostitutivi e tempo nelle zone (REQ-010, AC-009, REQ-013).</summary>
[Trait("Category", "Zones")]
public sealed class ZonesTests
{
    private const double Tol = 1e-9;

    private static ZoneModel Model(MetricResult<ZoneModel> r)
    {
        Assert.False(r.IsOmitted, r.OmissionReason);
        return r.Value!;
    }

    private static double[] Lowers(ZoneModel m) => m.Bands.Select(b => b.LowerBound).ToArray();

    [Fact]
    public void Heart_Karvonen_FiveZonesOnReserve()
    {
        // FC massima 190, a riposo 50: riserva 140. Limiti al 60, 70, 80, 90% della riserva: 50 + 140 * p =
        // 134, 148, 162, 176. Z1 parte da 0 (tutto cio' che sta sotto il 60% e' Z1), Z5 e' aperta.
        var result = Zones.HeartRate(190, 50);
        var model = Model(result);

        Assert.Equal("hr", model.Metric);
        Assert.Equal("hr-karvonen-5", result.Method);
        Assert.Equal(new double[] { 0, 134, 148, 162, 176 }, Lowers(model));
        Assert.Null(model.Bands[^1].UpperBound);
        Assert.Equal(134, model.Bands[0].UpperBound);
        Assert.Equal(AlgorithmInfo.Version, Zones.HeartRate(190, 50).AlgorithmVersion);
    }

    [Fact]
    public void Power_Coggan_SevenZonesOnFtp()
    {
        // FTP 200: limiti 55, 75, 90, 105, 120, 150% = 110, 150, 180, 210, 240, 300 W.
        var result = Zones.Power(200);
        var model = Model(result);

        Assert.Equal("power", model.Metric);
        Assert.Equal("power-coggan-7", result.Method);
        Assert.Equal(new double[] { 0, 110, 150, 180, 210, 240, 300 }, Lowers(model));
        Assert.Equal(7, model.Bands.Count);
    }

    [Fact]
    public void RunPace_FiveZonesOnThresholdPace_InSpeed()
    {
        // Soglia 300 s/km = 10/3 m/s. Limiti di ritmo 129, 114, 106, 99% della soglia: velocita' = v * 100 / pct.
        var model = Model(Zones.RunPace(300));
        var v = 1000.0 / 300;

        Assert.Equal("run_pace", model.Metric);
        Assert.Equal(5, model.Bands.Count);
        Assert.Equal(v * 100 / 129, model.Bands[1].LowerBound, 9);
        Assert.Equal(v * 100 / 114, model.Bands[2].LowerBound, 9);
        Assert.Equal(v * 100 / 106, model.Bands[3].LowerBound, 9);
        Assert.Equal(v * 100 / 99, model.Bands[4].LowerBound, 9);
        Assert.Equal(2.58398, model.Bands[1].LowerBound, 5);   // calcolato a mano: 3,33333 / 1,29
    }

    [Fact]
    public void SwimPace_FiveZonesOnCss_InSpeed()
    {
        // CSS 100 s/100 m = 1 m/s: i limiti sono 100/129, 100/114, 100/106, 100/99 m/s.
        var model = Model(Zones.SwimPace(100));

        Assert.Equal("swim_pace", model.Metric);
        Assert.Equal(1.0 * 100 / 129, model.Bands[1].LowerBound, 9);
        Assert.Equal(1.0 * 100 / 99, model.Bands[4].LowerBound, 9);
    }

    [Fact]
    public void MissingOrInvalidThresholds_AreOmittedWithReason()
    {
        Assert.Equal("missing-threshold", Zones.HeartRate(null, 50).OmissionReason);
        Assert.Equal("missing-threshold", Zones.HeartRate(190, null).OmissionReason);
        Assert.Equal("invalid-threshold", Zones.HeartRate(50, 50).OmissionReason);
        Assert.Equal("missing-threshold", Zones.Power(null).OmissionReason);
        Assert.Equal("invalid-threshold", Zones.Power(0).OmissionReason);
        Assert.Equal("missing-threshold", Zones.RunPace(null).OmissionReason);
        Assert.Equal("missing-threshold", Zones.SwimPace(null).OmissionReason);
        Assert.Null(Zones.Power(null).Value);
        Assert.Equal("power-coggan-7", Zones.Power(null).Method);   // il metodo e' dichiarato anche se omessa
    }

    [Fact]
    public void Pace_UnsupportedSport_IsOmittedWithReason()
    {
        Assert.Equal("unsupported-sport", Zones.Pace(FormulaSport.Ride, 300).OmissionReason);
        Assert.Equal("unsupported-sport", Zones.Pace(FormulaSport.Other, 300).OmissionReason);
        Assert.Equal("run_pace", Model(Zones.Pace(FormulaSport.Run, 300)).Metric);
        Assert.Equal("swim_pace", Model(Zones.Pace(FormulaSport.Swim, 100)).Metric);
    }

    [Fact]
    public void CustomLimits_ReplaceDefaultLimits()
    {
        var customResult = Zones.WithCustomLimits(Model(Zones.Power(200)), [100, 140, 170, 200, 230, 280]);
        var custom = Model(customResult);

        Assert.Equal("custom", customResult.Method);
        Assert.Equal("power", custom.Metric);
        Assert.Equal(new double[] { 0, 100, 140, 170, 200, 230, 280 }, Lowers(custom));

        // il valore 140 ora cade in Z3 (con i limiti predefiniti sarebbe in Z2)
        var inZones = Zones.TimeInZones(custom, [0, 1, 2], [140, 140, 140]);
        Assert.Equal(2, inZones.Value!.SecondsPerZone.ToList().FindIndex(s => s > 0));
    }

    [Fact]
    public void CustomLimits_Invalid_AreOmitted()
    {
        var model = Model(Zones.Power(200));

        Assert.Equal("invalid-limits", Zones.WithCustomLimits(model, [100, 140]).OmissionReason);                       // numero sbagliato
        Assert.Equal("invalid-limits", Zones.WithCustomLimits(model, [100, 140, 140, 200, 230, 280]).OmissionReason);   // non crescenti
        Assert.Equal("invalid-limits", Zones.WithCustomLimits(model, [0, 140, 170, 200, 230, 280]).OmissionReason);     // non positivo
        Assert.Equal("invalid-limits", Zones.WithCustomLimits(model, null).OmissionReason);
    }

    [Fact]
    public void TimeInZones_EdgeValues_LowerBoundBelongsToUpperZone()
    {
        // Limiti HR 134, 148, 162, 176 (a 1 Hz ogni valore vale 1 s). Il valore sul limite e' nella zona superiore.
        var model = Model(Zones.HeartRate(190, 50));
        double[] t = [0, 1, 2, 3, 4, 5, 6];
        double?[] hr = [133.99, 134, 147.99, 148, 176, 240, 100];   // l'ultimo campione non ha durata

        var r = Zones.TimeInZones(model, t, hr);

        // Z1: 133,99 | Z2: 134 e 147,99 | Z3: 148 | Z4: nessuno | Z5: 176 e 240 (240 e' il massimo ammesso)
        Assert.Equal([1, 2, 1, 0, 2], r.Value!.SecondsPerZone);
        Assert.Equal(6, r.Value.TotalSeconds, Tol);
        Assert.Equal("time-in-zones-hr", r.Method);
    }

    [Fact]
    public void TimeInZones_IrregularIntervals_UsesRealTimeDeltas()
    {
        // FTP 200: Z1 <110, Z2 <150, Z3 <180, Z4 <210, Z5 <240, Z6 <300, Z7 oltre.
        // t:      0     2.5   3     9     10    100   101   (il campione a 10 s precede una pausa di 90 s)
        // watt:   100   160   190   260   400   250   120
        // intervalli: 100 W per 2,5 s -> Z1; 160 W per 0,5 s -> Z3; 190 W per 6 s -> Z4; 260 W per 1 s -> Z6;
        //             400 W per 90 s -> pausa (esclusa); 250 W per 1 s -> Z6; l'ultimo non ha durata.
        var model = Model(Zones.Power(200));

        var r = Zones.TimeInZones(model, [0, 2.5, 3, 9, 10, 100, 101], [100, 160, 190, 260, 400, 250, 120]);

        Assert.Equal([2.5, 0, 0.5, 6, 0, 2, 0], r.Value!.SecondsPerZone);
        Assert.Equal(11, r.Value.TotalSeconds, Tol);
        var pause = Assert.Single(r.Anomalies);
        Assert.Equal("pause", pause.Kind);
        Assert.Equal(1, pause.Count);
        Assert.Equal(90, pause.AffectedSeconds, Tol);
        Assert.Equal(10, pause.FirstOffsetSeconds);
    }

    [Fact]
    public void TimeInZones_ImpossibleValues_AreDiscardedAndReported()
    {
        var model = Model(Zones.HeartRate(190, 50));
        // dropout a 0 bpm e artefatto a 300 bpm: fuori scala, scartati; gli altri 3 intervalli da 1 s contano.
        var r = Zones.TimeInZones(model, [0, 1, 2, 3, 4, 5], [150, 0, 150, 300, 150, 150]);

        Assert.Equal(3, r.Value!.TotalSeconds, Tol);
        var anomaly = Assert.Single(r.Anomalies);
        Assert.Equal("out-of-range", anomaly.Kind);
        Assert.Equal(2, anomaly.Count);
        Assert.Equal(1, anomaly.FirstOffsetSeconds);
        Assert.Equal(3, anomaly.LastOffsetSeconds);
    }

    [Fact]
    public void TimeInZones_MissingStream_IsOmittedWithReason()
    {
        var model = Model(Zones.HeartRate(190, 50));

        Assert.Equal("missing-stream", Zones.TimeInZones(model, [0, 1], null).OmissionReason);
        Assert.Equal("missing-stream", Zones.TimeInZones(model, null, [100, 100]).OmissionReason);
        Assert.Equal("missing-stream", Zones.TimeInZones(model, [0, 1, 2], [null, null, null]).OmissionReason);
        Assert.Equal("invalid-input", Zones.TimeInZones(model, [0, 1, 2], [100, 100]).OmissionReason);
    }
}
