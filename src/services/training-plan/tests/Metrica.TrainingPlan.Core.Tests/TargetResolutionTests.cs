namespace Metrica.TrainingPlan.Core.Tests;

public sealed class TargetResolutionTests
{
    // Soglie sintetiche: FTP 250 W, soglia di corsa 4,0 m/s (250 s/km), CSS 1,0 m/s (100 s/100 m), FC max 190, a riposo 50.
    internal static readonly AthleteThresholds Th = new(250, 4.0, 1.0, 190, 50);

    private static WorkoutDocument Doc(WorkoutSport sport, params WorkoutNode[] nodes) => WorkoutDocument.Single(sport, nodes);

    private static ResolvedStep Only(ResolvedWorkout workout) => Assert.Single(workout.Steps);

    private static ResolvedStep ResolveOne(WorkoutSport sport, WorkoutStep step, AthleteThresholds? th = null, AthleteZones? zones = null) =>
        Only(StepResolver.Resolve(Doc(sport, step), th ?? Th, zones ?? AthleteZones.Empty));

    private static WorkoutStep Step(StepDuration duration, RelativeTarget? relative = null, AbsoluteTarget? absolute = null) =>
        new(StepKind.Work, duration, relative, absolute);

    private static AthleteZones PaceZones() => AthleteZones.Of(
        (ZoneMetric.RunPace, new ZoneSetInput(TargetUnit.SecondsPerKm,
        [
            new ZoneBand(1, null, 300),
            new ZoneBand(4, 250, 200),
            new ZoneBand(5, 200, null),
        ])),
        (ZoneMetric.Hr, new ZoneSetInput(TargetUnit.Bpm, [new ZoneBand(2, 120, 140), new ZoneBand(5, 170, null)])));

    [Fact]
    public void Ac002_RelativeTakesPrecedenceOverAbsolute_AndOriginIsReported()
    {
        var step = ResolveOne(WorkoutSport.Ride, Step(StepDuration.Time(600), RelativeTarget.Percent(ZoneMetric.Power, 95), AbsoluteTarget.Range(TargetUnit.Watt, 100, 120)));

        Assert.True(step.Status.IsResolved);
        Assert.Equal(TargetOrigin.Relative, step.Origin);
        Assert.Equal(RelativeBasis.PercentOfThreshold, step.Basis);
        Assert.Equal(new ResolvedTarget(TargetUnit.Watt, 237.5, 237.5), step.Target);
    }

    [Fact]
    public void Absolute_IsUsedWhenRelativeCannotBeResolved_AndReasonIsKept()
    {
        var step = ResolveOne(WorkoutSport.Ride, Step(StepDuration.Time(600), RelativeTarget.Percent(ZoneMetric.Power, 95), AbsoluteTarget.Range(TargetUnit.Watt, 100, 120)), AthleteThresholds.Empty);

        Assert.True(step.Status.IsResolved);
        Assert.Equal(TargetOrigin.Absolute, step.Origin);
        Assert.Null(step.Basis);
        Assert.Equal(new ResolvedTarget(TargetUnit.Watt, 100, 120), step.Target);
        Assert.Equal(StepReasons.MissingThreshold, step.RelativeUnresolvedReason);
    }

    [Fact]
    public void Ac003_RelativeWithoutThreshold_IsUnresolved_ButDurationAndDistanceAreKept()
    {
        var run = ResolveOne(WorkoutSport.Run, Step(StepDuration.Time(300), RelativeTarget.Percent(ZoneMetric.RunPace, 95, 100)), AthleteThresholds.Empty);
        Assert.False(run.Status.IsResolved);
        Assert.Equal(StepReasons.MissingThreshold, run.Status.Reason);
        Assert.Equal(TargetOrigin.None, run.Origin);
        Assert.Null(run.Target);
        Assert.Equal(300, run.DurationSeconds);

        var dist = ResolveOne(WorkoutSport.Run, Step(StepDuration.Distance(1000), RelativeTarget.Percent(ZoneMetric.RunPace, 95, 100)), AthleteThresholds.Empty);
        Assert.Equal(1000, dist.DistanceMeters);
        Assert.Null(dist.DurationSeconds);
        Assert.Equal(StepReasons.DurationUnknown, dist.DurationUnknownReason);
    }

    [Fact]
    public void ThresholdsMissingIndividually_OnlyAffectTheirOwnMetric()
    {
        var steps = new (ZoneMetric Metric, WorkoutSport Sport)[]
        {
            (ZoneMetric.Power, WorkoutSport.Ride), (ZoneMetric.RunPace, WorkoutSport.Run), (ZoneMetric.SwimPace, WorkoutSport.Swim), (ZoneMetric.Hr, WorkoutSport.Run),
        };
        var missing = new AthleteThresholds[]
        {
            Th with { FtpWatts = null }, Th with { RunThresholdSpeedMetersPerSecond = null }, Th with { CssMetersPerSecond = null }, Th with { HrMax = null },
        };

        for (var i = 0; i < steps.Length; i++)
        {
            for (var j = 0; j < missing.Length; j++)
            {
                var step = ResolveOne(steps[i].Sport, Step(StepDuration.Time(60), RelativeTarget.Percent(steps[i].Metric, 90)), missing[j]);
                Assert.Equal(i != j, step.Status.IsResolved);
                if (i == j)
                {
                    Assert.Equal(StepReasons.MissingThreshold, step.Status.Reason);
                }
            }
        }
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-3.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidThreshold_IsUnresolvedWithInvalidThreshold(double value)
    {
        var step = ResolveOne(WorkoutSport.Ride, Step(StepDuration.Time(60), RelativeTarget.Percent(ZoneMetric.Power, 90)), Th with { FtpWatts = value });
        Assert.Equal(StepReasons.InvalidThreshold, step.Status.Reason);
    }

    [Fact]
    public void NoTarget_IsUnresolvedWithNoTarget()
    {
        var step = ResolveOne(WorkoutSport.Run, Step(StepDuration.Time(60)));
        Assert.Equal(StepReasons.NoTarget, step.Status.Reason);
        Assert.Equal(TargetOrigin.None, step.Origin);
        Assert.Equal(60, step.DurationSeconds);
    }

    [Fact]
    public void PercentOfHrMax_And_Ftp_Range()
    {
        var hr = ResolveOne(WorkoutSport.Run, Step(StepDuration.Time(60), RelativeTarget.Percent(ZoneMetric.Hr, 80, 90)));
        Assert.Equal(new ResolvedTarget(TargetUnit.Bpm, 152, 171), hr.Target);

        var power = ResolveOne(WorkoutSport.Ride, Step(StepDuration.Time(60), RelativeTarget.Percent(ZoneMetric.Power, 100, 120)));
        Assert.Equal(new ResolvedTarget(TargetUnit.Watt, 250, 300), power.Target);
    }

    [Fact]
    public void PercentOnRunPace_AppliesToSpeed_AndConvertsToSecondsPerKm()
    {
        // 95%-100% di 4,0 m/s: 3,8 m/s (263,157... s/km, piu' lento) e 4,0 m/s (250 s/km, piu' veloce)
        var step = ResolveOne(WorkoutSport.Run, Step(StepDuration.Time(60), RelativeTarget.Percent(ZoneMetric.RunPace, 95, 100)));

        Assert.Equal(TargetUnit.SecondsPerKm, step.Target!.Unit);
        Assert.Equal(250, step.Target.Min!.Value, 9);
        Assert.Equal(1000 / 3.8, step.Target.Max!.Value, 9);
        Assert.True(step.Target.Min < step.Target.Max);
    }

    [Fact]
    public void PercentOnSwimPace_UsesCss_AndSecondsPer100m()
    {
        // CSS 1,0 m/s = 100 s/100 m; 90% -> 0,9 m/s -> 111,1 s/100 m; 105% -> 95,238 s/100 m
        var step = ResolveOne(WorkoutSport.Swim, Step(StepDuration.Distance(100), RelativeTarget.Percent(ZoneMetric.SwimPace, 90, 105)));

        Assert.Equal(TargetUnit.SecondsPer100m, step.Target!.Unit);
        Assert.Equal(100 / 1.05, step.Target.Min!.Value, 9);
        Assert.Equal(100 / 0.9, step.Target.Max!.Value, 9);
        // distanza 100 m a velocita' media dei due limiti
        var expectedSpeed = (1.05 + 0.9) / 2;
        Assert.Equal(expectedSpeed, step.TargetSpeedMetersPerSecond!.Value, 9);
        Assert.Equal(100 / expectedSpeed, step.DurationSeconds!.Value, 9);
    }

    [Fact]
    public void PercentRangeGivenInReverse_IsNormalized()
    {
        var step = ResolveOne(WorkoutSport.Ride, Step(StepDuration.Time(60), new RelativeTarget(ZoneMetric.Power, null, 120, 100)));
        Assert.Equal(new ResolvedTarget(TargetUnit.Watt, 250, 300), step.Target);
    }

    [Fact]
    public void ZoneOnPace_BoundsAreOrdered_LowerBoundIsTheSlowerValue()
    {
        var step = ResolveOne(WorkoutSport.Run, Step(StepDuration.Time(60), RelativeTarget.InZone(ZoneMetric.RunPace, 4)), Th, PaceZones());

        Assert.Equal(TargetOrigin.Relative, step.Origin);
        Assert.Equal(RelativeBasis.Zone, step.Basis);
        Assert.Equal(new ResolvedTarget(TargetUnit.SecondsPerKm, 200, 250), step.Target);
    }

    [Fact]
    public void ZoneWithOpenBound_KeepsTheBoundOpen()
    {
        var zones = PaceZones();
        var slow = ResolveOne(WorkoutSport.Run, Step(StepDuration.Time(60), RelativeTarget.InZone(ZoneMetric.RunPace, 1)), Th, zones);
        Assert.Equal(new ResolvedTarget(TargetUnit.SecondsPerKm, 300, null), slow.Target);   // ritmo: il limite inferiore (lento) e' aperto, quindi il massimo numerico
        Assert.Null(slow.TargetSpeedMetersPerSecond);

        var fast = ResolveOne(WorkoutSport.Run, Step(StepDuration.Time(60), RelativeTarget.InZone(ZoneMetric.RunPace, 5)), Th, zones);
        Assert.Equal(new ResolvedTarget(TargetUnit.SecondsPerKm, null, 200), fast.Target);   // il limite superiore (veloce) e' aperto, quindi il minimo numerico

        var hr = ResolveOne(WorkoutSport.Run, Step(StepDuration.Time(60), RelativeTarget.InZone(ZoneMetric.Hr, 5)), Th, zones);
        Assert.Equal(new ResolvedTarget(TargetUnit.Bpm, 170, null), hr.Target);
        Assert.Null(hr.Target!.Midpoint);
    }

    [Fact]
    public void Zone_NeedsNoThreshold()
    {
        var step = ResolveOne(WorkoutSport.Run, Step(StepDuration.Time(60), RelativeTarget.InZone(ZoneMetric.Hr, 2)), AthleteThresholds.Empty, PaceZones());
        Assert.Equal(new ResolvedTarget(TargetUnit.Bpm, 120, 140), step.Target);
    }

    [Fact]
    public void ZoneMissing_OmittedOrUnknownNumber_IsUnresolvedWithMissingZone()
    {
        var omitted = AthleteZones.Of((ZoneMetric.Hr, new ZoneSetInput(TargetUnit.Bpm, null, "missing-threshold")));

        var none = ResolveOne(WorkoutSport.Run, Step(StepDuration.Time(60), RelativeTarget.InZone(ZoneMetric.Hr, 2)), Th, AthleteZones.Empty);
        Assert.Equal(StepReasons.MissingZone, none.Status.Reason);

        var withReason = ResolveOne(WorkoutSport.Run, Step(StepDuration.Time(60), RelativeTarget.InZone(ZoneMetric.Hr, 2)), Th, omitted);
        Assert.Equal(StepReasons.MissingZone, withReason.Status.Reason);
        Assert.Equal("missing-threshold", withReason.Status.Detail);

        var unknown = ResolveOne(WorkoutSport.Run, Step(StepDuration.Time(60), RelativeTarget.InZone(ZoneMetric.Hr, 4)), Th, PaceZones());
        Assert.Equal(StepReasons.MissingZone, unknown.Status.Reason);
        Assert.Equal("zone-not-found", unknown.Status.Detail);
    }

    [Fact]
    public void ZoneWithWrongUnit_OrBadBounds_IsInvalidZone()
    {
        var wrongUnit = AthleteZones.Of((ZoneMetric.Hr, new ZoneSetInput(TargetUnit.Watt, [new ZoneBand(2, 120, 140)])));
        var nan = AthleteZones.Of((ZoneMetric.Hr, new ZoneSetInput(TargetUnit.Bpm, [new ZoneBand(2, double.NaN, 140)])));
        var bothOpen = AthleteZones.Of((ZoneMetric.Hr, new ZoneSetInput(TargetUnit.Bpm, [new ZoneBand(2, null, null)])));

        foreach (var zones in new[] { wrongUnit, nan, bothOpen })
        {
            var step = ResolveOne(WorkoutSport.Run, Step(StepDuration.Time(60), RelativeTarget.InZone(ZoneMetric.Hr, 2)), Th, zones);
            Assert.Equal(StepReasons.InvalidZone, step.Status.Reason);
        }
    }

    [Fact]
    public void ZoneMissing_FallsBackToAbsolute()
    {
        var step = ResolveOne(WorkoutSport.Run,
            Step(StepDuration.Time(60), RelativeTarget.InZone(ZoneMetric.Hr, 2), AbsoluteTarget.Range(TargetUnit.Bpm, 130, 140)), Th, AthleteZones.Empty);
        Assert.Equal(TargetOrigin.Absolute, step.Origin);
        Assert.Equal(StepReasons.MissingZone, step.RelativeUnresolvedReason);
    }

    [Fact]
    public void InvalidAbsoluteValues_AreUnresolvedWithInvalidTarget()
    {
        foreach (var bad in new[] { AbsoluteTarget.Range(TargetUnit.Watt, double.NaN, 200), AbsoluteTarget.Range(TargetUnit.Watt, 100, double.PositiveInfinity), AbsoluteTarget.Range(TargetUnit.Watt, -1, 200), AbsoluteTarget.Range(TargetUnit.Watt, 300, 200) })
        {
            var step = ResolveOne(WorkoutSport.Ride, Step(StepDuration.Time(60), null, bad));
            Assert.Equal(StepReasons.InvalidTarget, step.Status.Reason);
        }

        var empty = ResolveOne(WorkoutSport.Ride, Step(StepDuration.Time(60), null, new AbsoluteTarget(TargetUnit.Watt, null, null)));
        Assert.Equal(StepReasons.NoTarget, empty.Status.Reason);
    }

    [Fact]
    public void InvalidPercent_IsInvalidTarget()
    {
        var step = ResolveOne(WorkoutSport.Ride, Step(StepDuration.Time(60), new RelativeTarget(ZoneMetric.Power, null, double.NaN, 100)));
        Assert.Equal(StepReasons.InvalidTarget, step.Status.Reason);
        var none = ResolveOne(WorkoutSport.Ride, Step(StepDuration.Time(60), new RelativeTarget(ZoneMetric.Power, null, null, null)));
        Assert.Equal(StepReasons.InvalidTarget, none.Status.Reason);
    }

    [Fact]
    public void DistanceStep_DerivesDuration_FromSpeedOfTheTarget()
    {
        // 1000 m a 250 s/km (4 m/s) -> 250 s; con intervallo 240-260 s/km: media delle velocita'
        var single = ResolveOne(WorkoutSport.Run, Step(StepDuration.Distance(1000), null, AbsoluteTarget.Single(TargetUnit.SecondsPerKm, 250)));
        Assert.Equal(250, single.DurationSeconds!.Value, 9);

        var range = ResolveOne(WorkoutSport.Run, Step(StepDuration.Distance(1000), null, AbsoluteTarget.Range(TargetUnit.SecondsPerKm, 200, 250)));
        Assert.Equal(1000 / ((5.0 + 4.0) / 2), range.DurationSeconds!.Value, 9);

        var ms = ResolveOne(WorkoutSport.Ride, Step(StepDuration.Distance(10_000), null, AbsoluteTarget.Single(TargetUnit.MetersPerSecond, 10)));
        Assert.Equal(1000, ms.DurationSeconds);
    }

    [Fact]
    public void TimeStep_DerivesDistance_OnlyWithASpeedTarget()
    {
        var withSpeed = ResolveOne(WorkoutSport.Run, Step(StepDuration.Time(600), null, AbsoluteTarget.Single(TargetUnit.SecondsPerKm, 250)));
        Assert.Equal(2400, withSpeed.DistanceMeters!.Value, 9);

        var hrOnly = ResolveOne(WorkoutSport.Run, Step(StepDuration.Time(600), null, AbsoluteTarget.Range(TargetUnit.Bpm, 130, 140)));
        Assert.Null(hrOnly.DistanceMeters);
        Assert.Equal(StepReasons.DistanceUnknown, hrOnly.DistanceUnknownReason);
    }

    [Fact]
    public void OpenStep_KeepsDurationAndDistanceUnknown()
    {
        var step = ResolveOne(WorkoutSport.Run, Step(StepDuration.Open(), null, AbsoluteTarget.Single(TargetUnit.SecondsPerKm, 250)));
        Assert.Null(step.DurationSeconds);
        Assert.Null(step.DistanceMeters);
        Assert.Equal(StepReasons.OpenStep, step.DurationUnknownReason);
        Assert.Equal(StepReasons.OpenStep, step.DistanceUnknownReason);
        Assert.True(step.Status.IsResolved);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(0.0)]
    [InlineData(-5.0)]
    [InlineData(double.PositiveInfinity)]
    public void NonFiniteOrNonPositiveDuration_IsUnknown(double value)
    {
        var step = ResolveOne(WorkoutSport.Run, Step(StepDuration.Time(value), null, AbsoluteTarget.Single(TargetUnit.SecondsPerKm, 250)));
        Assert.Null(step.DurationSeconds);
        Assert.Equal(StepReasons.InvalidDuration, step.DurationUnknownReason);
    }

    [Fact]
    public void Repetitions_MultiplyAcrossNestedBlocks_AndPathsFollowTheValidator()
    {
        var document = Doc(WorkoutSport.Run,
            new WorkoutStep(StepKind.Warmup, StepDuration.Time(60)),
            new RepeatBlock(3,
            [
                new RepeatBlock(4, [new WorkoutStep(StepKind.Work, StepDuration.Time(30))]),
                new WorkoutStep(StepKind.Recovery, StepDuration.Time(10)),
            ]));

        var steps = StepResolver.Resolve(document, Th, AthleteZones.Empty).Steps.ToList();

        Assert.Equal(["nodes[0]", "nodes[1].children[0].children[0]", "nodes[1].children[1]"], steps.Select(s => s.Path));
        Assert.Equal([1L, 12L, 3L], steps.Select(s => s.Repetitions));
    }

    [Fact]
    public void Multisport_ResolvesEachSegmentWithItsOwnSport_AndTransitionsHaveNoSteps()
    {
        var resolved = StepResolver.Resolve(Samples.Triathlon(), Th, AthleteZones.Empty);

        Assert.Equal([WorkoutSport.Swim, null, WorkoutSport.Ride, null, WorkoutSport.Run], resolved.Segments.Select(s => s.Sport));
        Assert.Equal(["segments[0]", "segments[1]", "segments[2]", "segments[3]", "segments[4]"], resolved.Segments.Select(s => s.Path));
        Assert.Equal([120d, 90d], resolved.Segments.Where(s => s.IsTransition).Select(s => s.TransitionSeconds!.Value));
        Assert.All(resolved.Segments.Where(s => s.IsTransition), s => Assert.Empty(s.Steps));
        Assert.Equal("segments[2].nodes[0]", resolved.Segments[2].Steps[0].Path);
        // le zone non ci sono: nuoto e bici non risolti, la corsa ha l'assoluto
        Assert.False(resolved.Segments[0].Steps[0].Status.IsResolved);
        Assert.Equal(TargetOrigin.Absolute, resolved.Segments[4].Steps[0].Origin);
    }

    [Fact]
    public void EmptyInputs_AreTheSameAsNullInputs()
    {
        var withNull = StepResolver.Resolve(Samples.RunDocument(), null!, null!);
        var withEmpty = StepResolver.Resolve(Samples.RunDocument(), AthleteThresholds.Empty, AthleteZones.Empty);
        Assert.Equal(withEmpty.Steps.Select(s => (s.Path, s.Status)), withNull.Steps.Select(s => (s.Path, s.Status)));
    }
}
