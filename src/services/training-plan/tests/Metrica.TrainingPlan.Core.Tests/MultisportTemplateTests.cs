using static Metrica.TrainingPlan.Core.Tests.Samples;

namespace Metrica.TrainingPlan.Core.Tests;

public sealed class MultisportTemplateTests
{
    private static SportSegment Seg(WorkoutSport sport, params WorkoutNode[] nodes) => new(sport, nodes);

    [Fact]
    public void Triathlon_IsValid() => Assert.Empty(Check(Triathlon()));

    [Fact]
    public void NestedMultisportSegment_IsInvalidType()
    {
        var document = WorkoutDocument.Multisport([Seg(WorkoutSport.Run, Work()), Seg(WorkoutSport.Multisport, Work()), Seg(WorkoutSport.Ride, Work())]);
        AssertSingle(Check(document), "segments[1].sport", "invalid-type");
    }

    [Fact]
    public void FewerThanTwoSportSegments_IsRequired()
    {
        AssertSingle(Check(WorkoutDocument.Multisport([Seg(WorkoutSport.Run, Work())])), "segments", "required");
        AssertSingle(Check(WorkoutDocument.Multisport([Seg(WorkoutSport.Run, Work()), new TransitionSegment(60)])), "segments", "required");
        AssertSingle(Check(WorkoutDocument.Multisport([])), "segments", "required");
        AssertSingle(Check(new WorkoutDocument(1, WorkoutSport.Multisport, null, null)), "segments", "required");
    }

    [Fact]
    public void SingleSportWithSegments_IsInvalidType() =>
        AssertSingle(Check(new WorkoutDocument(1, WorkoutSport.Run, [Work()], [Seg(WorkoutSport.Run, Work())])), "segments", "invalid-type");

    [Fact]
    public void MultisportWithNodes_IsInvalidType()
    {
        var document = new WorkoutDocument(1, WorkoutSport.Multisport, [Work()], [Seg(WorkoutSport.Run, Work()), Seg(WorkoutSport.Ride, Work())]);
        AssertSingle(Check(document), "nodes", "invalid-type");
    }

    [Fact]
    public void Transition_NeedsPositiveFiniteDuration()
    {
        AssertSingle(Check(WorkoutDocument.Multisport([Seg(WorkoutSport.Swim, Work()), new TransitionSegment(0), Seg(WorkoutSport.Ride, Work())])), "segments[1].durationSeconds", "out-of-range");
        AssertSingle(Check(WorkoutDocument.Multisport([Seg(WorkoutSport.Swim, Work()), new TransitionSegment(172_801), Seg(WorkoutSport.Ride, Work())])), "segments[1].durationSeconds", "out-of-range");
        AssertSingle(Check(WorkoutDocument.Multisport([Seg(WorkoutSport.Swim, Work()), new TransitionSegment(double.NaN), Seg(WorkoutSport.Ride, Work())])), "segments[1].durationSeconds", "not-finite");
    }

    [Fact]
    public void SegmentSport_DrivesUnitCompatibility()
    {
        var document = WorkoutDocument.Multisport(
        [
            Seg(WorkoutSport.Ride, WorkWith(AbsoluteTarget.Range(TargetUnit.SecondsPerKm, 300, 330))),
            Seg(WorkoutSport.Run, WorkWith(AbsoluteTarget.Range(TargetUnit.SecondsPerKm, 300, 330), RelativeTarget.InZone(ZoneMetric.Power, 2))),
        ]);

        Assert.Equal(
            [new ValidationError("segments[0].nodes[0].absolute.unit", "incompatible-unit"), new ValidationError("segments[1].nodes[0].relative.metric", "incompatible-unit")],
            Check(document));
    }

    [Fact]
    public void SegmentErrors_UseSegmentPaths()
    {
        var document = WorkoutDocument.Multisport([Seg(WorkoutSport.Run, Work()), Seg(WorkoutSport.Ride, Work(), new RepeatBlock(1, [Work()]))]);
        AssertSingle(Check(document), "segments[1].nodes[1].repetitions", "out-of-range");
    }

    [Fact]
    public void SegmentWithoutNodes_IsRequired() =>
        AssertSingle(Check(WorkoutDocument.Multisport([Seg(WorkoutSport.Run), Seg(WorkoutSport.Ride, Work())])), "segments[0].nodes", "required");

    [Fact]
    public void StepLimit_CountsAllSegments()
    {
        WorkoutNode[] half = Enumerable.Range(0, 100).Select(_ => (WorkoutNode)Work()).ToArray();
        Assert.Empty(Check(WorkoutDocument.Multisport([new SportSegment(WorkoutSport.Run, half), new SportSegment(WorkoutSport.Ride, half)])));
        AssertSingle(Check(WorkoutDocument.Multisport([new SportSegment(WorkoutSport.Run, half), new SportSegment(WorkoutSport.Ride, [.. half, Work()])])), "segments", "too-many-steps");
    }

    [Fact]
    public void NullSegment_IsRequired()
    {
        var document = WorkoutDocument.Multisport([Seg(WorkoutSport.Run, Work()), null!, Seg(WorkoutSport.Ride, Work())]);
        AssertSingle(Check(document), "segments[1]", "required");
    }
}
