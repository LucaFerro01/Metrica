using static Metrica.TrainingPlan.Core.Tests.Samples;

namespace Metrica.TrainingPlan.Core.Tests;

public sealed class UnitCompatibilityTests
{
    public static TheoryData<WorkoutSport, TargetUnit, bool> UnitMatrix() => new()
    {
        { WorkoutSport.Run, TargetUnit.Watt, false },
        { WorkoutSport.Run, TargetUnit.Bpm, true },
        { WorkoutSport.Run, TargetUnit.SecondsPerKm, true },
        { WorkoutSport.Run, TargetUnit.SecondsPer100m, false },
        { WorkoutSport.Run, TargetUnit.MetersPerSecond, true },
        { WorkoutSport.Ride, TargetUnit.Watt, true },
        { WorkoutSport.Ride, TargetUnit.Bpm, true },
        { WorkoutSport.Ride, TargetUnit.SecondsPerKm, false },
        { WorkoutSport.Ride, TargetUnit.SecondsPer100m, false },
        { WorkoutSport.Ride, TargetUnit.MetersPerSecond, true },
        { WorkoutSport.Swim, TargetUnit.Watt, false },
        { WorkoutSport.Swim, TargetUnit.Bpm, true },
        { WorkoutSport.Swim, TargetUnit.SecondsPerKm, false },
        { WorkoutSport.Swim, TargetUnit.SecondsPer100m, true },
        { WorkoutSport.Swim, TargetUnit.MetersPerSecond, true },
    };

    [Theory]
    [MemberData(nameof(UnitMatrix))]
    public void AbsoluteUnit_VersusSport(WorkoutSport sport, TargetUnit unit, bool compatible)
    {
        var errors = Check(Of(sport, WorkWith(AbsoluteTarget.Range(unit, 1, 2))));

        if (compatible) { Assert.Empty(errors); }
        else { AssertSingle(errors, "nodes[0].absolute.unit", "incompatible-unit"); }
        Assert.Equal(compatible, WorkoutLimits.IsUnitCompatible(sport, unit));
    }

    public static TheoryData<WorkoutSport, ZoneMetric, bool> MetricMatrix() => new()
    {
        { WorkoutSport.Run, ZoneMetric.Hr, true },
        { WorkoutSport.Run, ZoneMetric.Power, false },
        { WorkoutSport.Run, ZoneMetric.RunPace, true },
        { WorkoutSport.Run, ZoneMetric.SwimPace, false },
        { WorkoutSport.Ride, ZoneMetric.Hr, true },
        { WorkoutSport.Ride, ZoneMetric.Power, true },
        { WorkoutSport.Ride, ZoneMetric.RunPace, false },
        { WorkoutSport.Ride, ZoneMetric.SwimPace, false },
        { WorkoutSport.Swim, ZoneMetric.Hr, true },
        { WorkoutSport.Swim, ZoneMetric.Power, false },
        { WorkoutSport.Swim, ZoneMetric.RunPace, false },
        { WorkoutSport.Swim, ZoneMetric.SwimPace, true },
    };

    [Theory]
    [MemberData(nameof(MetricMatrix))]
    public void RelativeMetric_VersusSport(WorkoutSport sport, ZoneMetric metric, bool compatible)
    {
        var errors = Check(Of(sport, WorkWith(null, RelativeTarget.InZone(metric, 1))));

        if (compatible) { Assert.Empty(errors); }
        else { AssertSingle(errors, "nodes[0].relative.metric", "incompatible-unit"); }
        Assert.Equal(compatible, WorkoutLimits.IsMetricCompatible(sport, metric));
    }
}
