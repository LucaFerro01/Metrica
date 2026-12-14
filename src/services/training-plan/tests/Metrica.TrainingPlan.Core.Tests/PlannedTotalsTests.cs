using Metrica.Analytics.Formulas;

namespace Metrica.TrainingPlan.Core.Tests;

public sealed class PlannedTotalsTests
{
    // Soglie sintetiche: FTP 250 W, soglia di corsa 4,0 m/s, CSS 1,0 m/s, FC max 190, a riposo 50.
    private static readonly AthleteThresholds Th = TargetResolutionTests.Th;
    private const double Tolerance = 1e-9;

    private static PlannedTotals Totals(WorkoutDocument document, AthleteThresholds? th = null, AthleteZones? zones = null)
    {
        var thresholds = th ?? Th;
        return PlannedTotals.Compute(StepResolver.Resolve(document, thresholds, zones ?? AthleteZones.Empty), thresholds);
    }

    private static WorkoutStep Step(StepDuration duration, AbsoluteTarget? absolute = null, RelativeTarget? relative = null, StepKind kind = StepKind.Work) =>
        new(kind, duration, relative, absolute);

    private static WorkoutDocument Doc(WorkoutSport sport, params WorkoutNode[] nodes) => WorkoutDocument.Single(sport, nodes);

    private static AthleteZones RunZone4() => AthleteZones.Of((ZoneMetric.RunPace, new ZoneSetInput(TargetUnit.SecondsPerKm, [new ZoneBand(4, 250, 200)])));

    /// <summary>hrTSS di Banister calcolato a mano: TRIMP(x) / TRIMP(0,85, un'ora) * 100.</summary>
    private static double HandHrTss(double seconds, double hr, double a, double b)
    {
        var x = (hr - 50) / (190 - 50);
        var trimp = seconds / 60 * x * a * Math.Exp(b * x);
        return trimp / (60 * 0.85 * a * Math.Exp(b * 0.85)) * 100;
    }

    // ---------- AC-001 ----------

    private static WorkoutDocument Ac001Template() => Doc(WorkoutSport.Run,
        Step(StepDuration.Time(600), AbsoluteTarget.Single(TargetUnit.MetersPerSecond, 3.0), kind: StepKind.Warmup),
        new RepeatBlock(5,
        [
            Step(StepDuration.Time(180), relative: RelativeTarget.InZone(ZoneMetric.RunPace, 4)),
            Step(StepDuration.Time(120), AbsoluteTarget.Range(TargetUnit.MetersPerSecond, 2.0, 3.0), kind: StepKind.Recovery),
        ]),
        Step(StepDuration.Time(600), AbsoluteTarget.Single(TargetUnit.MetersPerSecond, 3.0), kind: StepKind.Cooldown));

    [Fact]
    public void Ac001_Template_Has45Minutes_AndExactHandComputedLoad()
    {
        var totals = Totals(Ac001Template(), Th, RunZone4());

        Assert.Equal(2700, totals.DurationSeconds);
        Assert.False(totals.DurationPartial);

        // Lavoro: zona 4 = 200-250 s/km = 5,0-4,0 m/s, media 4,5; IF = 4,5/4,0 = 1,125; rTSS = 180/3600 * 1,125^2 * 100 = 6,328125
        // Recupero: media 2,5 m/s; IF = 0,625; 120/3600 * 0,625^2 * 100 = 1,30208333...
        // Riscaldamento e defaticamento: 3,0 m/s; IF = 0,75; 600/3600 * 0,75^2 * 100 = 9,375 ciascuno
        var expected = 2 * 9.375 + 5 * (6.328125 + 1.3020833333333333);
        Assert.Equal(56.90104166666667, expected, 9);
        Assert.Equal(expected, totals.LoadTss!.Value, 9);
        Assert.False(totals.LoadPartial);

        // incrocio con le funzioni di Formulas
        var viaFormulas = 2 * LoadFormulas.PlannedPaceLoad(FormulaSport.Run, 600, 0.75).Value!.Tss
            + 5 * (LoadFormulas.PlannedPaceLoad(FormulaSport.Run, 180, 1.125).Value!.Tss + LoadFormulas.PlannedPaceLoad(FormulaSport.Run, 120, 0.625).Value!.Tss);
        Assert.Equal(viaFormulas, totals.LoadTss.Value, 9);

        Assert.Equal(["pace-run-rtss"], totals.Methods);
        Assert.Equal(4, totals.StepLoads.Count);
        var work = totals.StepLoads[1];
        Assert.Equal(5, work.Repetitions);
        Assert.Equal(6.328125, work.Tss!.Value, 9);
        Assert.Equal(1.125, work.IntensityFactor!.Value, 9);
        Assert.Equal(5 * 6.328125, work.TotalTss!.Value, 9);
        Assert.Equal("pace-run-rtss", work.Method);
    }

    [Fact]
    public void Ac001_Distance_IsSpeedTimesTime_WithRepetitions()
    {
        var totals = Totals(Ac001Template(), Th, RunZone4());
        Assert.Equal(1800 + 5 * (180 * 4.5 + 120 * 2.5) + 1800, totals.DistanceMeters!.Value, 9);
        Assert.False(totals.DistancePartial);
    }

    [Fact]
    public void Repetitions_MultiplyDurationDistanceAndLoad_AcrossNestedBlocks()
    {
        var document = Doc(WorkoutSport.Run,
            new RepeatBlock(3, [new RepeatBlock(4, [Step(StepDuration.Time(60), AbsoluteTarget.Single(TargetUnit.MetersPerSecond, 4.0))])]));
        var totals = Totals(document);

        Assert.Equal(720, totals.DurationSeconds);
        Assert.Equal(2880, totals.DistanceMeters!.Value, 9);
        Assert.Equal(12 * (60.0 / 3600 * 100), totals.LoadTss!.Value, 9);
    }

    // ---------- AC-002 / AC-003 ----------

    [Fact]
    public void Ac002_RelativePrecedence_ChangesTheLoad()
    {
        var step = Step(StepDuration.Time(3600), AbsoluteTarget.Single(TargetUnit.Watt, 100), RelativeTarget.Percent(ZoneMetric.Power, 80));
        var totals = Totals(Doc(WorkoutSport.Ride, step));

        // relativo: 80% di 250 W = 200 W, IF 0,8 -> 64 TSS (non il 100 W assoluto, IF 0,4 -> 16)
        Assert.Equal(64, totals.LoadTss!.Value, 9);
        Assert.Equal("power-np-coggan", totals.StepLoads[0].Method);
    }

    [Fact]
    public void Ac003_RelativeWithoutThreshold_DurationDistanceKept_LoadNotComputableAndPartial()
    {
        var document = Doc(WorkoutSport.Run,
            Step(StepDuration.Time(600), relative: RelativeTarget.Percent(ZoneMetric.RunPace, 90)),
            Step(StepDuration.Distance(1000), AbsoluteTarget.Single(TargetUnit.SecondsPerKm, 250)));
        var th = Th with { RunThresholdSpeedMetersPerSecond = null };
        var totals = Totals(document, th);

        Assert.Equal(600 + 250, totals.DurationSeconds!.Value, 9);
        Assert.False(totals.DurationPartial);
        Assert.Equal(1000, totals.DistanceMeters!.Value, 9);   // il primo step non ha velocita': distanza parziale
        Assert.True(totals.DistancePartial);
        Assert.Equal([new PartialReason("nodes[0]", StepReasons.DistanceUnknown)], totals.DistancePartialReasons);

        Assert.Null(totals.StepLoads[0].Tss);
        Assert.Equal(StepReasons.MissingThreshold, totals.StepLoads[0].OmissionReason);
        Assert.Null(totals.StepLoads[0].Method);
        Assert.Equal(StepReasons.MissingThreshold, totals.StepLoads[1].OmissionReason);   // anche il secondo: manca la soglia
        Assert.Null(totals.LoadTss);
        Assert.True(totals.LoadPartial);
    }

    [Fact]
    public void Ac003_OnlyUnresolvedStepsAreExcluded_TotalIsPartialWithTheRest()
    {
        var document = Doc(WorkoutSport.Run,
            Step(StepDuration.Time(600), relative: RelativeTarget.Percent(ZoneMetric.Hr, 70)),
            Step(StepDuration.Time(3600), AbsoluteTarget.Single(TargetUnit.MetersPerSecond, 4.0)));
        var totals = Totals(document, new AthleteThresholds(RunThresholdSpeedMetersPerSecond: 4.0));

        Assert.Equal(100, totals.LoadTss!.Value, 9);
        Assert.True(totals.LoadPartial);
        Assert.Equal(4200, totals.DurationSeconds);
    }

    [Fact]
    public void EmptyThresholdsAndZones_StillGiveDurationAndDistanceFromTimeDistanceAndAbsoluteTargets()
    {
        var document = Doc(WorkoutSport.Run,
            Step(StepDuration.Time(600), AbsoluteTarget.Single(TargetUnit.SecondsPerKm, 300)),                   // 2000 m
            Step(StepDuration.Distance(1000), AbsoluteTarget.Single(TargetUnit.SecondsPerKm, 250)),               // 250 s
            new RepeatBlock(2, [Step(StepDuration.Time(120), relative: RelativeTarget.Percent(ZoneMetric.RunPace, 95))]),
            Step(StepDuration.Time(60), relative: RelativeTarget.InZone(ZoneMetric.Hr, 2)));
        var resolved = StepResolver.Resolve(document, AthleteThresholds.Empty, AthleteZones.Empty);
        var totals = PlannedTotals.Compute(resolved, AthleteThresholds.Empty);

        Assert.Equal(600 + 250 + 240 + 60, totals.DurationSeconds);
        Assert.False(totals.DurationPartial);
        Assert.Equal(2000 + 1000, totals.DistanceMeters!.Value, 9);
        Assert.True(totals.DistancePartial);   // gli step relativi non risolti non danno distanza
        Assert.Equal(2, resolved.Steps.Count(s => !s.Status.IsResolved));

        // i due step assoluti con velocita' hanno il carico non calcolabile (nessuna soglia), quindi nullo e parziale
        Assert.Null(totals.LoadTss);
        Assert.True(totals.LoadPartial);
        Assert.All(totals.StepLoads, l => Assert.NotNull(l.OmissionReason));
        Assert.Equal(StepReasons.MissingThreshold, totals.StepLoads[0].OmissionReason);
        Assert.Equal(StepReasons.MissingThreshold, totals.StepLoads[2].OmissionReason);
        Assert.Equal(StepReasons.MissingZone, totals.StepLoads[3].OmissionReason);
    }

    [Fact]
    public void NullThresholds_AreTreatedAsEmpty()
    {
        var resolved = StepResolver.Resolve(Samples.RunDocument(), AthleteThresholds.Empty, AthleteZones.Empty);
        var totals = PlannedTotals.Compute(resolved, null!);
        Assert.Equal(PlannedTotals.Compute(resolved, AthleteThresholds.Empty).DurationSeconds, totals.DurationSeconds);
    }

    // ---------- HR fallback ----------

    [Theory]
    [InlineData(null, "hr-banister-trimp", 0.64, 1.92)]
    [InlineData(FormulaSex.Male, "hr-banister-trimp-male", 0.64, 1.92)]
    [InlineData(FormulaSex.Female, "hr-banister-trimp-female", 0.86, 1.67)]
    public void RunStepWithOnlyHrTarget_FallsBackToHeartRate_WithSexCoefficients(FormulaSex? sex, string method, double a, double b)
    {
        // FC 140-160, punto medio 150
        var document = Doc(WorkoutSport.Run, Step(StepDuration.Time(1800), AbsoluteTarget.Range(TargetUnit.Bpm, 140, 160)));
        var totals = Totals(document, Th with { Sex = sex });

        var load = Assert.Single(totals.StepLoads);
        Assert.Equal(method, load.Method);
        Assert.Equal(HandHrTss(1800, 150, a, b), load.Tss!.Value, 9);
        Assert.Equal(LoadFormulas.PlannedHeartRateLoad(1800, 150, 190, 50, sex).Value!.Tss, load.Tss.Value, 9);
        Assert.Equal(StepReasons.NoSpeedTarget, load.PrimaryOmittedReason);
        Assert.Equal(load.Tss, totals.LoadTss);
        Assert.False(totals.LoadPartial);
    }

    [Fact]
    public void Female_DiffersFromMale()
    {
        var document = Doc(WorkoutSport.Run, Step(StepDuration.Time(1800), AbsoluteTarget.Single(TargetUnit.Bpm, 150)));
        Assert.NotEqual(Totals(document, Th with { Sex = FormulaSex.Male }).LoadTss, Totals(document, Th with { Sex = FormulaSex.Female }).LoadTss);
    }

    [Fact]
    public void RunStep_PrimaryPaceWinsOverHr_WhenBothApply()
    {
        // target relativo di ritmo risolto: il metodo e' il ritmo anche se esiste una soglia di FC
        var document = Doc(WorkoutSport.Run, Step(StepDuration.Time(3600), AbsoluteTarget.Range(TargetUnit.Bpm, 140, 160), RelativeTarget.Percent(ZoneMetric.RunPace, 100)));
        var load = Assert.Single(Totals(document).StepLoads);
        Assert.Equal("pace-run-rtss", load.Method);
        Assert.Null(load.PrimaryOmittedReason);
        Assert.Equal(100, load.Tss!.Value, 9);
    }

    [Fact]
    public void PaceStepWithoutThreshold_FallsBackToHr_WhenAnHrTargetIsAvailable()
    {
        // relativo di ritmo non risolvibile (manca la soglia) -> assoluto di FC -> ripiego sulla FC, motivo primario dichiarato
        var document = Doc(WorkoutSport.Run, Step(StepDuration.Time(1800), AbsoluteTarget.Single(TargetUnit.Bpm, 150), RelativeTarget.Percent(ZoneMetric.RunPace, 100)));
        var load = Assert.Single(Totals(document, Th with { RunThresholdSpeedMetersPerSecond = null }).StepLoads);
        Assert.Equal("hr-banister-trimp", load.Method);
        Assert.Equal(StepReasons.NoSpeedTarget, load.PrimaryOmittedReason);
    }

    [Fact]
    public void PaceTargetWithoutThreshold_NoHrTarget_IsNotComputable()
    {
        var document = Doc(WorkoutSport.Run, Step(StepDuration.Time(600), AbsoluteTarget.Single(TargetUnit.SecondsPerKm, 250)));
        var load = Assert.Single(Totals(document, Th with { RunThresholdSpeedMetersPerSecond = null }).StepLoads);
        Assert.Null(load.Tss);
        Assert.Equal(StepReasons.MissingThreshold, load.OmissionReason);
    }

    [Fact]
    public void HrTarget_WithoutHrMaxOrRest_OrInvalid_IsNotComputable()
    {
        var document = Doc(WorkoutSport.Run, Step(StepDuration.Time(600), AbsoluteTarget.Single(TargetUnit.Bpm, 150)));
        Assert.Equal(StepReasons.MissingThreshold, Totals(document, Th with { HrMax = null }).StepLoads[0].OmissionReason);
        Assert.Equal(StepReasons.MissingThreshold, Totals(document, Th with { HrRest = null }).StepLoads[0].OmissionReason);
        Assert.Equal(StepReasons.InvalidThreshold, Totals(document, Th with { HrMax = 50 }).StepLoads[0].OmissionReason);
        Assert.Equal(StepReasons.InvalidThreshold, Totals(document, Th with { HrMax = double.NaN }).StepLoads[0].OmissionReason);
    }

    [Fact]
    public void HrZoneWithOpenUpperBound_HasNoMidpoint_AndIsNotComputable()
    {
        var zones = AthleteZones.Of((ZoneMetric.Hr, new ZoneSetInput(TargetUnit.Bpm, [new ZoneBand(5, 170, null)])));
        var document = Doc(WorkoutSport.Run, Step(StepDuration.Time(600), relative: RelativeTarget.InZone(ZoneMetric.Hr, 5)));
        var load = Assert.Single(Totals(document, Th, zones).StepLoads);
        Assert.Equal(StepReasons.OpenEndedTarget, load.OmissionReason);
    }

    [Fact]
    public void HrZoneFromZones_UsesBandMidpoint()
    {
        var zones = AthleteZones.Of((ZoneMetric.Hr, new ZoneSetInput(TargetUnit.Bpm, [new ZoneBand(2, 120, 140)])));
        var document = Doc(WorkoutSport.Run, Step(StepDuration.Time(3600), relative: RelativeTarget.InZone(ZoneMetric.Hr, 2)));
        var load = Assert.Single(Totals(document, Th, zones).StepLoads);
        Assert.Equal(HandHrTss(3600, 130, 0.64, 1.92), load.Tss!.Value, 9);
    }

    // ---------- Ride ----------

    [Fact]
    public void RideStep_UsesPowerMethod_WithIntensityFromFtp()
    {
        var document = Doc(WorkoutSport.Ride, Step(StepDuration.Time(1800), AbsoluteTarget.Range(TargetUnit.Watt, 200, 300)));
        var load = Assert.Single(Totals(document).StepLoads);
        Assert.Equal("power-np-coggan", load.Method);
        Assert.Equal(1.0, load.IntensityFactor!.Value, 9);    // punto medio 250 W = FTP
        Assert.Equal(50, load.Tss!.Value, 9);
        Assert.Equal(LoadFormulas.PlannedPowerLoad(1800, 1.0).Value!.Tss, load.Tss.Value, 9);
    }

    [Fact]
    public void RideStepWithHrTarget_FallsBackToHr_WithNoPowerTargetReason()
    {
        var document = Doc(WorkoutSport.Ride, Step(StepDuration.Time(1800), AbsoluteTarget.Single(TargetUnit.Bpm, 140)));
        var load = Assert.Single(Totals(document).StepLoads);
        Assert.Equal("hr-banister-trimp", load.Method);
        Assert.Equal(StepReasons.NoPowerTarget, load.PrimaryOmittedReason);
    }

    [Fact]
    public void RideStepWithPowerAndNoFtp_IsNotComputable()
    {
        var document = Doc(WorkoutSport.Ride, Step(StepDuration.Time(1800), AbsoluteTarget.Single(TargetUnit.Watt, 200)));
        var totals = Totals(document, Th with { FtpWatts = null });
        Assert.Equal(StepReasons.MissingThreshold, totals.StepLoads[0].OmissionReason);
        Assert.Null(totals.LoadTss);
        Assert.True(totals.LoadPartial);
        Assert.Equal(1800, totals.DurationSeconds);
    }

    // ---------- Swim ----------

    [Fact]
    public void SwimDistanceStep_DerivesDurationFromPacePer100m_AndUsesSwimMethod()
    {
        // 400 m a 100 s/100 m (1,0 m/s = CSS) -> 400 s, IF 1, sTSS = 400/3600 * 100
        var document = Doc(WorkoutSport.Swim, Step(StepDuration.Distance(400), AbsoluteTarget.Single(TargetUnit.SecondsPer100m, 100)));
        var totals = Totals(document);

        Assert.Equal(400, totals.DurationSeconds!.Value, 9);
        Assert.Equal(400, totals.DistanceMeters!.Value, 9);
        Assert.Equal(400.0 / 3600 * 100, totals.LoadTss!.Value, 9);
        Assert.Equal("pace-swim-stss", totals.StepLoads[0].Method);
    }

    [Fact]
    public void SwimStep_AtTwoThirdsOfCss_UsesCubicExponent()
    {
        // 150 s/100 m = 0,6667 m/s -> IF 2/3 -> IF^3 = 8/27
        var document = Doc(WorkoutSport.Swim, Step(StepDuration.Time(3600), AbsoluteTarget.Single(TargetUnit.SecondsPer100m, 150)));
        var load = Assert.Single(Totals(document).StepLoads);
        Assert.Equal(100 * 8.0 / 27, load.Tss!.Value, 9);
        Assert.Equal(LoadFormulas.PlannedPaceLoad(FormulaSport.Swim, 3600, 2.0 / 3).Value!.Tss, load.Tss.Value, 9);
    }

    [Fact]
    public void SwimRelativeToCss_AndMissingCss()
    {
        var document = Doc(WorkoutSport.Swim, Step(StepDuration.Distance(200), relative: RelativeTarget.Percent(ZoneMetric.SwimPace, 100)));
        var ok = Totals(document);
        Assert.Equal(200, ok.DurationSeconds!.Value, 9);
        Assert.Equal(200.0 / 3600 * 100, ok.LoadTss!.Value, 9);

        var missing = Totals(document, Th with { CssMetersPerSecond = null });
        Assert.Equal(200, missing.DistanceMeters);
        Assert.Null(missing.DurationSeconds);
        Assert.True(missing.DurationPartial);
        Assert.Equal(StepReasons.MissingThreshold, missing.StepLoads[0].OmissionReason);
    }

    // ---------- Distance steps and open steps ----------

    [Fact]
    public void DistanceStepWithoutSpeedTarget_HasNoDuration_AndNoLoad()
    {
        var document = Doc(WorkoutSport.Run, Step(StepDuration.Distance(5000), AbsoluteTarget.Single(TargetUnit.Bpm, 150)));
        var totals = Totals(document);

        Assert.Null(totals.DurationSeconds);
        Assert.True(totals.DurationPartial);
        Assert.Equal([new PartialReason("nodes[0]", StepReasons.DurationUnknown)], totals.DurationPartialReasons);
        Assert.Equal(5000, totals.DistanceMeters);
        Assert.False(totals.DistancePartial);
        Assert.Equal(StepReasons.DurationUnknown, totals.StepLoads[0].OmissionReason);
        Assert.Null(totals.LoadTss);
        Assert.True(totals.LoadPartial);
    }

    [Fact]
    public void OpenStep_IsPartialForDurationDistanceAndLoad_WithReasons()
    {
        var document = Doc(WorkoutSport.Run,
            Step(StepDuration.Time(600), AbsoluteTarget.Single(TargetUnit.MetersPerSecond, 4.0)),
            Step(StepDuration.Open(), AbsoluteTarget.Single(TargetUnit.MetersPerSecond, 4.0), kind: StepKind.Cooldown));
        var totals = Totals(document);

        Assert.Equal(600, totals.DurationSeconds);
        Assert.True(totals.DurationPartial);
        Assert.Equal([new PartialReason("nodes[1]", StepReasons.OpenStep)], totals.DurationPartialReasons);
        Assert.True(totals.DistancePartial);
        Assert.Equal([new PartialReason("nodes[1]", StepReasons.OpenStep)], totals.DistancePartialReasons);
        Assert.Equal(StepReasons.OpenStep, totals.StepLoads[1].OmissionReason);
        Assert.True(totals.LoadPartial);
        Assert.Equal(600.0 / 3600 * 100, totals.LoadTss!.Value, 9);
    }

    [Fact]
    public void OnlyOpenStep_GivesNullTotals_AllPartial()
    {
        var totals = Totals(Doc(WorkoutSport.Run, Step(StepDuration.Open())));
        Assert.Null(totals.DurationSeconds);
        Assert.Null(totals.DistanceMeters);
        Assert.Null(totals.LoadTss);
        Assert.True(totals.DurationPartial && totals.DistancePartial && totals.LoadPartial);
    }

    [Fact]
    public void StepWithoutTarget_IsLoadNotComputable_WithNoTargetReason()
    {
        var totals = Totals(Doc(WorkoutSport.Run, Step(StepDuration.Time(300))));
        Assert.Equal(300, totals.DurationSeconds);
        Assert.Equal(StepReasons.NoTarget, totals.StepLoads[0].OmissionReason);
        Assert.True(totals.LoadPartial);
    }

    [Fact]
    public void ZeroLengthDuration_DoesNotProduceNonFiniteTotals()
    {
        var totals = Totals(Doc(WorkoutSport.Run, Step(StepDuration.Time(double.NaN), AbsoluteTarget.Single(TargetUnit.MetersPerSecond, 4.0))));
        Assert.Null(totals.DurationSeconds);
        Assert.Null(totals.DistanceMeters);
        Assert.Null(totals.LoadTss);
        Assert.Equal(StepReasons.InvalidDuration, totals.DurationPartialReasons[0].Reason);
    }

    // ---------- Multisport (AC-005) ----------

    private static WorkoutDocument Triathlon() => WorkoutDocument.Multisport(
    [
        new SportSegment(WorkoutSport.Swim, [Step(StepDuration.Distance(750), AbsoluteTarget.Single(TargetUnit.SecondsPer100m, 100))]),
        new TransitionSegment(120),
        new SportSegment(WorkoutSport.Ride, [Step(StepDuration.Time(3600), AbsoluteTarget.Single(TargetUnit.Watt, 200))]),
        new TransitionSegment(90),
        new SportSegment(WorkoutSport.Run, [Step(StepDuration.Distance(5000), AbsoluteTarget.Single(TargetUnit.SecondsPerKm, 250))]),
    ]);

    [Fact]
    public void Ac005_Multisport_IsTheSumOfSegments_TransitionsAddOnlyDuration()
    {
        var totals = Totals(Triathlon());

        // nuoto 750 s (IF 1), bici 3600 s (IF 0,8), corsa 1250 s (IF 1); transizioni 120 + 90
        Assert.Equal(750 + 120 + 3600 + 90 + 1250, totals.DurationSeconds!.Value, 9);
        Assert.False(totals.DurationPartial);

        var swim = 750.0 / 3600 * 100;
        var ride = 3600.0 / 3600 * 0.64 * 100;
        var run = 1250.0 / 3600 * 100;
        Assert.Equal(swim + ride + run, totals.LoadTss!.Value, 9);
        Assert.False(totals.LoadPartial);   // le transizioni non rendono il carico parziale
        Assert.Equal(3, totals.StepLoads.Count);
        Assert.Equal(["pace-swim-stss", "power-np-coggan", "pace-run-rtss"], totals.StepLoads.Select(l => l.Method));
        Assert.Equal([WorkoutSport.Swim, WorkoutSport.Ride, WorkoutSport.Run], totals.StepLoads.Select(l => l.Sport));
        Assert.Equal(["segments[0].nodes[0]", "segments[2].nodes[0]", "segments[4].nodes[0]"], totals.StepLoads.Select(l => l.Path));

        // distanza: nuoto e corsa dichiarate; la bici a potenza non ha velocita', quindi parziale
        Assert.Equal(5750, totals.DistanceMeters!.Value, 9);
        Assert.True(totals.DistancePartial);
        Assert.Equal([new PartialReason("segments[2].nodes[0]", StepReasons.DistanceUnknown)], totals.DistancePartialReasons);
    }

    [Fact]
    public void Ac005_Multisport_EachSegmentMatchesItsStandaloneTotals()
    {
        var multi = Totals(Triathlon());
        var standalone = new[]
        {
            Totals(Doc(WorkoutSport.Swim, Step(StepDuration.Distance(750), AbsoluteTarget.Single(TargetUnit.SecondsPer100m, 100)))),
            Totals(Doc(WorkoutSport.Ride, Step(StepDuration.Time(3600), AbsoluteTarget.Single(TargetUnit.Watt, 200)))),
            Totals(Doc(WorkoutSport.Run, Step(StepDuration.Distance(5000), AbsoluteTarget.Single(TargetUnit.SecondsPerKm, 250)))),
        };

        Assert.Equal(standalone.Sum(t => t.LoadTss!.Value), multi.LoadTss!.Value, 9);
        Assert.Equal(standalone.Sum(t => t.DurationSeconds!.Value) + 210, multi.DurationSeconds!.Value, 9);
    }

    [Fact]
    public void Multisport_SegmentLoadUsesItsOwnSportMethod_EvenWithTheSameTarget()
    {
        // lo stesso target HR in un segmento di corsa e in uno di bici: entrambi ripiegano sulla FC con il motivo del proprio sport
        var document = WorkoutDocument.Multisport(
        [
            new SportSegment(WorkoutSport.Run, [Step(StepDuration.Time(600), AbsoluteTarget.Single(TargetUnit.Bpm, 150))]),
            new SportSegment(WorkoutSport.Ride, [Step(StepDuration.Time(600), AbsoluteTarget.Single(TargetUnit.Bpm, 150))]),
        ]);
        var totals = Totals(document);
        Assert.Equal(StepReasons.NoSpeedTarget, totals.StepLoads[0].PrimaryOmittedReason);
        Assert.Equal(StepReasons.NoPowerTarget, totals.StepLoads[1].PrimaryOmittedReason);
    }

    [Fact]
    public void Multisport_WithEmptyThresholds_KeepsDurationAndTransitions()
    {
        var totals = Totals(Samples.Triathlon(), AthleteThresholds.Empty, AthleteZones.Empty);

        // nuoto a distanza con zona non risolta: durata ignota; bici a tempo e transizioni note; corsa a distanza con ritmo assoluto 300-330 s/km
        Assert.Equal(3600 + 120 + 90 + 5000 / ((1000 / 300.0 + 1000 / 330.0) / 2), totals.DurationSeconds!.Value, 9);
        Assert.Equal([new PartialReason("segments[0].nodes[0]", StepReasons.DurationUnknown)], totals.DurationPartialReasons);
        Assert.True(totals.DurationPartial);
        Assert.Null(totals.LoadTss);
        Assert.True(totals.LoadPartial);
    }

    [Fact]
    public void Total_IsDeterministic_AndDoesNotMutateInput()
    {
        var document = Ac001Template();
        var first = Totals(document, Th, RunZone4());
        var second = Totals(document, Th, RunZone4());
        Assert.Equal(first.LoadTss, second.LoadTss);
        Assert.Equal(first.DurationSeconds, second.DurationSeconds);
    }
}
