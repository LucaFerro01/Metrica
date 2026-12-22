namespace Metrica.Analytics.Formulas.Tests;

/// <summary>
/// Carico pianificato di step a intensita' costante (DEC-002, DEC-003): parita' con le funzioni da serie su una serie
/// sintetica a 1 Hz di un'ora e casi di omissione.
/// </summary>
[Trait("Category", "Load")]
public sealed class PlannedLoadTests
{
    private const double Tolerance = 1e-9;

    private static (double[] Times, double?[] Values) Constant(int seconds, double value) =>
        (Enumerable.Range(0, seconds + 1).Select(i => (double)i).ToArray(), Enumerable.Repeat<double?>(value, seconds + 1).ToArray());

    private static void AssertParity(MetricResult<LoadValue> planned, MetricResult<LoadValue> series)
    {
        Assert.False(planned.IsOmitted);
        Assert.False(series.IsOmitted);
        Assert.Equal(series.Method, planned.Method);
        Assert.Equal(series.AlgorithmVersion, planned.AlgorithmVersion);
        Assert.Equal(series.Value!.Tss, planned.Value!.Tss, Tolerance);
        Assert.Equal(series.Value.DurationSeconds, planned.Value.DurationSeconds, Tolerance);
        Assert.Equal(series.Value.IntensityFactor.HasValue, planned.Value.IntensityFactor.HasValue);
        if (series.Value.IntensityFactor.HasValue)
        {
            Assert.Equal(series.Value.IntensityFactor.Value, planned.Value.IntensityFactor!.Value, Tolerance);
        }

        Assert.Empty(planned.Anomalies);
    }

    [Theory]
    [InlineData(0.55)]
    [InlineData(0.9)]
    [InlineData(1.0)]
    [InlineData(1.15)]
    public void PlannedPower_MatchesPowerLoadOnConstantSeries(double intensityFactor)
    {
        const double ftp = 250;
        var (t, p) = Constant(3600, ftp * intensityFactor);

        var planned = LoadFormulas.PlannedPowerLoad(3600, intensityFactor);

        AssertParity(planned, LoadFormulas.PowerLoad(t, p, ftp));
        Assert.Null(planned.Value!.NormalizedPower);
        Assert.Equal("power-np-coggan", planned.Method);
    }

    [Fact]
    public void PlannedPower_OneHourAtThreshold_IsTss100()
    {
        var r = LoadFormulas.PlannedPowerLoad(3600, 1.0);

        Assert.Equal(100.0, r.Value!.Tss, Tolerance);
        Assert.Equal(1.0, r.Value.IntensityFactor!.Value, Tolerance);
        Assert.Equal(3600, r.Value.DurationSeconds, Tolerance);
    }

    [Theory]
    [InlineData(900, 0.8)]
    [InlineData(3600, 0.95)]
    public void PlannedRun_MatchesRunLoadOnConstantSeries(double duration, double intensityFactor)
    {
        const double thresholdPace = 300; // 300 s/km = 3,333 m/s
        var speed = 1000 / thresholdPace * intensityFactor;
        var (t, v) = Constant((int)duration, speed);

        var planned = LoadFormulas.PlannedPaceLoad(FormulaSport.Run, duration, intensityFactor);

        AssertParity(planned, LoadFormulas.RunLoad(t, v, thresholdPace));
        Assert.Equal("pace-run-rtss", planned.Method);
        Assert.Null(planned.Value!.NormalizedPower);
    }

    [Theory]
    [InlineData(900, 0.8)]
    [InlineData(3600, 1.05)]
    public void PlannedSwim_MatchesSwimLoadOnConstantSeries(double duration, double intensityFactor)
    {
        const double css = 100; // 100 s/100 m = 1 m/s
        var speed = 100 / css * intensityFactor;
        var (t, v) = Constant((int)duration, speed);

        var planned = LoadFormulas.PlannedPaceLoad(FormulaSport.Swim, duration, intensityFactor);

        AssertParity(planned, LoadFormulas.SwimLoad(t, v, css));
        Assert.Equal("pace-swim-stss", planned.Method);
    }

    [Fact]
    public void PlannedPace_SwimUsesCubicExponent_RunUsesSquare()
    {
        var run = LoadFormulas.PlannedPaceLoad(FormulaSport.Run, 3600, 0.5).Value!.Tss;
        var swim = LoadFormulas.PlannedPaceLoad(FormulaSport.Swim, 3600, 0.5).Value!.Tss;

        Assert.Equal(25.0, run, Tolerance);
        Assert.Equal(12.5, swim, Tolerance);
    }

    [Theory]
    [InlineData(FormulaSport.Ride)]
    [InlineData(FormulaSport.Other)]
    public void PlannedPace_OtherSports_AreOmittedAsUnsupported(FormulaSport sport)
    {
        var r = LoadFormulas.PlannedPaceLoad(sport, 3600, 0.9);

        Assert.True(r.IsOmitted);
        Assert.Null(r.Value);
        Assert.Equal(OmissionReasons.UnsupportedSport, r.OmissionReason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(FormulaSex.Male)]
    [InlineData(FormulaSex.Female)]
    public void PlannedHeartRate_MatchesHeartRateLoadOnConstantSeries(FormulaSex? sex)
    {
        var (t, hr) = Constant(3600, 150);

        var planned = LoadFormulas.PlannedHeartRateLoad(3600, 150, 190, 50, sex);

        AssertParity(planned, LoadFormulas.HeartRateLoad(t, hr, 190, 50, sex));
        Assert.Null(planned.Value!.IntensityFactor);
        Assert.Null(planned.Value.NormalizedPower);
    }

    [Theory]
    [InlineData(null, "hr-banister-trimp")]
    [InlineData(FormulaSex.Male, "hr-banister-trimp-male")]
    [InlineData(FormulaSex.Female, "hr-banister-trimp-female")]
    public void PlannedHeartRate_MethodDependsOnSex(FormulaSex? sex, string expected)
    {
        Assert.Equal(expected, LoadFormulas.PlannedHeartRateLoad(600, 140, 190, 50, sex).Method);
    }

    [Fact]
    public void PlannedHeartRate_SexChangesCoefficients()
    {
        var male = LoadFormulas.PlannedHeartRateLoad(3600, 150, 190, 50, FormulaSex.Male).Value!.Tss;
        var female = LoadFormulas.PlannedHeartRateLoad(3600, 150, 190, 50, FormulaSex.Female).Value!.Tss;
        var unknown = LoadFormulas.PlannedHeartRateLoad(3600, 150, 190, 50).Value!.Tss;

        Assert.NotEqual(male, female);
        Assert.Equal(male, unknown, Tolerance);
    }

    [Theory]
    [InlineData(30)]   // sotto il riposo: x = 0
    [InlineData(250)]  // sopra il massimo: x = 1
    public void PlannedHeartRate_ClampsHeartRateReserve(double heartRate)
    {
        var raw = LoadFormulas.PlannedHeartRateLoad(1800, heartRate, 190, 50).Value!.Tss;
        var reference = heartRate < 50
            ? LoadFormulas.PlannedHeartRateLoad(1800, 50, 190, 50).Value!.Tss
            : LoadFormulas.PlannedHeartRateLoad(1800, 190, 190, 50).Value!.Tss;

        Assert.Equal(reference, raw, Tolerance);
        Assert.True(double.IsFinite(raw));
    }

    [Fact]
    public void PlannedHeartRate_MissingThresholds_AreOmitted()
    {
        Assert.Equal(OmissionReasons.MissingThreshold, LoadFormulas.PlannedHeartRateLoad(600, 140, null, 50).OmissionReason);
        Assert.Equal(OmissionReasons.MissingThreshold, LoadFormulas.PlannedHeartRateLoad(600, 140, 190, null).OmissionReason);
    }

    [Theory]
    [InlineData(50, 50)]
    [InlineData(40, 50)]
    [InlineData(190, 0)]
    [InlineData(190, -5)]
    [InlineData(double.NaN, 50)]
    [InlineData(190, double.PositiveInfinity)]
    public void PlannedHeartRate_InvalidThresholds_AreOmitted(double max, double rest)
    {
        var r = LoadFormulas.PlannedHeartRateLoad(600, 140, max, rest);

        Assert.True(r.IsOmitted);
        Assert.Equal(OmissionReasons.InvalidThreshold, r.OmissionReason);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidDuration_IsOmittedAsInvalidInput(double duration)
    {
        Assert.Equal(OmissionReasons.InvalidInput, LoadFormulas.PlannedPowerLoad(duration, 0.8).OmissionReason);
        Assert.Equal(OmissionReasons.InvalidInput, LoadFormulas.PlannedPaceLoad(FormulaSport.Run, duration, 0.8).OmissionReason);
        Assert.Equal(OmissionReasons.InvalidInput, LoadFormulas.PlannedPaceLoad(FormulaSport.Swim, duration, 0.8).OmissionReason);
        Assert.Equal(OmissionReasons.InvalidInput, LoadFormulas.PlannedHeartRateLoad(duration, 140, 190, 50).OmissionReason);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-0.5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void InvalidIntensityFactor_IsOmittedAsInvalidInput(double intensityFactor)
    {
        var power = LoadFormulas.PlannedPowerLoad(600, intensityFactor);
        var run = LoadFormulas.PlannedPaceLoad(FormulaSport.Run, 600, intensityFactor);

        Assert.True(power.IsOmitted);
        Assert.Null(power.Value);
        Assert.Equal(OmissionReasons.InvalidInput, power.OmissionReason);
        Assert.Equal(OmissionReasons.InvalidInput, run.OmissionReason);
        Assert.Equal("power-np-coggan", power.Method);
        Assert.Equal("pace-run-rtss", run.Method);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void PlannedHeartRate_NonFiniteHeartRate_IsOmittedAsInvalidInput(double heartRate)
    {
        Assert.Equal(OmissionReasons.InvalidInput, LoadFormulas.PlannedHeartRateLoad(600, heartRate, 190, 50).OmissionReason);
    }
}
