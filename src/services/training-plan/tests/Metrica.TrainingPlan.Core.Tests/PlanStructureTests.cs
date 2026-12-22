using static Metrica.TrainingPlan.Core.Tests.PlanSamples;

namespace Metrica.TrainingPlan.Core.Tests;

public sealed class PlanStructureTests
{
    [Fact]
    public void Ac008_SixteenWeekPlan_IsValid_AndKeepsTheHierarchy()
    {
        var plan = SixteenWeekPlan();

        Assert.Empty(PlanValidator.Validate(plan));
        Assert.Equal(4, plan.Mesocycles.Count);
        Assert.Equal(16, plan.Mesocycles.Sum(m => m.Microcycles.Count));
        Assert.All(plan.Mesocycles.SelectMany(m => m.Microcycles), m => Assert.NotNull(m.TargetTss));
        Assert.Equal(PhaseKind.Taper, plan.Mesocycles[^1].Phase);
        Assert.Equal(14, PlanValidator.TaperLengthDays(plan.Mesocycles[^1]));
    }

    [Fact]
    public void Ac008_WithKnownStartDate_ThePlanThatEndsOnRaceDayIsValid()
    {
        // 16 settimane = 112 giorni: inizio 112 - 1 giorni prima della gara.
        var start = RaceDay.AddDays(-111);

        Assert.Empty(PlanValidator.Validate(SixteenWeekPlan(startDate: start)));
        Assert.Empty(PlanValidator.Validate(SixteenWeekPlan(startDate: null), [start]));
    }

    [Fact]
    public void Ac009_GapBetweenMesocycles_IsRejected()
    {
        var plan = Plan(Meso(PhaseKind.Base, 4, startWeek: 1), Meso(PhaseKind.Build, 4, startWeek: 6));

        var errors = PlanValidator.Validate(plan);

        Assert.True(Has(errors, "mesocycles[1].startWeek", ValidationErrorTypes.Gap));
    }

    [Fact]
    public void Ac009_OverlapBetweenMesocycles_IsRejected()
    {
        var plan = Plan(Meso(PhaseKind.Base, 4, startWeek: 1), Meso(PhaseKind.Build, 4, startWeek: 4));

        Assert.True(Has(PlanValidator.Validate(plan), "mesocycles[1].startWeek", ValidationErrorTypes.Overlap));
    }

    [Fact]
    public void ContiguousExplicitStartWeeks_AreAccepted()
    {
        var plan = Plan(Meso(PhaseKind.Base, 4, startWeek: 1), Meso(PhaseKind.Build, 4, startWeek: 5), Meso(PhaseKind.Peak, 2, startWeek: 9));

        Assert.Empty(PlanValidator.Validate(plan));
    }

    [Fact]
    public void StartWeek_BelowOne_IsOutOfRange()
    {
        var errors = PlanValidator.Validate(Plan(Meso(PhaseKind.Base, 4, startWeek: 0)));

        Assert.True(Has(errors, "mesocycles[0].startWeek", ValidationErrorTypes.OutOfRange));
    }

    [Fact]
    public void Ac009_TaperThatDoesNotEndOnRaceDay_IsRejected_WhenDatesAreKnown()
    {
        // Il piano finisce una settimana dopo la gara.
        var start = RaceDay.AddDays(-111 + 7);
        var errors = PlanValidator.Validate(SixteenWeekPlan(startDate: start));

        Assert.True(Has(errors, "goal.date", ValidationErrorTypes.TaperNotAtRace));
    }

    [Fact]
    public void Ac009_TaperThatEndsBeforeRaceDay_IsRejected_WithKnownDatesParameter()
    {
        var start = RaceDay.AddDays(-111 - 7);

        Assert.True(Has(PlanValidator.Validate(SixteenWeekPlan(), [start]), "goal.date", ValidationErrorTypes.TaperNotAtRace));
    }

    [Fact]
    public void GoalDateOnly_AnchorsThePlanToItsLastDay_SoTheCheckIsSatisfied()
    {
        var plan = SixteenWeekPlan();

        Assert.Equal(RaceDay.AddDays(-111), PlanValidator.ResolveStartDate(plan));
        Assert.Empty(PlanValidator.Validate(plan));
    }

    [Fact]
    public void StartDateOnly_AnchorsTheDatesFromThere()
    {
        var plan = SixteenWeekPlan() with { Goal = null, StartDate = new DateOnly(2027, 3, 1) };

        Assert.Equal(new DateOnly(2027, 3, 1), PlanValidator.ResolveStartDate(plan));
        Assert.Empty(PlanValidator.Validate(plan));
    }

    [Fact]
    public void ResolveStartDate_PrefersTheDocumentStartDate_ThenKnownDates_ThenTheGoal()
    {
        var withStart = SixteenWeekPlan(startDate: new DateOnly(2027, 1, 4));
        Assert.Equal(new DateOnly(2027, 1, 4), PlanValidator.ResolveStartDate(withStart, [new DateOnly(2027, 1, 11)]));
        Assert.Equal(new DateOnly(2027, 1, 11), PlanValidator.ResolveStartDate(SixteenWeekPlan(), [new DateOnly(2027, 1, 18), new DateOnly(2027, 1, 11)]));
        Assert.Null(PlanValidator.ResolveStartDate(SixteenWeekPlan() with { Goal = null }));
        Assert.Null(PlanValidator.ResolveStartDate(PlanDocument.Create(WorkoutSport.Run, [])));
    }

    [Fact]
    public void WithoutDates_TheTaperMustBeTheLastPhaseBeforeTheRacePhase()
    {
        var noGoal = SixteenWeekPlan() with { Goal = null };
        Assert.Empty(PlanValidator.Validate(noGoal));

        var taperThenPeak = Plan(Meso(PhaseKind.Base, 4), Taper(), Meso(PhaseKind.Peak, 2));
        Assert.True(Has(PlanValidator.Validate(taperThenPeak), "mesocycles[1].phase", ValidationErrorTypes.PhaseOrder));

        var withRace = Plan(Meso(PhaseKind.Base, 4), Taper(), Meso(PhaseKind.Race, 1));
        Assert.Empty(PlanValidator.Validate(withRace));

        var taperNotBeforeRace = Plan(Taper(), Meso(PhaseKind.Base, 4), Meso(PhaseKind.Race, 1));
        Assert.True(Has(PlanValidator.Validate(taperNotBeforeRace), "mesocycles[0].phase", ValidationErrorTypes.PhaseOrder));
    }

    [Fact]
    public void RacePhase_MustBeLast_ExceptRecovery_AndSingle()
    {
        var raceThenBase = Plan(Meso(PhaseKind.Race, 1), Meso(PhaseKind.Base, 2));
        Assert.True(Has(PlanValidator.Validate(raceThenBase), "mesocycles[0].phase", ValidationErrorTypes.PhaseOrder));

        var raceThenRecovery = Plan(Meso(PhaseKind.Base, 4), Taper(), Meso(PhaseKind.Race, 1), Meso(PhaseKind.Recovery, 1));
        Assert.Empty(PlanValidator.Validate(raceThenRecovery));

        var twoRaces = Plan(Taper(), Meso(PhaseKind.Race, 1), Taper(), Meso(PhaseKind.Race, 1));
        Assert.Contains(PlanValidator.Validate(twoRaces), e => e.Type == ValidationErrorTypes.PhaseOrder);
    }

    [Fact]
    public void RacePhase_WithKnownDates_RaceDayMustFallInTheRaceWeek()
    {
        // 4 + 2 + 1 settimane: la settimana di gara e' la settima (giorni 42..48 dall'inizio).
        var plan = Plan(Meso(PhaseKind.Base, 4), Taper(), Meso(PhaseKind.Race, 1)) with { Goal = new PlanGoal(null, new DateOnly(2027, 2, 14), null) };
        var start = new DateOnly(2027, 1, 1);

        // Giorno di gara dall'inizio: 44 con start; la settimana di gara copre i giorni 42..48.
        Assert.Empty(PlanValidator.Validate(plan with { StartDate = start }));
        Assert.Empty(PlanValidator.Validate(plan with { StartDate = start.AddDays(2) }));
        Assert.Empty(PlanValidator.Validate(plan with { StartDate = start.AddDays(-4) }));
        Assert.True(Has(PlanValidator.Validate(plan with { StartDate = start.AddDays(3) }), "goal.date", ValidationErrorTypes.TaperNotAtRace));
        Assert.True(Has(PlanValidator.Validate(plan with { StartDate = start.AddDays(-5) }), "goal.date", ValidationErrorTypes.TaperNotAtRace));
    }

    [Fact]
    public void Duration_104WeeksIsAccepted_105IsRejected()
    {
        Assert.Empty(PlanValidator.Validate(PlanOfWeeks(104)));

        var errors = PlanValidator.Validate(PlanOfWeeks(105));

        Assert.True(Has(errors, "mesocycles", ValidationErrorTypes.OutOfRange));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public void Mesocycle_WithZeroOrSevenMicrocycles_IsRejected(int count)
    {
        var meso = new Mesocycle(PhaseKind.Base, null, Enumerable.Range(0, count).Select(_ => Week(300)).ToList());

        var errors = PlanValidator.Validate(Plan(Meso(PhaseKind.Base, 2), meso));

        Assert.True(Has(errors, "mesocycles[1].microcycles", ValidationErrorTypes.OutOfRange));
    }

    [Fact]
    public void Mesocycle_WithOneAndSixMicrocycles_IsAccepted()
    {
        Assert.Empty(PlanValidator.Validate(Plan(Meso(PhaseKind.Recovery, 1), Meso(PhaseKind.Base, 6))));
    }

    public static TheoryData<PhaseKind, int, bool> PhaseDurations()
    {
        var data = new TheoryData<PhaseKind, int, bool>();
        foreach (var phase in Enum.GetValues<PhaseKind>())
        {
            var d = PhaseDefaults.For(phase);
            for (var weeks = 1; weeks <= 6; weeks++)
            {
                data.Add(phase, weeks, weeks >= d.MinWeeks && weeks <= d.MaxWeeks);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(PhaseDurations))]
    public void PhaseDurations_FollowTheDeclaredTable(PhaseKind phase, int weeks, bool allowed)
    {
        // Contesto neutro per l'ordine delle fasi: una sola fase.
        var errors = PlanValidator.Validate(Plan(Meso(phase, weeks)));

        Assert.Equal(allowed, !Has(errors, "mesocycles[0].microcycles", ValidationErrorTypes.OutOfRange));
    }

    [Fact]
    public void PhaseDefaultsTable_IsConsistent()
    {
        foreach (var phase in Enum.GetValues<PhaseKind>())
        {
            var d = PhaseDefaults.For(phase);
            Assert.InRange(d.MinWeeks, 1, 6);
            Assert.InRange(d.MaxWeeks, d.MinWeeks, 6);
            Assert.InRange(d.DefaultWeeks, d.MinWeeks, d.MaxWeeks);
            Assert.InRange(d.LoadFraction, 0.1, 2.0);
        }

        Assert.Equal(TaperDefaults.DurationDays, PhaseDefaults.For(PhaseKind.Taper).DefaultWeeks * 7);
        Assert.Equal(1.0 - TaperDefaults.ReductionPercent / 100, PhaseDefaults.For(PhaseKind.Taper).LoadFraction, 9);
        Assert.Equal(TaperDefaults.MaxDurationDays, PhaseDefaults.For(PhaseKind.Taper).MaxWeeks * 7);
        Assert.Equal((1, 1), (PhaseDefaults.For(PhaseKind.Race).MinWeeks, PhaseDefaults.For(PhaseKind.Race).MaxWeeks));
    }

    [Theory]
    [InlineData(29.0, false)]
    [InlineData(30.0, true)]
    [InlineData(50.0, true)]
    [InlineData(70.0, true)]
    [InlineData(71.0, false)]
    public void TaperReduction_MustBeBetween30And70(double percent, bool valid)
    {
        var errors = PlanValidator.Validate(Plan(Meso(PhaseKind.Base, 4), Taper(reduction: percent)));

        Assert.Equal(valid, !Has(errors, "mesocycles[1].taperReductionPercent", ValidationErrorTypes.OutOfRange));
    }

    [Fact]
    public void TaperReduction_NotFinite_IsReported()
    {
        var errors = PlanValidator.Validate(Plan(Meso(PhaseKind.Base, 4), Taper(reduction: double.NaN)));

        Assert.True(Has(errors, "mesocycles[1].taperReductionPercent", ValidationErrorTypes.NotFinite));
    }

    [Theory]
    [InlineData(1, 1, true)]
    [InlineData(14, 2, true)]
    [InlineData(21, 3, true)]
    [InlineData(22, 3, false)]
    [InlineData(22, 4, false)]
    [InlineData(0, 1, false)]
    [InlineData(10, 3, false)]
    public void TaperDays_UpTo21_AndConsistentWithTheWeeks(int days, int weeks, bool valid)
    {
        var errors = PlanValidator.Validate(Plan(Meso(PhaseKind.Base, 4), Taper(weeks: weeks, taperDays: days)));

        Assert.Equal(valid, !errors.Any(e => e.Field.StartsWith("mesocycles[1]", StringComparison.Ordinal)));
    }

    [Fact]
    public void TaperOfFourWeeks_28Days_IsRejected()
    {
        var errors = PlanValidator.Validate(Plan(Meso(PhaseKind.Base, 4), Taper(weeks: 4)));

        Assert.True(Has(errors, "mesocycles[1].microcycles", ValidationErrorTypes.OutOfRange));
    }

    [Fact]
    public void TaperFields_OnANonTaperPhase_AreInvalidType()
    {
        var meso = Meso(PhaseKind.Base, 4) with { TaperDays = 14, TaperReductionPercent = 50 };

        var errors = PlanValidator.Validate(Plan(meso));

        Assert.True(Has(errors, "mesocycles[0].taperDays", ValidationErrorTypes.InvalidType));
        Assert.True(Has(errors, "mesocycles[0].taperReductionPercent", ValidationErrorTypes.InvalidType));
    }

    [Fact]
    public void Microcycle_Loads_AreValidatedWithFieldPaths()
    {
        var bad = new Mesocycle(PhaseKind.Base, null,
        [
            Week(300),
            new Microcycle(-1, null, false, []),
            new Microcycle(double.NaN, null, false, []),
            new Microcycle(PlanLimits.MaxWeeklyTss + 1, null, false, []),
            new Microcycle(null, PlanLimits.MaxWeeklyHours + 1, false, []),
            new Microcycle(null, double.PositiveInfinity, false, []),
        ]);

        var errors = PlanValidator.Validate(Plan(bad));

        Assert.True(Has(errors, "mesocycles[0].microcycles[1].targetTss", ValidationErrorTypes.OutOfRange));
        Assert.True(Has(errors, "mesocycles[0].microcycles[2].targetTss", ValidationErrorTypes.NotFinite));
        Assert.True(Has(errors, "mesocycles[0].microcycles[3].targetTss", ValidationErrorTypes.OutOfRange));
        Assert.True(Has(errors, "mesocycles[0].microcycles[4].targetHours", ValidationErrorTypes.OutOfRange));
        Assert.True(Has(errors, "mesocycles[0].microcycles[5].targetHours", ValidationErrorTypes.NotFinite));
    }

    [Fact]
    public void Microcycle_NeedsTssOrHours_AndAcceptsEither()
    {
        var meso = new Mesocycle(PhaseKind.Base, null,
        [
            new Microcycle(null, null, false, []),
            new Microcycle(null, 8, false, []),
            new Microcycle(0, 0, false, []),
            new Microcycle(PlanLimits.MaxWeeklyTss, PlanLimits.MaxWeeklyHours, false, []),
        ]);

        var errors = PlanValidator.Validate(Plan(meso));

        Assert.Equal([new ValidationError("mesocycles[0].microcycles[0]", ValidationErrorTypes.Required)], errors);
    }

    [Fact]
    public void Workouts_AreValidatedPerDay()
    {
        var micro = new Microcycle(300, null, false,
        [
            new PlannedDayWorkout(0, "tpl-1"),
            new PlannedDayWorkout(6, "tpl-2"),
            new PlannedDayWorkout(7, "tpl-3"),
            new PlannedDayWorkout(-1, "tpl-4"),
            new PlannedDayWorkout(2, ""),
            new PlannedDayWorkout(2, null!),
            new PlannedDayWorkout(2, new string('x', PlanLimits.MaxTemplateIdLength + 1)),
        ]);

        var errors = PlanValidator.Validate(Plan(new Mesocycle(PhaseKind.Base, null, [micro, Week(300)])));

        Assert.Equal(5, errors.Count);
        Assert.True(Has(errors, "mesocycles[0].microcycles[0].workouts[2].dayIndex", ValidationErrorTypes.OutOfRange));
        Assert.True(Has(errors, "mesocycles[0].microcycles[0].workouts[3].dayIndex", ValidationErrorTypes.OutOfRange));
        Assert.True(Has(errors, "mesocycles[0].microcycles[0].workouts[4].templateId", ValidationErrorTypes.Required));
        Assert.True(Has(errors, "mesocycles[0].microcycles[0].workouts[5].templateId", ValidationErrorTypes.Required));
        Assert.True(Has(errors, "mesocycles[0].microcycles[0].workouts[6].templateId", ValidationErrorTypes.OutOfRange));
    }

    [Fact]
    public void Workouts_PerMicrocycle_AreCapped()
    {
        var workouts = Enumerable.Range(0, PlanLimits.MaxWorkoutsPerMicrocycle + 1).Select(i => new PlannedDayWorkout(i % 7, "t")).ToList();
        var micro = new Microcycle(300, null, false, workouts);

        var errors = PlanValidator.Validate(Plan(new Mesocycle(PhaseKind.Base, null, [micro, Week(300)])));

        Assert.True(Has(errors, "mesocycles[0].microcycles[0].workouts", ValidationErrorTypes.OutOfRange));
    }

    [Fact]
    public void WorkoutSport_MustMatchThePlanSport_WhenKnown()
    {
        PlanDocument WithWorkout(WorkoutSport planSport, WorkoutSport? workoutSport) =>
            PlanDocument.Create(planSport, [new Mesocycle(PhaseKind.Base, null, [Week(300, false, new PlannedDayWorkout(1, "t", workoutSport)), Week(300)])]);

        Assert.Empty(PlanValidator.Validate(WithWorkout(WorkoutSport.Run, WorkoutSport.Run)));
        Assert.Empty(PlanValidator.Validate(WithWorkout(WorkoutSport.Run, null)));
        Assert.Empty(PlanValidator.Validate(WithWorkout(WorkoutSport.Multisport, WorkoutSport.Swim)));
        Assert.Empty(PlanValidator.Validate(WithWorkout(WorkoutSport.Multisport, WorkoutSport.Multisport)));
        Assert.True(Has(
            PlanValidator.Validate(WithWorkout(WorkoutSport.Run, WorkoutSport.Ride)),
            "mesocycles[0].microcycles[0].workouts[0].sport",
            ValidationErrorTypes.SportMismatch));
        Assert.True(Has(
            PlanValidator.Validate(WithWorkout(WorkoutSport.Swim, WorkoutSport.Multisport)),
            "mesocycles[0].microcycles[0].workouts[0].sport",
            ValidationErrorTypes.SportMismatch));
    }

    [Fact]
    public void Header_FieldsAreValidated()
    {
        var plan = SixteenWeekPlan() with { SchemaVersion = 2, Sport = (WorkoutSport)99 };
        var errors = PlanValidator.Validate(plan);
        Assert.True(Has(errors, "schemaVersion", ValidationErrorTypes.OutOfRange));
        Assert.True(Has(errors, "sport", ValidationErrorTypes.InvalidType));

        var goal = SixteenWeekPlan() with { Goal = new PlanGoal(new string('n', 121), RaceDay, new string('r', 61)) };
        errors = PlanValidator.Validate(goal);
        Assert.True(Has(errors, "goal.name", ValidationErrorTypes.OutOfRange));
        Assert.True(Has(errors, "goal.raceType", ValidationErrorTypes.OutOfRange));

        var blank = SixteenWeekPlan() with { Goal = new PlanGoal("  ", RaceDay, " ") };
        errors = PlanValidator.Validate(blank);
        Assert.True(Has(errors, "goal.name", ValidationErrorTypes.Required));
        Assert.True(Has(errors, "goal.raceType", ValidationErrorTypes.Required));

        var okLimits = SixteenWeekPlan() with { Goal = new PlanGoal(new string('n', 120), RaceDay, new string('r', 60)) };
        Assert.Empty(PlanValidator.Validate(okLimits));

        Assert.True(Has(PlanValidator.Validate(PlanDocument.Create(WorkoutSport.Run, [])), "mesocycles", ValidationErrorTypes.Required));
    }

    [Fact]
    public void MesocycleName_IsLimited()
    {
        var meso = Meso(PhaseKind.Base, 2) with { Name = new string('m', PlanLimits.MaxNameLength + 1) };

        Assert.True(Has(PlanValidator.Validate(Plan(meso)), "mesocycles[0].name", ValidationErrorTypes.OutOfRange));
    }

    [Fact]
    public void Validator_IsTotal_OnOddInput()
    {
        Assert.Equal([new ValidationError("document", ValidationErrorTypes.Required)], PlanValidator.Validate(null!));

        var nulls = new PlanDocument(1, WorkoutSport.Run, null, null, null!);
        Assert.True(Has(PlanValidator.Validate(nulls), "mesocycles", ValidationErrorTypes.Required));

        var oddMesos = new PlanDocument(1, WorkoutSport.Run, null, null,
        [
            null!,
            new Mesocycle((PhaseKind)42, null, null!),
            new Mesocycle(PhaseKind.Base, null, [null!, new Microcycle(1, null, false, null!), new Microcycle(1, null, false, [null!])]),
        ]);
        var errors = PlanValidator.Validate(oddMesos);
        Assert.True(Has(errors, "mesocycles[0]", ValidationErrorTypes.Required));
        Assert.True(Has(errors, "mesocycles[1].phase", ValidationErrorTypes.InvalidType));
        Assert.True(Has(errors, "mesocycles[1].microcycles", ValidationErrorTypes.Required));
        Assert.True(Has(errors, "mesocycles[2].microcycles[0]", ValidationErrorTypes.Required));
        Assert.True(Has(errors, "mesocycles[2].microcycles[1].workouts", ValidationErrorTypes.Required));
        Assert.True(Has(errors, "mesocycles[2].microcycles[2].workouts[0]", ValidationErrorTypes.Required));

        var extremeDates = SixteenWeekPlan(DateOnly.MaxValue, DateOnly.MaxValue);
        _ = PlanValidator.Validate(extremeDates);
        _ = PlanValidator.Validate(SixteenWeekPlan(DateOnly.MinValue, DateOnly.MinValue));
        _ = PlanValidator.Validate(SixteenWeekPlan(DateOnly.MinValue), [DateOnly.MaxValue]);
        Assert.Null(PlanValidator.ResolveStartDate(SixteenWeekPlan(DateOnly.MinValue)));
        _ = PlanWarnings.Evaluate(null!, null);
        _ = PlanWarnings.Evaluate(oddMesos, DateOnly.MaxValue);
    }

    [Fact]
    public void Validator_IsTotal_OnRandomisedPlans()
    {
        var rng = new Random(1234);
        var phases = Enum.GetValues<PhaseKind>();
        double?[] loads = [null, 0, 100, -5, double.NaN, double.PositiveInfinity, 5000, 12];
        for (var i = 0; i < 300; i++)
        {
            var mesos = Enumerable.Range(0, rng.Next(0, 6)).Select(_ => new Mesocycle(
                phases[rng.Next(phases.Length)],
                rng.Next(3) == 0 ? null : new string('a', rng.Next(0, 200)),
                Enumerable.Range(0, rng.Next(0, 9)).Select(_ => new Microcycle(
                    loads[rng.Next(loads.Length)],
                    loads[rng.Next(loads.Length)],
                    rng.Next(2) == 0,
                    Enumerable.Range(0, rng.Next(0, 4)).Select(_ => new PlannedDayWorkout(rng.Next(-2, 10), rng.Next(3) == 0 ? "" : "t")).ToList())).ToList(),
                rng.Next(3) == 0 ? null : rng.Next(-2, 20),
                rng.Next(3) == 0 ? null : rng.Next(-2, 30),
                rng.Next(3) == 0 ? null : rng.Next(-10, 120))).ToList();
            var plan = new PlanDocument(rng.Next(0, 3), (WorkoutSport)rng.Next(0, 5), rng.Next(2) == 0 ? null : new PlanGoal("g", new DateOnly(2027, 1, 1).AddDays(rng.Next(0, 400)), "x"), null, mesos);

            var errors = PlanValidator.Validate(plan);
            _ = PlanWarnings.Evaluate(plan, new DateOnly(2027, 1, 1));

            Assert.NotNull(errors);
        }
    }

    [Fact]
    public void TaperDefaults_AreTheDeclaredConvention()
    {
        Assert.Equal(50, TaperDefaults.ReductionPercent);
        Assert.Equal(14, TaperDefaults.DurationDays);
        Assert.Equal(21, TaperDefaults.MaxDurationDays);
        Assert.Equal(30, TaperDefaults.MinReductionPercent);
        Assert.Equal(70, TaperDefaults.MaxReductionPercent);
        Assert.True(TaperDefaults.IntensityUnchanged);
        Assert.True(TaperDefaults.FrequencyUnchanged);
        Assert.Contains("convenzione, non soglia di sicurezza", TaperDefaults.Explanation);
        Assert.Contains("meta-analisi", TaperDefaults.Explanation);
    }
}
