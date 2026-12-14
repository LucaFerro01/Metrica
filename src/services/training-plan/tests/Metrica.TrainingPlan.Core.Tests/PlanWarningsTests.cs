using static Metrica.TrainingPlan.Core.Tests.PlanSamples;

namespace Metrica.TrainingPlan.Core.Tests;

public sealed class PlanWarningsTests
{
    private static Mesocycle Weeks(PhaseKind phase, params double[] tss) =>
        new(phase, null, tss.Select(t => Week(t)).ToList());

    private static IReadOnlyList<string> Codes(PlanDocument plan, DateOnly? today = null) =>
        PlanWarnings.Evaluate(plan, today).Select(w => w.Code).ToList();

    [Fact]
    public void ValidPlan_FromAc008_HasNoWarnings()
    {
        var plan = PlanDocument.Create(
            WorkoutSport.Run,
            [
                new Mesocycle(PhaseKind.Base, null, [Week(300), Week(320), Week(340), Week(200, true), Week(320)]),
                new Mesocycle(PhaseKind.Build, null, [Week(340), Week(360), Week(380), Week(220, true), Week(400)]),
                Taper(),
            ]);

        Assert.Empty(PlanWarnings.Evaluate(plan, null));
    }

    [Fact]
    public void Ac010_TwentyFivePercentIncrease_AndSixWeeksWithoutRecovery_WarnWithConventionNote()
    {
        var plan = PlanDocument.Create(WorkoutSport.Run, [Weeks(PhaseKind.Base, 400, 400, 500, 500, 500, 500)]);

        Assert.Empty(PlanValidator.Validate(plan));
        var warnings = PlanWarnings.Evaluate(plan, null);

        Assert.Equal(2, warnings.Count);
        var increase = Assert.Single(warnings, w => w.Code == PlanWarnings.LoadIncrease);
        Assert.Equal("mesocycles[0].microcycles[2]", increase.Location);
        var noRecovery = Assert.Single(warnings, w => w.Code == PlanWarnings.NoRecoveryWeek);
        Assert.Equal("mesocycles[0].microcycles[4]", noRecovery.Location);
        Assert.All(warnings, w =>
        {
            Assert.Contains(PlanWarnings.ConventionNote, w.Message);
            Assert.False(string.IsNullOrWhiteSpace(w.Message));
        });
    }

    [Fact]
    public void LoadIncrease_ExactlyTenPercent_DoesNotWarn_AboveItDoes()
    {
        Assert.DoesNotContain(PlanWarnings.LoadIncrease, Codes(Plan(Weeks(PhaseKind.Base, 100, 110, 121))));
        Assert.Contains(PlanWarnings.LoadIncrease, Codes(Plan(Weeks(PhaseKind.Base, 100, 110.5))));
    }

    [Fact]
    public void LoadIncrease_UsesHours_WhenTssIsMissing()
    {
        var meso = new Mesocycle(PhaseKind.Base, null, [new Microcycle(null, 5, false, []), new Microcycle(null, 6.5, false, [])]);

        var warning = Assert.Single(PlanWarnings.Evaluate(Plan(meso), null));

        Assert.Equal(PlanWarnings.LoadIncrease, warning.Code);
    }

    [Fact]
    public void LoadIncrease_IsNotEvaluated_WhenTheMetricIsNotCommon()
    {
        var meso = new Mesocycle(PhaseKind.Base, null, [new Microcycle(100, null, false, []), new Microcycle(null, 20, false, [])]);

        Assert.Empty(PlanWarnings.Evaluate(Plan(meso), null));
    }

    [Fact]
    public void LoadIncrease_AcrossMesocycles_IsDetected_AndLocatedOnTheLaterWeek()
    {
        var plan = Plan(Weeks(PhaseKind.Base, 300, 300), Weeks(PhaseKind.Build, 400, 400));

        var warning = Assert.Single(PlanWarnings.Evaluate(plan, null), w => w.Code == PlanWarnings.LoadIncrease);

        Assert.Equal("mesocycles[1].microcycles[0]", warning.Location);
    }

    [Fact]
    public void LoadDecrease_DoesNotWarn_AndReboundAfterARecoveryWeek_IsComparedWithTheLastLoadWeek()
    {
        var plan = Plan(new Mesocycle(PhaseKind.Base, null, [Week(400), Week(200, true), Week(430), Week(300)]));

        Assert.Empty(PlanWarnings.Evaluate(plan, null));

        var tooHigh = Plan(new Mesocycle(PhaseKind.Base, null, [Week(400), Week(200, true), Week(500)]));
        Assert.Contains(PlanWarnings.LoadIncrease, Codes(tooHigh));
    }

    [Fact]
    public void NoRecoveryWeek_FourWeeksDoNotWarn_FiveDo_OncePerRun()
    {
        Assert.DoesNotContain(PlanWarnings.NoRecoveryWeek, Codes(Plan(Weeks(PhaseKind.Base, 300, 300, 300, 300))));

        var five = PlanWarnings.Evaluate(Plan(Weeks(PhaseKind.Base, 300, 300, 300, 300, 300)), null);
        Assert.Single(five, w => w.Code == PlanWarnings.NoRecoveryWeek);

        var twelve = PlanWarnings.Evaluate(Plan(Weeks(PhaseKind.Base, 300, 300, 300, 300, 300, 300), Weeks(PhaseKind.Build, 300, 300, 300, 300, 300, 300)), null);
        Assert.Single(twelve, w => w.Code == PlanWarnings.NoRecoveryWeek);
    }

    [Fact]
    public void RecoveryWeeks_AndUnloadPhases_ResetTheRun()
    {
        var withFlag = Plan(new Mesocycle(PhaseKind.Base, null, [Week(300), Week(300), Week(300), Week(300), Week(200, true), Week(300), Week(300), Week(300), Week(300)]));
        Assert.DoesNotContain(PlanWarnings.NoRecoveryWeek, Codes(withFlag));

        var withRecoveryPhase = Plan(Weeks(PhaseKind.Base, 300, 300, 300, 300), Weeks(PhaseKind.Recovery, 150), Weeks(PhaseKind.Build, 300, 300, 300, 300));
        Assert.DoesNotContain(PlanWarnings.NoRecoveryWeek, Codes(withRecoveryPhase));
    }

    [Fact]
    public void Taper_Shorter_Than7Days_Warns()
    {
        var plan = Plan(Weeks(PhaseKind.Base, 300, 300), Taper(1, taperDays: 5));

        var warning = Assert.Single(PlanWarnings.Evaluate(plan, null), w => w.Code == PlanWarnings.TaperTooShort);

        Assert.Equal("mesocycles[1]", warning.Location);
        Assert.Contains(PlanWarnings.ConventionNote, warning.Message);
    }

    [Fact]
    public void Taper_OfSevenOrMoreDays_DoesNotWarn()
    {
        Assert.DoesNotContain(PlanWarnings.TaperTooShort, Codes(Plan(Weeks(PhaseKind.Base, 300, 300), Taper(1))));
        Assert.DoesNotContain(PlanWarnings.TaperTooShort, Codes(Plan(Weeks(PhaseKind.Base, 300, 300), Taper(1, taperDays: 7))));
        Assert.DoesNotContain(PlanWarnings.TaperTooShort, Codes(Plan(Weeks(PhaseKind.Base, 300, 300), Taper(2))));
    }

    [Fact]
    public void GoalDateInThePast_IsAWarning_NotAnError()
    {
        var plan = SixteenWeekPlan();
        var today = RaceDay.AddDays(1);

        Assert.Empty(PlanValidator.Validate(plan));
        var warning = Assert.Single(PlanWarnings.Evaluate(plan, today));

        Assert.Equal(PlanWarnings.GoalDatePast, warning.Code);
        Assert.Equal("goal.date", warning.Location);
        Assert.Contains(PlanWarnings.ConventionNote, warning.Message);
    }

    [Fact]
    public void GoalDate_TodayOrFuture_OrNoToday_DoesNotWarn()
    {
        var plan = SixteenWeekPlan();

        Assert.Empty(PlanWarnings.Evaluate(plan, RaceDay));
        Assert.Empty(PlanWarnings.Evaluate(plan, RaceDay.AddDays(-30)));
        Assert.Empty(PlanWarnings.Evaluate(plan, null));
        Assert.Empty(PlanWarnings.Evaluate(SixteenWeekPlan() with { Goal = null }, RaceDay.AddDays(400)));
    }

    [Fact]
    public void Evaluate_IsDeterministic_AndTotalOnNull()
    {
        var plan = PlanDocument.Create(WorkoutSport.Run, [Weeks(PhaseKind.Base, 400, 400, 500, 500, 500, 500)]);

        Assert.Equal(PlanWarnings.Evaluate(plan, null), PlanWarnings.Evaluate(plan, null));
        Assert.Empty(PlanWarnings.Evaluate(null!, null));
    }
}
