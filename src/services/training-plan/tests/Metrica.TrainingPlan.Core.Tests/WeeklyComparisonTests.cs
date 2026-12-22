namespace Metrica.TrainingPlan.Core.Tests;

public sealed class WeeklyComparisonTests
{
    /// <summary>Lunedi: inizio del piano.</summary>
    private static readonly DateOnly Start = new(2027, 1, 4);

    private static PlanDocument FourWeekPlan(DateOnly? start = null) =>
        PlanDocument.Create(
            WorkoutSport.Run,
            [new Mesocycle(PhaseKind.Base, null, Enumerable.Range(0, 4).Select(_ => new Microcycle(300, 5, false, [])).ToList())],
            null,
            start ?? Start);

    private static WeekLoad[] PlannedAll(double tss = 300, double hours = 5) =>
        Enumerable.Range(0, 4).Select(i => new WeekLoad(i, tss, hours)).ToArray();

    [Fact]
    public void PastCurrentAndFutureWeeks_AreClassified_AndFutureIsPlannedOnly()
    {
        var today = Start.AddDays(9); // settimana 1 (corrente), terzo giorno
        var performed = new[] { new WeekLoad(0, 270, 4.5), new WeekLoad(1, 100, 1.5), new WeekLoad(2, 999, 99) };

        var weeks = WeeklyComparison.Compute(FourWeekPlan(), PlannedAll(), performed, today);

        Assert.Equal(4, weeks.Count);
        Assert.Equal([WeekState.Past, WeekState.Current, WeekState.Future, WeekState.Future], weeks.Select(w => w.State).ToArray());
        Assert.Equal(Start.AddDays(7), weeks[1].WeekStart);
        Assert.Equal(Start.AddDays(13), weeks[1].WeekEnd);

        var past = weeks[0];
        Assert.False(past.IsPartial);
        Assert.Equal(300, past.PlannedTss);
        Assert.Equal(270, past.PerformedTss);
        Assert.Equal(-30, past.TssDeviation);
        Assert.Equal(-10, past.TssDeviationPercent!.Value, 6);
        Assert.Equal(0.9, past.TssAdherence!.Value, 6);
        Assert.Equal(4.5, past.PerformedHours);
        Assert.Equal(-0.5, past.HoursDeviation!.Value, 6);
        Assert.Equal(0.9, past.HoursAdherence!.Value, 6);

        var current = weeks[1];
        Assert.True(current.IsPartial);
        Assert.Equal(100, current.PerformedTss);
        Assert.Equal(100.0 / 300, current.TssAdherence!.Value, 6);

        foreach (var future in weeks.Skip(2))
        {
            Assert.Equal(300, future.PlannedTss);
            Assert.Equal(5, future.PlannedHours);
            Assert.Null(future.PerformedTss);
            Assert.Null(future.PerformedHours);
            Assert.Null(future.TssDeviation);
            Assert.Null(future.TssDeviationPercent);
            Assert.Null(future.HoursDeviation);
            Assert.Null(future.TssAdherence);
            Assert.Null(future.HoursAdherence);
            Assert.False(future.IsPartial);
        }
    }

    [Fact]
    public void WeekBoundaries_TodayOnFirstAndLastDay()
    {
        Assert.Equal(WeekState.Current, WeeklyComparison.Compute(FourWeekPlan(), PlannedAll(), [], Start.AddDays(7))[1].State);
        Assert.Equal(WeekState.Current, WeeklyComparison.Compute(FourWeekPlan(), PlannedAll(), [], Start.AddDays(13))[1].State);
        Assert.Equal(WeekState.Past, WeeklyComparison.Compute(FourWeekPlan(), PlannedAll(), [], Start.AddDays(14))[1].State);
        Assert.All(WeeklyComparison.Compute(FourWeekPlan(), PlannedAll(), [], Start.AddDays(-1)), w => Assert.Equal(WeekState.Future, w.State));
        Assert.All(WeeklyComparison.Compute(FourWeekPlan(), PlannedAll(), [], Start.AddDays(100)), w => Assert.Equal(WeekState.Past, w.State));
    }

    [Fact]
    public void ZeroPlannedLoad_HasNoPercentageNorAdherence_ButKeepsTheAbsoluteDeviation()
    {
        var weeks = WeeklyComparison.Compute(FourWeekPlan(), [new WeekLoad(0, 0, 0)], [new WeekLoad(0, 50, 1)], Start.AddDays(30));

        var week = weeks[0];
        Assert.Equal(50, week.TssDeviation);
        Assert.Null(week.TssDeviationPercent);
        Assert.Null(week.TssAdherence);
        Assert.Equal(1, week.HoursDeviation);
        Assert.Null(week.HoursAdherence);
    }

    [Fact]
    public void MissingPerformedOrPlanned_LeavesTheDependentValuesNull()
    {
        var weeks = WeeklyComparison.Compute(FourWeekPlan(), [new WeekLoad(0, 300, null)], [new WeekLoad(0, null, 4)], Start.AddDays(30));

        Assert.Null(weeks[0].PerformedTss);
        Assert.Null(weeks[0].TssDeviation);
        Assert.Null(weeks[0].TssAdherence);
        Assert.Null(weeks[0].PlannedHours);
        Assert.Null(weeks[0].HoursAdherence);
        Assert.Null(weeks[1].PlannedTss);
        Assert.Null(weeks[1].TssDeviation);
    }

    [Fact]
    public void NonFiniteAndNegativeValues_AreTreatedAsUnavailable()
    {
        var planned = new[] { new WeekLoad(0, double.NaN, -1), new WeekLoad(1, 300, 5) };
        var performed = new[] { new WeekLoad(0, 100, 2), new WeekLoad(1, double.PositiveInfinity, double.NegativeInfinity) };

        var weeks = WeeklyComparison.Compute(FourWeekPlan(), planned, performed, Start.AddDays(30));

        Assert.Null(weeks[0].PlannedTss);
        Assert.Null(weeks[0].PlannedHours);
        Assert.Null(weeks[0].TssAdherence);
        Assert.Null(weeks[1].PerformedTss);
        Assert.Null(weeks[1].PerformedHours);
        Assert.Null(weeks[1].TssDeviation);
        Assert.All(weeks, w => Assert.True(w.TssAdherence is null || double.IsFinite(w.TssAdherence.Value)));
    }

    [Fact]
    public void OverPerformance_IsNotCapped()
    {
        var weeks = WeeklyComparison.Compute(FourWeekPlan(), PlannedAll(), [new WeekLoad(0, 450, 7.5)], Start.AddDays(30));

        Assert.Equal(1.5, weeks[0].TssAdherence!.Value, 6);
        Assert.Equal(50, weeks[0].TssDeviationPercent!.Value, 6);
    }

    [Fact]
    public void WeeksOutsideThePlan_AreIgnored_AndDuplicatesTakeTheLast()
    {
        var planned = new[] { new WeekLoad(9, 1, 1), new WeekLoad(0, 100, 1), new WeekLoad(0, 300, 5), new WeekLoad(-1, 5, 5) };

        var weeks = WeeklyComparison.Compute(FourWeekPlan(), planned, [], Start.AddDays(-5));

        Assert.Equal([0, 1, 2, 3], weeks.Select(w => w.WeekIndex).ToArray());
        Assert.Equal(300, weeks[0].PlannedTss);
    }

    [Fact]
    public void StartDate_FromParameterOrFromGoalDate_WhenThePlanHasNone()
    {
        var undated = FourWeekPlan() with { StartDate = null };
        Assert.Empty(WeeklyComparison.Compute(undated, PlannedAll(), [], Start));

        var explicitStart = WeeklyComparison.Compute(undated, PlannedAll(), [], Start.AddDays(9), Start);
        Assert.Equal(WeekState.Current, explicitStart[1].State);

        var withGoal = undated with { Goal = new PlanGoal(null, Start.AddDays(27), null) };
        Assert.Equal(Start, WeeklyComparison.Compute(withGoal, PlannedAll(), [], Start)[0].WeekStart);
    }

    [Fact]
    public void NullInputs_AreHandled()
    {
        Assert.Empty(WeeklyComparison.Compute(null!, [], [], Start));
        Assert.Equal(4, WeeklyComparison.Compute(FourWeekPlan(), null!, null!, Start).Count);
    }
}
