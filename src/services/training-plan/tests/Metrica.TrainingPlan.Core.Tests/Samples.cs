namespace Metrica.TrainingPlan.Core.Tests;

/// <summary>Costruttori di documenti sintetici per i test del modello degli step.</summary>
internal static class Samples
{
    public static WorkoutStep Work(double seconds = 600) => new(StepKind.Work, StepDuration.Time(seconds));

    public static WorkoutStep WorkWith(AbsoluteTarget? absolute = null, RelativeTarget? relative = null) =>
        new(StepKind.Work, StepDuration.Time(600), relative, absolute);

    public static WorkoutDocument Run(params WorkoutNode[] nodes) => WorkoutDocument.Single(WorkoutSport.Run, nodes);

    public static WorkoutDocument Of(WorkoutSport sport, params WorkoutNode[] nodes) => WorkoutDocument.Single(sport, nodes);

    public static IReadOnlyList<ValidationError> Check(WorkoutDocument document, string? name = null) => WorkoutValidator.Validate(document, name);

    /// <summary>Verifica che l'unico errore sia quello atteso.</summary>
    public static void AssertSingle(IReadOnlyList<ValidationError> errors, string field, string type) =>
        Assert.Equal(new ValidationError(field, type), Assert.Single(errors));

    public static WorkoutDocument RunDocument() => Run(
        new WorkoutStep(StepKind.Warmup, StepDuration.Time(900), RelativeTarget.InZone(ZoneMetric.Hr, 2), null, "Facile"),
        new RepeatBlock(5,
        [
            new WorkoutStep(StepKind.Work, StepDuration.Distance(1000), RelativeTarget.Percent(ZoneMetric.RunPace, 95, 100), AbsoluteTarget.Range(TargetUnit.SecondsPerKm, 240, 255)),
            new WorkoutStep(StepKind.Recovery, StepDuration.Time(120)),
        ]),
        new WorkoutStep(StepKind.Cooldown, StepDuration.Open()));

    public static WorkoutDocument RideDocument() => Of(WorkoutSport.Ride,
        new WorkoutStep(StepKind.Warmup, StepDuration.Time(600), RelativeTarget.InZone(ZoneMetric.Power, 2)),
        new RepeatBlock(3,
        [
            new RepeatBlock(4,
            [
                new WorkoutStep(StepKind.Work, StepDuration.Time(30), RelativeTarget.Percent(ZoneMetric.Power, 120), AbsoluteTarget.Range(TargetUnit.Watt, 300, 330)),
                new WorkoutStep(StepKind.Recovery, StepDuration.Time(30)),
            ]),
            new WorkoutStep(StepKind.Recovery, StepDuration.Time(300), null, AbsoluteTarget.Range(TargetUnit.Bpm, 100, 125)),
        ]));

    public static WorkoutDocument SwimDocument() => Of(WorkoutSport.Swim,
        new WorkoutStep(StepKind.Warmup, StepDuration.Distance(400), RelativeTarget.InZone(ZoneMetric.SwimPace, 2)),
        new RepeatBlock(8,
        [
            new WorkoutStep(StepKind.Work, StepDuration.Distance(100), RelativeTarget.Percent(ZoneMetric.SwimPace, 100), AbsoluteTarget.Range(TargetUnit.SecondsPer100m, 85, 92)),
            new WorkoutStep(StepKind.Recovery, StepDuration.Time(20)),
        ]),
        new WorkoutStep(StepKind.Cooldown, StepDuration.Distance(200)));

    public static WorkoutDocument Triathlon() => WorkoutDocument.Multisport(
    [
        new SportSegment(WorkoutSport.Swim, [new WorkoutStep(StepKind.Work, StepDuration.Distance(750), RelativeTarget.InZone(ZoneMetric.SwimPace, 3))]),
        new TransitionSegment(120),
        new SportSegment(WorkoutSport.Ride, [new WorkoutStep(StepKind.Work, StepDuration.Time(3600), RelativeTarget.InZone(ZoneMetric.Power, 3))]),
        new TransitionSegment(90),
        new SportSegment(WorkoutSport.Run, [new WorkoutStep(StepKind.Work, StepDuration.Distance(5000), null, AbsoluteTarget.Range(TargetUnit.SecondsPerKm, 300, 330))]),
    ]);
}
