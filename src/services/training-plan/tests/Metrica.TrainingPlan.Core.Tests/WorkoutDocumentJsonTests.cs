using static Metrica.TrainingPlan.Core.Tests.Samples;

namespace Metrica.TrainingPlan.Core.Tests;

public sealed class WorkoutDocumentJsonTests
{
    public static TheoryData<string> Documents() => new() { "run", "ride", "swim", "multisport" };

    private static WorkoutDocument Named(string key) => key switch
    {
        "run" => RunDocument(),
        "ride" => RideDocument(),
        "swim" => SwimDocument(),
        _ => Triathlon(),
    };

    [Theory]
    [MemberData(nameof(Documents))]
    public void RoundTrip_IsLosslessAndByteStable(string key)
    {
        var json = WorkoutDocumentJson.Serialize(Named(key));

        var back = WorkoutDocumentJson.Deserialize(json);
        var again = WorkoutDocumentJson.Serialize(back);

        Assert.Equal(json, again);
        Assert.Equal(json, WorkoutDocumentJson.Serialize(Named(key)));
        Assert.Empty(Check(back));
        Assert.Equal(1, back.SchemaVersion);
    }

    [Fact]
    public void Serialization_HasAFixedShape()
    {
        var document = Run(
            new WorkoutStep(StepKind.Warmup, StepDuration.Time(600), RelativeTarget.InZone(ZoneMetric.RunPace, 2), AbsoluteTarget.Range(TargetUnit.SecondsPerKm, 330, 345), "Facile"),
            new RepeatBlock(3, [new WorkoutStep(StepKind.Work, StepDuration.Distance(400), RelativeTarget.Percent(ZoneMetric.RunPace, 95, 100)), new WorkoutStep(StepKind.Recovery, StepDuration.Open())]));

        Assert.Equal(
            """{"schemaVersion":1,"sport":"run","nodes":[""" +
            """{"type":"step","kind":"warmup","duration":{"kind":"time","value":600},"relative":{"metric":"run_pace","zone":2},"absolute":{"unit":"s/km","min":330,"max":345},"label":"Facile"},""" +
            """{"type":"repeat","repetitions":3,"children":[""" +
            """{"type":"step","kind":"work","duration":{"kind":"distance","value":400},"relative":{"metric":"run_pace","percentMin":95,"percentMax":100}},""" +
            """{"type":"step","kind":"recovery","duration":{"kind":"open"}}]}]}""",
            WorkoutDocumentJson.Serialize(document));
    }

    [Fact]
    public void Multisport_SerializesSegments() =>
        Assert.Equal(
            """{"schemaVersion":1,"sport":"multisport","segments":[""" +
            """{"type":"sport","sport":"swim","nodes":[{"type":"step","kind":"work","duration":{"kind":"time","value":60}}]},""" +
            """{"type":"transition","durationSeconds":90},""" +
            """{"type":"sport","sport":"ride","nodes":[{"type":"step","kind":"other","duration":{"kind":"time","value":60}}]}]}""",
            WorkoutDocumentJson.Serialize(WorkoutDocument.Multisport(
            [
                new SportSegment(WorkoutSport.Swim, [Work(60)]),
                new TransitionSegment(90),
                new SportSegment(WorkoutSport.Ride, [new WorkoutStep(StepKind.Other, StepDuration.Time(60))]),
            ])));

    [Theory]
    [InlineData(TargetUnit.Watt, "watt")]
    [InlineData(TargetUnit.Bpm, "bpm")]
    [InlineData(TargetUnit.SecondsPerKm, "s/km")]
    [InlineData(TargetUnit.SecondsPer100m, "s/100m")]
    [InlineData(TargetUnit.MetersPerSecond, "m/s")]
    public void Units_UseTheirContractNames(TargetUnit unit, string name)
    {
        var json = WorkoutDocumentJson.Serialize(Run(WorkWith(AbsoluteTarget.Range(unit, 1, 2))));
        Assert.Contains($"\"unit\":\"{name}\"", json);

        var back = WorkoutDocumentJson.Deserialize(json);
        Assert.Equal(unit, ((WorkoutStep)back.Nodes![0]).Absolute!.Unit);
    }

    [Theory]
    [InlineData(WorkoutSport.Run, "run")]
    [InlineData(WorkoutSport.Ride, "ride")]
    [InlineData(WorkoutSport.Swim, "swim")]
    public void Sports_UseLowercaseNames(WorkoutSport sport, string name)
    {
        var json = WorkoutDocumentJson.Serialize(Of(sport, Work()));
        Assert.Contains($"\"sport\":\"{name}\"", json);
        Assert.Equal(sport, WorkoutDocumentJson.Deserialize(json).Sport);
    }

    [Fact]
    public void Deserialize_PreservesValues()
    {
        var back = WorkoutDocumentJson.Deserialize(WorkoutDocumentJson.Serialize(RunDocument()));

        var warmup = Assert.IsType<WorkoutStep>(back.Nodes![0]);
        Assert.Equal(StepKind.Warmup, warmup.Kind);
        Assert.Equal(new StepDuration(DurationKind.Time, 900), warmup.Duration);
        Assert.Equal(new RelativeTarget(ZoneMetric.Hr, 2, null, null), warmup.Relative);
        Assert.Equal("Facile", warmup.Label);
        var repeat = Assert.IsType<RepeatBlock>(back.Nodes[1]);
        Assert.Equal(5, repeat.Repetitions);
        Assert.Equal(2, repeat.Children.Count);
        Assert.Equal(new StepDuration(DurationKind.Open, null), ((WorkoutStep)back.Nodes[2]).Duration);
    }

    [Theory]
    [InlineData("""{"schemaVersion":1,"sport":"run","nodes":[{"type":"loop","repetitions":2}]}""")]
    [InlineData("""{"schemaVersion":1,"sport":"run","nodes":[{"kind":"work"}]}""")]
    [InlineData("""{"schemaVersion":1,"sport":"run","nodes":[{"type":"step","kind":"work","duration":{"kind":"forever"}}]}""")]
    [InlineData("""{"schemaVersion":1,"sport":"triathlon","nodes":[]}""")]
    [InlineData("""{"schemaVersion":1,"sport":"multisport","segments":[{"type":"pause"}]}""")]
    [InlineData("""{"schemaVersion":1,"sport":"run","nodes":[{"type":"step","kind":"sprint","duration":{"kind":"open"}}]}""")]
    [InlineData("""{"schemaVersion":1,"sport":"run","nodes":[{"type":"step","kind":"work","duration":{"kind":"open"},"absolute":{"unit":"knots","min":1,"max":2}}]}""")]
    [InlineData("""{"schemaVersion":1,"sport":"run","nodes":[{"type":"step","kind":"work","duration":{"kind":"time","value":"abc"}}]}""")]
    [InlineData("""{"schemaVersion":1,"sport":"run","nodes":[{"type":"step","kind":"work","duration":{"kind":"open"},"surprise":1}]}""")]
    [InlineData("""{"sport":"run","nodes":[]}""")]
    [InlineData("""[1,2]""")]
    [InlineData("""not json""")]
    [InlineData("")]
    public void Deserialize_RejectsMalformedInput(string json) =>
        Assert.Throws<WorkoutDocumentFormatException>(() => WorkoutDocumentJson.Deserialize(json));

    [Fact]
    public void Deserialize_RejectsNull() =>
        Assert.Throws<WorkoutDocumentFormatException>(() => WorkoutDocumentJson.Deserialize(null!));

    [Fact]
    public void Deserialize_RejectsTooDeepJson()
    {
        var json = new string('[', 5000) + new string(']', 5000);
        Assert.Throws<WorkoutDocumentFormatException>(() => WorkoutDocumentJson.Deserialize(json));
    }

    [Fact]
    public void Serialize_RejectsNonFiniteNumbers() =>
        Assert.Throws<WorkoutDocumentFormatException>(() => WorkoutDocumentJson.Serialize(Run(Work(double.NaN))));

    [Fact]
    public void Deserialize_AcceptsMissingOptionalFields_AndLeavesValidationToTheValidator()
    {
        var back = WorkoutDocumentJson.Deserialize("""{"schemaVersion":1,"sport":"run","nodes":[{"type":"step","kind":"work"}]}""");
        AssertSingle(Check(back), "nodes[0].duration", "required");
    }
}
