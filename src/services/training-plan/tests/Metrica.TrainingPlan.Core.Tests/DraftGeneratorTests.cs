namespace Metrica.TrainingPlan.Core.Tests;

public sealed class DraftGeneratorTests
{
    private static readonly DateOnly Race = new(2027, 6, 13);

    private static readonly DayOfWeek[] ThreeDays = [DayOfWeek.Tuesday, DayOfWeek.Thursday, DayOfWeek.Sunday];

    private static DraftRequest Request(
        double hours = 8,
        WorkoutSport sport = WorkoutSport.Run,
        DateOnly? start = null,
        IReadOnlyCollection<DayOfWeek>? days = null,
        DateOnly? race = null) =>
        new("Mezza di prova", "mezza maratona", race ?? Race, sport, hours, days ?? ThreeDays, start);

    private static List<(PhaseKind Phase, Microcycle Week)> Weeks(PlanDocument plan) =>
        plan.Mesocycles.SelectMany(m => m.Microcycles.Select(w => (m.Phase, w))).ToList();

    [Fact]
    public void SameRequest_GivesSameResult_AndByteIdenticalJson()
    {
        var first = DraftGenerator.Generate(Request());
        var second = DraftGenerator.Generate(Request());

        Assert.NotNull(first.Plan);
        Assert.Equal(PlanDocumentJson.Serialize(first.Plan!), PlanDocumentJson.Serialize(second.Plan!));
        Assert.Equal(first.Assumptions, second.Assumptions);
        Assert.Equal(first.Warnings, second.Warnings);
    }

    [Fact]
    public void AvailableDaysOrderAndDuplicates_DoNotChangeTheResult()
    {
        var a = DraftGenerator.Generate(Request(days: [DayOfWeek.Sunday, DayOfWeek.Tuesday, DayOfWeek.Thursday]));
        var b = DraftGenerator.Generate(Request(days: [DayOfWeek.Thursday, DayOfWeek.Sunday, DayOfWeek.Tuesday, DayOfWeek.Sunday]));

        Assert.Equal(PlanDocumentJson.Serialize(a.Plan!), PlanDocumentJson.Serialize(b.Plan!));
        Assert.Equal(a.Assumptions, b.Assumptions);
    }

    [Fact]
    public void EveryAssumption_IsPresent_WithIdAndItalianText()
    {
        var result = DraftGenerator.Generate(Request());

        var ids = result.Assumptions.Select(a => a.Id).ToList();
        foreach (var id in DraftAssumptionIds.Always)
        {
            Assert.Contains(id, ids);
        }

        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.All(result.Assumptions, a => Assert.False(string.IsNullOrWhiteSpace(a.Text)));
        Assert.Contains("convenzione", result.Assumptions.Single(a => a.Id == DraftAssumptionIds.TaperConvention).Text);
        Assert.Contains("martedi", result.Assumptions.Single(a => a.Id == DraftAssumptionIds.AvailableDays).Text);
    }

    [Fact]
    public void DefaultDraft_HasTwelveWeeks_WithCatalogStructure()
    {
        var result = DraftGenerator.Generate(Request(hours: 10));
        var plan = result.Plan!;
        var weeks = Weeks(plan);

        Assert.Equal(12, weeks.Count);
        Assert.Null(plan.StartDate);
        Assert.Equal(new PlanGoal("Mezza di prova", Race, "mezza maratona"), plan.Goal);
        Assert.Equal(WorkoutSport.Run, plan.Sport);
        Assert.Equal(PhaseKind.Race, plan.Mesocycles[^1].Phase);
        Assert.Equal(PhaseKind.Taper, plan.Mesocycles[^2].Phase);
        Assert.Equal(14, plan.Mesocycles[^2].TaperDays);
        Assert.Equal(TaperDefaults.ReductionPercent, plan.Mesocycles[^2].TaperReductionPercent);
        var phases = plan.Mesocycles.Select(m => m.Phase).Distinct().ToList();
        Assert.Equal([PhaseKind.Base, PhaseKind.Build, PhaseKind.Peak, PhaseKind.Taper, PhaseKind.Race], phases);

        // Settimane di scarico: la 4a e l'8a (indici 3 e 7), solo nelle fasi di carico.
        var recovery = weeks.Select((w, i) => (w, i)).Where(x => x.w.Week.IsRecovery).Select(x => x.i).ToList();
        Assert.Equal([3, 7], recovery);
        Assert.All(weeks, w => Assert.Empty(w.Week.Workouts));
        Assert.All(weeks, w => Assert.Null(w.Week.TargetTss));
    }

    [Fact]
    public void LoadNumbers_FollowDeclaredRules()
    {
        var weeks = Weeks(DraftGenerator.Generate(Request(hours: 10)).Plan!);

        var normal = weeks.Where(w => w.Phase is PhaseKind.Base or PhaseKind.Build or PhaseKind.Peak && !w.Week.IsRecovery).Select(w => w.Week.TargetHours!.Value).ToList();
        Assert.Equal(7.0, normal[0], 2);
        Assert.Equal(10.0, normal.Max(), 2);
        Assert.Equal(normal.Max(), normal[^1], 2);

        for (var i = 0; i < weeks.Count; i++)
        {
            if (!weeks[i].Week.IsRecovery)
            {
                continue;
            }

            Assert.InRange(weeks[i].Week.TargetHours!.Value, (0.7 * weeks[i - 1].Week.TargetHours!.Value) - 0.01, (0.7 * weeks[i - 1].Week.TargetHours!.Value) + 0.01);
        }

        var lastNormal = normal[^1];
        var taper = weeks.Where(w => w.Phase == PhaseKind.Taper).ToList();
        Assert.Equal(2, taper.Count);
        Assert.All(taper, w => Assert.Equal(lastNormal * 0.5, w.Week.TargetHours!.Value, 2));
        Assert.Equal(lastNormal * 0.5, weeks[^1].Week.TargetHours!.Value, 2);
    }

    [Fact]
    public void LongPlan_ReachesRequestedHours_AndNeverExceedsThem()
    {
        var weeks = Weeks(DraftGenerator.Generate(Request(hours: 12.5, start: Race.AddDays(-7 * 30 + 1))).Plan!);

        Assert.Equal(30, weeks.Count);
        Assert.Equal(12.5, weeks.Max(w => w.Week.TargetHours!.Value), 2);
    }

    [Fact]
    public void StartDate_DrivesWeeksAndIsStoredInThePlan()
    {
        var start = Race.AddDays(-7 * 20 + 1);
        var result = DraftGenerator.Generate(Request(start: start));

        Assert.Equal(20, Weeks(result.Plan!).Count);
        Assert.Equal(start, result.Plan!.StartDate);
        Assert.Contains(result.Assumptions, a => a.Id == DraftAssumptionIds.WeeksRule);
        Assert.DoesNotContain(result.Assumptions, a => a.Id == DraftAssumptionIds.StartDateAdjusted);
    }

    [Fact]
    public void StartDate_NotAlignedToWeeks_RoundsUpAndStillValidates()
    {
        var start = Race.AddDays(-100);
        var result = DraftGenerator.Generate(Request(start: start));

        Assert.Equal(15, Weeks(result.Plan!).Count);
        Assert.Equal(start, result.Plan!.StartDate);
        Assert.Empty(result.Errors);
        Assert.Empty(PlanValidator.Validate(result.Plan, [start]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-20)]
    [InlineData(10)]
    public void StartDate_TooCloseOrAfterTheRace_IsMovedBackToFourWeeks(int offsetDays)
    {
        var result = DraftGenerator.Generate(Request(start: Race.AddDays(offsetDays)));

        Assert.Empty(result.Errors);
        Assert.Equal(4, Weeks(result.Plan!).Count);
        Assert.Equal(Race.AddDays(-27), result.Plan!.StartDate);
        Assert.Contains(result.Assumptions, a => a.Id == DraftAssumptionIds.StartDateAdjusted);
        Assert.Empty(PlanValidator.Validate(result.Plan, [result.Plan.StartDate!.Value]));
    }

    [Fact]
    public void StartDate_TooFarFromTheRace_IsCappedAtMaxWeeks()
    {
        var result = DraftGenerator.Generate(Request(start: Race.AddDays(-3000)));

        Assert.Empty(result.Errors);
        Assert.Equal(PlanLimits.MaxWeeks, Weeks(result.Plan!).Count);
        Assert.Contains(result.Assumptions, a => a.Id == DraftAssumptionIds.StartDateAdjusted);
        Assert.Empty(PlanValidator.Validate(result.Plan!, [result.Plan!.StartDate!.Value]));
        Assert.Empty(result.Warnings);
    }

    public static IEnumerable<object[]> GridCases()
    {
        DayOfWeek[][] daySets =
        [
            [DayOfWeek.Monday],
            ThreeDays,
            [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday],
        ];
        foreach (var sport in new[] { WorkoutSport.Run, WorkoutSport.Ride, WorkoutSport.Swim, WorkoutSport.Multisport })
        {
            for (var d = 0; d < daySets.Length; d++)
            {
                yield return [sport, d];
            }
        }
    }

    [Theory]
    [MemberData(nameof(GridCases))]
    public void Grid_WeeksHoursSportsDays_AlwaysValidWithoutWarnings(WorkoutSport sport, int daySet)
    {
        DayOfWeek[][] daySets =
        [
            [DayOfWeek.Monday],
            ThreeDays,
            [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday],
        ];
        foreach (var weeks in Enumerable.Range(4, 37))
        {
            foreach (var hours in new[] { 3.0, 4.5, 7.25, 10.0, 13.3, 20.0 })
            {
                var start = Race.AddDays(-7 * weeks + 1);
                foreach (var withStart in new[] { true, false })
                {
                    var request = Request(hours, sport, withStart ? start : null, daySets[daySet]);
                    var result = DraftGenerator.Generate(request);
                    var label = $"{sport} w={weeks} h={hours} start={withStart}";

                    Assert.True(result.Plan is not null, label);
                    Assert.True(result.Errors.Count == 0, label);
                    Assert.True(result.Warnings.Count == 0, label + ": " + string.Join(",", result.Warnings.Select(w => w.Code)));
                    var known = new[] { PlanValidator.ResolveStartDate(result.Plan!)!.Value };
                    Assert.True(PlanValidator.Validate(result.Plan!, known).Count == 0, label);
                    Assert.True(PlanWarnings.Evaluate(result.Plan!).Count == 0, label);
                    if (!withStart)
                    {
                        Assert.Equal(12, Weeks(result.Plan!).Count);
                    }
                    else
                    {
                        Assert.Equal(weeks, Weeks(result.Plan!).Count);
                    }

                    var json = PlanDocumentJson.Serialize(result.Plan!);
                    Assert.Equal(json, PlanDocumentJson.Serialize(PlanDocumentJson.Deserialize(json)));
                }
            }
        }
    }

    [Fact]
    public void EditedDraft_AfterConfirmation_StillValidatesThroughTheNormalValidator()
    {
        var draft = DraftGenerator.Generate(Request()).Plan!;

        var first = draft.Mesocycles[0];
        var edited = first with
        {
            Name = "Base modificata",
            Microcycles =
            [
                first.Microcycles[0] with { TargetHours = 6.5, Workouts = [new PlannedDayWorkout(1, "tpl-easy", WorkoutSport.Run)] },
                .. first.Microcycles.Skip(1),
            ],
        };
        var plan = draft with { Mesocycles = [edited, .. draft.Mesocycles.Skip(1)] };

        Assert.IsType<PlanDocument>(plan);
        Assert.Empty(PlanValidator.Validate(plan, [PlanValidator.ResolveStartDate(plan)!.Value]));
        var roundTrip = PlanDocumentJson.Deserialize(PlanDocumentJson.Serialize(plan));
        Assert.Equal("tpl-easy", roundTrip.Mesocycles[0].Microcycles[0].Workouts.Single().TemplateId);
        Assert.Equal(6.5, roundTrip.Mesocycles[0].Microcycles[0].TargetHours);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(0)]
    [InlineData(0.5)]
    [InlineData(-3)]
    [InlineData(100.5)]
    public void InvalidHours_ReturnErrors_AndNoPlan(double hours)
    {
        var result = DraftGenerator.Generate(Request(hours: hours));

        Assert.Null(result.Plan);
        Assert.Contains(result.Errors, e => e.Field == "weeklyHours");
        Assert.Empty(result.Assumptions);
    }

    [Fact]
    public void InvalidDaysSportAndTexts_ReturnErrors()
    {
        Assert.Contains(DraftGenerator.Generate(Request(days: [])).Errors, e => e is { Field: "availableDays", Type: ValidationErrorTypes.Required });
        Assert.Contains(DraftGenerator.Generate(Request(days: [(DayOfWeek)9])).Errors, e => e.Field == "availableDays");
        Assert.Contains(DraftGenerator.Generate(Request(sport: (WorkoutSport)9)).Errors, e => e.Field == "sport");
        Assert.Contains(DraftGenerator.Generate(Request() with { RaceName = new string('x', PlanLimits.MaxNameLength + 1) }).Errors, e => e.Field == "raceName");
        Assert.Contains(DraftGenerator.Generate(Request() with { RaceType = new string('x', PlanLimits.MaxRaceTypeLength + 1) }).Errors, e => e.Field == "raceType");
        Assert.Contains(DraftGenerator.Generate(Request(race: DateOnly.MinValue.AddDays(10))).Errors, e => e.Field == "raceDate");
        Assert.Contains(DraftGenerator.Generate(null!).Errors, e => e.Field == "request");
    }

    [Fact]
    public void BlankNames_BecomeNull_AndNamesAreTrimmed()
    {
        var plan = DraftGenerator.Generate(Request() with { RaceName = "  Gara  ", RaceType = "   " }).Plan!;

        Assert.Equal("Gara", plan.Goal!.Name);
        Assert.Null(plan.Goal.RaceType);
    }
}
