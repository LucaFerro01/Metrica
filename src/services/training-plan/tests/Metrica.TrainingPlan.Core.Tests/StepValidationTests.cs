using Metrica.Analytics.Formulas;
using static Metrica.TrainingPlan.Core.Tests.Samples;

namespace Metrica.TrainingPlan.Core.Tests;

public sealed class StepModelTests
{
    [Fact]
    public void ValidDocuments_HaveNoErrors()
    {
        Assert.Empty(Check(RunDocument(), "Ripetute 5x1000"));
        Assert.Empty(Check(RideDocument()));
        Assert.Empty(Check(SwimDocument()));
        Assert.Empty(Check(Triathlon()));
    }

    [Fact]
    public void Documents_CarryTheCurrentSchemaVersion()
    {
        Assert.Equal(1, WorkoutDocument.CurrentSchemaVersion);
        Assert.Equal(1, RunDocument().SchemaVersion);
        Assert.Equal(1, Triathlon().SchemaVersion);
    }

    [Fact]
    public void ZoneCounts_MatchTheAnalyticsZoneModels()
    {
        Assert.Equal(Zones.HeartRate(190, 50).Value!.Bands.Count, WorkoutLimits.ZoneCount(ZoneMetric.Hr));
        Assert.Equal(Zones.Power(250).Value!.Bands.Count, WorkoutLimits.ZoneCount(ZoneMetric.Power));
        Assert.Equal(Zones.RunPace(300).Value!.Bands.Count, WorkoutLimits.ZoneCount(ZoneMetric.RunPace));
        Assert.Equal(Zones.SwimPace(100).Value!.Bands.Count, WorkoutLimits.ZoneCount(ZoneMetric.SwimPace));
    }

    [Fact]
    public void Threshold_IsDerivedFromTheMetric()
    {
        Assert.Equal(ThresholdKind.HrMax, RelativeTarget.Percent(ZoneMetric.Hr, 80).Threshold);
        Assert.Equal(ThresholdKind.Ftp, RelativeTarget.Percent(ZoneMetric.Power, 80).Threshold);
        Assert.Equal(ThresholdKind.RunThresholdPace, RelativeTarget.Percent(ZoneMetric.RunPace, 80).Threshold);
        Assert.Equal(ThresholdKind.Css, RelativeTarget.Percent(ZoneMetric.SwimPace, 80).Threshold);
    }

    [Fact]
    public void SingleValueFactories_SetMinEqualMax()
    {
        var absolute = AbsoluteTarget.Single(TargetUnit.Watt, 250);
        var relative = RelativeTarget.Percent(ZoneMetric.Power, 90);
        Assert.Equal((250.0, 250.0), (absolute.Min, absolute.Max));
        Assert.Equal((90.0, 90.0), (relative.PercentMin, relative.PercentMax));
    }
}

public sealed class StepValidationTests
{
    [Fact]
    public void Name_IsOptional_AndTrimmedBeforeTheLengthCheck()
    {
        Assert.Empty(Check(RunDocument(), null));
        Assert.Empty(Check(RunDocument(), "  a  "));
        Assert.Empty(Check(RunDocument(), new string('a', 120)));
        Assert.Empty(Check(RunDocument(), " " + new string('a', 120) + " "));
    }

    [Theory]
    [InlineData("", "required")]
    [InlineData("   ", "required")]
    public void Name_Empty(string name, string type) => AssertSingle(Check(RunDocument(), name), "name", type);

    [Fact]
    public void Name_TooLong() => AssertSingle(Check(RunDocument(), new string('a', 121)), "name", "out-of-range");

    [Fact]
    public void SchemaVersion_MustBeCurrent() =>
        AssertSingle(Check(new WorkoutDocument(2, WorkoutSport.Run, [Work()], null)), "schemaVersion", "out-of-range");

    [Fact]
    public void UndefinedSport_IsInvalidType() =>
        AssertSingle(Check(new WorkoutDocument(1, (WorkoutSport)42, [Work()], null)), "sport", "invalid-type");

    [Theory]
    [InlineData(2, true)]
    [InlineData(99, true)]
    [InlineData(1, false)]
    [InlineData(0, false)]
    [InlineData(100, false)]
    [InlineData(-3, false)]
    public void Repetitions_AreBetween2And99(int repetitions, bool valid)
    {
        var errors = Check(Run(Work(), new RepeatBlock(repetitions, [Work()])));
        if (valid) { Assert.Empty(errors); }
        else { AssertSingle(errors, "nodes[1].repetitions", "out-of-range"); }
    }

    [Fact]
    public void EmptyOrMissingChildren_AreRequired()
    {
        AssertSingle(Check(Run(new RepeatBlock(3, []))), "nodes[0].children", "required");
        AssertSingle(Check(Run(new RepeatBlock(3, null!))), "nodes[0].children", "required");
    }

    [Fact]
    public void EmptyOrMissingRoot_IsRequired()
    {
        AssertSingle(Check(Run()), "nodes", "required");
        AssertSingle(Check(new WorkoutDocument(1, WorkoutSport.Run, null, null)), "nodes", "required");
    }

    [Fact]
    public void MissingDuration_IsRequired() =>
        AssertSingle(Check(Run(new WorkoutStep(StepKind.Work, null))), "nodes[0].duration", "required");

    [Fact]
    public void DurationValue_Rules()
    {
        AssertSingle(Check(Run(new WorkoutStep(StepKind.Work, new StepDuration(DurationKind.Time, null)))), "nodes[0].duration.value", "required");
        AssertSingle(Check(Run(new WorkoutStep(StepKind.Work, new StepDuration(DurationKind.Distance, null)))), "nodes[0].duration.value", "required");
        AssertSingle(Check(Run(new WorkoutStep(StepKind.Work, new StepDuration(DurationKind.Open, 5)))), "nodes[0].duration.value", "invalid-type");
        AssertSingle(Check(Run(new WorkoutStep(StepKind.Work, new StepDuration((DurationKind)9, null)))), "nodes[0].duration.kind", "invalid-type");
        Assert.Empty(Check(Run(new WorkoutStep(StepKind.Work, StepDuration.Open()))));
    }

    [Theory]
    [InlineData(0.0, "out-of-range")]
    [InlineData(-1.0, "out-of-range")]
    [InlineData(172801.0, "out-of-range")]
    [InlineData(double.NaN, "not-finite")]
    [InlineData(double.PositiveInfinity, "not-finite")]
    [InlineData(double.NegativeInfinity, "not-finite")]
    public void TimeDuration_Invalid(double seconds, string type) =>
        AssertSingle(Check(Run(Work(), Work(), Work(seconds))), "nodes[2].duration.value", type);

    [Theory]
    [InlineData(0.0, "out-of-range")]
    [InlineData(1_000_001.0, "out-of-range")]
    [InlineData(double.NaN, "not-finite")]
    public void DistanceDuration_Invalid(double meters, string type) =>
        AssertSingle(Check(Run(new WorkoutStep(StepKind.Work, StepDuration.Distance(meters)))), "nodes[0].duration.value", type);

    [Fact]
    public void DurationLimits_AreInclusive()
    {
        Assert.Empty(Check(Run(Work(172_800))));
        Assert.Empty(Check(Run(new WorkoutStep(StepKind.Work, StepDuration.Distance(1_000_000)))));
        Assert.Empty(Check(Run(Work(0.5))));
    }

    [Fact]
    public void Label_UpTo200Chars()
    {
        Assert.Empty(Check(Run(new WorkoutStep(StepKind.Work, StepDuration.Time(60), null, null, new string('x', 200)))));
        AssertSingle(Check(Run(new WorkoutStep(StepKind.Work, StepDuration.Time(60), null, null, new string('x', 201)))), "nodes[0].label", "out-of-range");
    }

    [Fact]
    public void UndefinedStepKind_IsInvalidType() =>
        AssertSingle(Check(Run(new WorkoutStep((StepKind)77, StepDuration.Time(60)))), "nodes[0].kind", "invalid-type");

    [Fact]
    public void AbsoluteTarget_MinGreaterThanMax()
    {
        AssertSingle(Check(Run(WorkWith(AbsoluteTarget.Range(TargetUnit.Bpm, 150, 140)))), "nodes[0].absolute.min", "min-greater-than-max");
        Assert.Empty(Check(Run(WorkWith(AbsoluteTarget.Range(TargetUnit.Bpm, 140, 140)))));
    }

    [Fact]
    public void PaceTarget_MinMaxAreJustNumericBounds()
    {
        Assert.Empty(Check(Run(WorkWith(AbsoluteTarget.Range(TargetUnit.SecondsPerKm, 240, 255)))));
        AssertSingle(Check(Run(WorkWith(AbsoluteTarget.Range(TargetUnit.SecondsPerKm, 255, 240)))), "nodes[0].absolute.min", "min-greater-than-max");
    }

    [Fact]
    public void AbsoluteTarget_RequiredAndFiniteRules()
    {
        AssertSingle(Check(Run(WorkWith(new AbsoluteTarget(TargetUnit.Bpm, null, 140)))), "nodes[0].absolute.min", "required");
        AssertSingle(Check(Run(WorkWith(new AbsoluteTarget(TargetUnit.Bpm, 120, null)))), "nodes[0].absolute.max", "required");
        AssertSingle(Check(Run(WorkWith(AbsoluteTarget.Range(TargetUnit.Bpm, double.NaN, 140)))), "nodes[0].absolute.min", "not-finite");
        AssertSingle(Check(Run(WorkWith(AbsoluteTarget.Range(TargetUnit.Bpm, 120, double.PositiveInfinity)))), "nodes[0].absolute.max", "not-finite");
        AssertSingle(Check(Run(WorkWith(AbsoluteTarget.Range(TargetUnit.Bpm, 0, 140)))), "nodes[0].absolute.min", "out-of-range");
        AssertSingle(Check(Run(WorkWith(AbsoluteTarget.Range(TargetUnit.Bpm, 100, -5)))), "nodes[0].absolute.max", "out-of-range");
        AssertSingle(Check(Run(WorkWith(AbsoluteTarget.Range((TargetUnit)50, 100, 120)))), "nodes[0].absolute.unit", "invalid-type");
    }

    [Theory]
    [InlineData(ZoneMetric.Hr, 5)]
    [InlineData(ZoneMetric.Power, 7)]
    [InlineData(ZoneMetric.RunPace, 5)]
    [InlineData(ZoneMetric.SwimPace, 5)]
    public void Zone_BetweenOneAndTheModelCount(ZoneMetric metric, int count)
    {
        var sport = metric switch { ZoneMetric.Power => WorkoutSport.Ride, ZoneMetric.SwimPace => WorkoutSport.Swim, _ => WorkoutSport.Run };
        Assert.Empty(Check(Of(sport, WorkWith(null, RelativeTarget.InZone(metric, 1)))));
        Assert.Empty(Check(Of(sport, WorkWith(null, RelativeTarget.InZone(metric, count)))));
        AssertSingle(Check(Of(sport, WorkWith(null, RelativeTarget.InZone(metric, 0)))), "nodes[0].relative.zone", "out-of-range");
        AssertSingle(Check(Of(sport, WorkWith(null, RelativeTarget.InZone(metric, count + 1)))), "nodes[0].relative.zone", "out-of-range");
    }

    [Fact]
    public void Percent_InZeroExclusiveTo300()
    {
        Assert.Empty(Check(Run(WorkWith(null, RelativeTarget.Percent(ZoneMetric.Hr, 300)))));
        Assert.Empty(Check(Run(WorkWith(null, RelativeTarget.Percent(ZoneMetric.Hr, 0.1)))));
        Assert.Equal([new ValidationError("nodes[0].relative.percentMin", "out-of-range"), new ValidationError("nodes[0].relative.percentMax", "out-of-range")], Check(Run(WorkWith(null, RelativeTarget.Percent(ZoneMetric.Hr, 0)))));
        Assert.Equal([new ValidationError("nodes[0].relative.percentMin", "out-of-range"), new ValidationError("nodes[0].relative.percentMax", "out-of-range")], Check(Run(WorkWith(null, RelativeTarget.Percent(ZoneMetric.Hr, 301)))));
        AssertSingle(Check(Run(WorkWith(null, RelativeTarget.Percent(ZoneMetric.Hr, 80, 301)))), "nodes[0].relative.percentMax", "out-of-range");
        AssertSingle(Check(Run(WorkWith(null, RelativeTarget.Percent(ZoneMetric.Hr, 90, 80)))), "nodes[0].relative.percentMin", "min-greater-than-max");
        Assert.Equal([new ValidationError("nodes[0].relative.percentMin", "not-finite"), new ValidationError("nodes[0].relative.percentMax", "not-finite")], Check(Run(WorkWith(null, RelativeTarget.Percent(ZoneMetric.Hr, double.NaN)))));
        AssertSingle(Check(Run(WorkWith(null, new RelativeTarget(ZoneMetric.Hr, null, null, 90)))), "nodes[0].relative.percentMin", "required");
        AssertSingle(Check(Run(WorkWith(null, new RelativeTarget(ZoneMetric.Hr, null, 90, null)))), "nodes[0].relative.percentMax", "required");
    }

    [Fact]
    public void RelativeTarget_NeedsExactlyOneOfZoneOrPercent()
    {
        AssertSingle(Check(Run(WorkWith(null, new RelativeTarget(ZoneMetric.Hr, null, null, null)))), "nodes[0].relative", "required");
        AssertSingle(Check(Run(WorkWith(null, new RelativeTarget(ZoneMetric.Hr, 2, 80, 90)))), "nodes[0].relative", "invalid-type");
        AssertSingle(Check(Run(WorkWith(null, new RelativeTarget((ZoneMetric)30, 2, null, null)))), "nodes[0].relative.metric", "invalid-type");
    }

    [Fact]
    public void RelativeAndAbsoluteTargets_CanCoexist() =>
        Assert.Empty(Check(Run(WorkWith(AbsoluteTarget.Range(TargetUnit.Bpm, 130, 145), RelativeTarget.InZone(ZoneMetric.Hr, 2)))));

    [Fact]
    public void Nesting_TwoLevelsOk_ThreeRejected()
    {
        var level2 = Run(new RepeatBlock(2, [new RepeatBlock(3, [Work()])]));
        Assert.Empty(Check(level2));

        var level3 = Run(Work(), new RepeatBlock(2, [new RepeatBlock(3, [Work(), new RepeatBlock(4, [Work()])])]));
        AssertSingle(Check(level3), "nodes[1].children[0].children[1]", "nesting-too-deep");
    }

    [Fact]
    public void Nesting_FourLevels_ReportsOnlyTheFirstTooDeepBlock()
    {
        var level4 = Run(new RepeatBlock(2, [new RepeatBlock(2, [new RepeatBlock(2, [new RepeatBlock(2, [Work()])])])]));
        AssertSingle(Check(level4), "nodes[0].children[0].children[0]", "nesting-too-deep");
    }

    [Fact]
    public void StepCount_200Ok_201Rejected()
    {
        Assert.Empty(Check(Run(Enumerable.Range(0, 200).Select(_ => (WorkoutNode)Work()).ToArray())));
        AssertSingle(Check(Run(Enumerable.Range(0, 201).Select(_ => (WorkoutNode)Work()).ToArray())), "nodes", "too-many-steps");
    }

    [Fact]
    public void StepCount_DoesNotExpandRepetitions()
    {
        // 99 x 3 passi contano 3, non 297.
        Assert.Empty(Check(Run(new RepeatBlock(99, [Work(), Work(), Work()]))));

        // 198 passi liberi + un blocco da 2 passi = 200: ok; con un passo in piu' = 201.
        var free = Enumerable.Range(0, 198).Select(_ => (WorkoutNode)Work());
        Assert.Empty(Check(Run(free.Append(new RepeatBlock(99, [Work(), Work()])).ToArray())));
        AssertSingle(Check(Run(free.Append(new RepeatBlock(99, [Work(), Work()])).Append(Work()).ToArray())), "nodes", "too-many-steps");
    }

    [Fact]
    public void StepCount_CountsNestedStepsButNotBlocks()
    {
        var inner = new RepeatBlock(2, Enumerable.Range(0, 100).Select(_ => (WorkoutNode)Work()).ToArray());
        var outer = new RepeatBlock(2, [inner, .. Enumerable.Range(0, 100).Select(_ => (WorkoutNode)Work())]);
        Assert.Empty(Check(Run(outer)));
        AssertSingle(Check(Run(outer, Work())), "nodes", "too-many-steps");
    }

    [Fact]
    public void Path_PointsToTheNestedField() =>
        AssertSingle(
            Check(Run(Work(), Work(), new RepeatBlock(2, [new WorkoutStep(StepKind.Work, StepDuration.Time(-5))]))),
            "nodes[2].children[0].duration.value", "out-of-range");

    [Fact]
    public void AllErrorsAreCollected()
    {
        var document = Run(
            new RepeatBlock(100, [new WorkoutStep(StepKind.Work, StepDuration.Time(0))]),
            WorkWith(AbsoluteTarget.Range(TargetUnit.Bpm, 9, 3)));

        var errors = Check(document, "");

        Assert.Equal(
            [
                new ValidationError("name", "required"),
                new ValidationError("nodes[0].repetitions", "out-of-range"),
                new ValidationError("nodes[0].children[0].duration.value", "out-of-range"),
                new ValidationError("nodes[1].absolute.min", "min-greater-than-max"),
            ],
            errors);
    }

    [Fact]
    public void Validation_IsTotal_OnWeirdInput()
    {
        var weirdStep = new WorkoutStep((StepKind)9, null, new RelativeTarget((ZoneMetric)9, -1, double.NaN, null), new AbsoluteTarget((TargetUnit)9, double.NaN, null));
        var weird = new WorkoutDocument(0, (WorkoutSport)99, [null!, new RepeatBlock(2, [null!]), weirdStep], [null!]);

        var errors = Check(weird, new string(' ', 5));

        Assert.NotEmpty(errors);
        Assert.Contains(new ValidationError("nodes[0]", "required"), errors);
        Assert.Contains(new ValidationError("nodes[1].children[0]", "required"), errors);
        Assert.Contains(new ValidationError("segments", "invalid-type"), errors);
        Assert.Equal(new ValidationError("document", "required"), Assert.Single(Check(null!)));
    }
}

public sealed class SwimStepsTests
{
    [Fact]
    public void Swim_AllowsTimeAndDistanceSteps_WithPer100mPace()
    {
        var swim = Of(WorkoutSport.Swim,
            new WorkoutStep(StepKind.Work, StepDuration.Distance(200), null, AbsoluteTarget.Range(TargetUnit.SecondsPer100m, 80, 90)),
            new WorkoutStep(StepKind.Recovery, StepDuration.Time(30), null, AbsoluteTarget.Range(TargetUnit.SecondsPer100m, 100, 120)));
        Assert.Empty(Check(swim));
    }

    [Fact]
    public void Swim_RejectsKilometrePaceAndPower()
    {
        AssertSingle(Check(Of(WorkoutSport.Swim, WorkWith(AbsoluteTarget.Range(TargetUnit.SecondsPerKm, 300, 330)))), "nodes[0].absolute.unit", "incompatible-unit");
        AssertSingle(Check(Of(WorkoutSport.Swim, WorkWith(AbsoluteTarget.Range(TargetUnit.Watt, 100, 120)))), "nodes[0].absolute.unit", "incompatible-unit");
        AssertSingle(Check(Of(WorkoutSport.Swim, WorkWith(null, RelativeTarget.InZone(ZoneMetric.RunPace, 2)))), "nodes[0].relative.metric", "incompatible-unit");
    }
}
