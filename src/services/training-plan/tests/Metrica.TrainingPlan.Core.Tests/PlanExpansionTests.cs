namespace Metrica.TrainingPlan.Core.Tests;

public sealed class PlanExpansionTests
{
    /// <summary>Lunedi.</summary>
    private static readonly DateOnly Start = new(2027, 1, 4);

    private const string PlanId = "plan-1";

    private static PlanDocument SamplePlan(string week3Template = "t4") =>
        PlanDocument.Create(
            WorkoutSport.Run,
            [
                new Mesocycle(PhaseKind.Base, null,
                [
                    new Microcycle(null, 5, false, [new PlannedDayWorkout(0, "t1"), new PlannedDayWorkout(2, "t2", WorkoutSport.Run)]),
                    new Microcycle(null, 5, false, [new PlannedDayWorkout(6, "t3")]),
                ]),
                new Mesocycle(PhaseKind.Build, null,
                [
                    new Microcycle(null, 5, false, []),
                    new Microcycle(null, 5, false, [new PlannedDayWorkout(4, "tx"), new PlannedDayWorkout(1, week3Template)]),
                ]),
            ]);

    private static ExistingEntry Existing(string id, DateOnly date, string template, EntryOrigin origin = EntryOrigin.FromPlan, bool matched = false, bool modified = false) =>
        new(id, date, template, origin, matched, modified);

    /// <summary>Le voci generate dal piano, come sarebbero salvate.</summary>
    private static List<ExistingEntry> Stored(PlanDocument plan) =>
        PlanExpansion.Expand(plan, Start, PlanId).Select((e, i) => Existing("e" + i, e.Date, e.TemplateId)).ToList();

    [Fact]
    public void Expand_GeneratesSnapshotsWithDatesAndReferences()
    {
        var entries = PlanExpansion.Expand(SamplePlan(), Start, PlanId);

        Assert.Equal(5, entries.Count);
        Assert.Equal(
            [Start, Start.AddDays(2), Start.AddDays(13), Start.AddDays(22), Start.AddDays(25)],
            entries.Select(e => e.Date).ToArray());
        var last = entries[^1];
        Assert.Equal(PhaseKind.Build, last.Phase);
        Assert.Equal(PlanId, last.PlanId);
        Assert.Equal(3, last.WeekIndex);
        Assert.Equal(1, last.MesocycleIndex);
        Assert.Equal(1, last.MicrocycleIndex);
        Assert.Equal(4, last.DayIndex);
        Assert.Equal("tx", last.TemplateId);
        Assert.Equal(Start.AddDays(7 * last.WeekIndex + last.DayIndex), last.Date);
        // Sport: quello dell'istantanea se c'e', altrimenti quello del piano.
        Assert.All(entries, e => Assert.Equal(WorkoutSport.Run, e.Sport));
    }

    [Fact]
    public void Expand_MultisportPlanWithoutWorkoutSport_LeavesSportNull()
    {
        var plan = PlanDocument.Create(WorkoutSport.Multisport, [new Mesocycle(PhaseKind.Base, null, [new Microcycle(null, 5, false, [new PlannedDayWorkout(0, "tri")]), new Microcycle(null, 5, false, [])])]);

        Assert.Null(PlanExpansion.Expand(plan, Start, PlanId).Single().Sport);
    }

    [Fact]
    public void Expand_IsDeterministic_AndSkipsMalformedWorkouts()
    {
        var plan = PlanDocument.Create(WorkoutSport.Run,
            [new Mesocycle(PhaseKind.Base, null, [new Microcycle(null, 5, false, [new PlannedDayWorkout(7, "bad"), new PlannedDayWorkout(-1, "bad"), new PlannedDayWorkout(1, " "), new PlannedDayWorkout(3, "ok")]), new Microcycle(null, 5, false, [])])]);

        var entries = PlanExpansion.Expand(plan, Start, PlanId);

        Assert.Equal("ok", Assert.Single(entries).TemplateId);
        Assert.Equal(entries, PlanExpansion.Expand(plan, Start, PlanId));
        Assert.Empty(PlanExpansion.Expand(null!, Start, PlanId));
    }

    [Fact]
    public void Expand_NearTheEndOfTheCalendar_DropsUnrepresentableDates()
    {
        var entries = PlanExpansion.Expand(SamplePlan(), DateOnly.MaxValue.AddDays(-3), PlanId);

        Assert.All(entries, e => Assert.True(e.Date >= DateOnly.MaxValue.AddDays(-3)));
        Assert.True(entries.Count < 5);
    }

    [Fact]
    public void Reapply_WhenNothingChanged_IsIdempotent()
    {
        var plan = SamplePlan();
        var result = PlanExpansion.Reapply(plan, Start, Stored(plan), Start.AddDays(8), PlanId);

        Assert.Empty(result.ToAdd);
        Assert.Empty(result.ToRemove);
        Assert.Equal(0, result.Replaced);
        // Le voci passate sono preservate; le future identiche restano senza essere toccate.
        Assert.Equal(2, result.Preserved);
        Assert.Equal(3, result.Unchanged);
    }

    [Fact]
    public void Reapply_ReplacesOnlyFutureUnmatchedUnmodifiedPlanEntries_AndCountsExactly()
    {
        var today = Start.AddDays(8);
        var plan = SamplePlan(week3Template: "t4-nuovo");
        var existing = new List<ExistingEntry>
        {
            Existing("past", Start, "t1"),                                              // passata: preservata
            Existing("past-2", Start.AddDays(2), "t2", matched: true),                  // passata e abbinata: past
            Existing("matched", Start.AddDays(13), "t3", matched: true),                // futura abbinata: preservata
            Existing("modified", Start.AddDays(14), "t9", modified: true),              // futura modificata: preservata
            Existing("manual", Start.AddDays(15), "t9", origin: EntryOrigin.Manual),    // manuale: preservata
            Existing("stale", Start.AddDays(22), "t-sparito"),                          // futura plain, obsoleta: sostituita
            Existing("same", Start.AddDays(25), "tx"),                                  // futura plain, uguale al piano: invariata
        };

        var result = PlanExpansion.Reapply(plan, Start, existing, today, PlanId);

        Assert.Equal(["stale"], result.ToRemove.Select(e => e.EntryId).ToArray());
        Assert.Equal(1, result.Replaced);
        Assert.Equal(5, result.Preserved);
        Assert.Equal(1, result.Unchanged);
        var added = Assert.Single(result.ToAdd);
        Assert.Equal("t4-nuovo", added.TemplateId);
        Assert.Equal(Start.AddDays(22), added.Date);
        Assert.Equal(
            new[] { ("past", "past"), ("past-2", "past"), ("matched", "matched"), ("modified", "modified"), ("manual", "manual") },
            result.PreservedEntries.Select(p => (p.EntryId, p.Reason)).ToArray());
    }

    [Fact]
    public void Reapply_NeverAddsPastEntries_AndNeverRemovesThem()
    {
        var plan = SamplePlan();
        var result = PlanExpansion.Reapply(plan, Start, [], Start.AddDays(14), PlanId);

        Assert.All(result.ToAdd, e => Assert.True(e.Date >= Start.AddDays(14)));
        Assert.Equal(2, result.ToAdd.Count);
        Assert.Empty(result.ToRemove);
    }

    [Fact]
    public void Reapply_TodayIsStillReplaceable_YesterdayIsNot()
    {
        var plan = SamplePlan("t4-nuovo");
        var today = Start.AddDays(22);
        var existing = new[] { Existing("today", today, "vecchio"), Existing("yesterday", today.AddDays(-1), "vecchio") };

        var result = PlanExpansion.Reapply(plan, Start, existing, today, PlanId);

        Assert.Equal(["today"], result.ToRemove.Select(e => e.EntryId).ToArray());
        Assert.Equal("past", result.PreservedEntries.Single(p => p.EntryId == "yesterday").Reason);
    }

    [Fact]
    public void Reapply_PreservedPlanEntry_IsNotDuplicatedByANewOne()
    {
        var plan = SamplePlan();
        var result = PlanExpansion.Reapply(plan, Start, [Existing("m", Start.AddDays(22), "t4", matched: true)], Start.AddDays(8), PlanId);

        Assert.DoesNotContain(result.ToAdd, e => e.Date == Start.AddDays(22));
        Assert.Empty(result.ToRemove);
    }

    [Fact]
    public void Reapply_AppliedTwice_SecondRunIsEmpty()
    {
        var plan = SamplePlan("t4-nuovo");
        var today = Start.AddDays(8);
        var existing = Stored(SamplePlan());

        var first = PlanExpansion.Reapply(plan, Start, existing, today, PlanId);
        var removed = first.ToRemove.Select(e => e.EntryId).ToHashSet();
        var after = existing.Where(e => !removed.Contains(e.EntryId))
            .Concat(first.ToAdd.Select((e, i) => Existing("n" + i, e.Date, e.TemplateId)))
            .ToList();
        var second = PlanExpansion.Reapply(plan, Start, after, today, PlanId);

        Assert.NotEmpty(first.ToAdd);
        Assert.Empty(second.ToAdd);
        Assert.Empty(second.ToRemove);
        Assert.Equal(0, second.Replaced);
    }

    [Fact]
    public void Reapply_NullInputs_AreTreatedAsEmpty()
    {
        var result = PlanExpansion.Reapply(null!, Start, null!, Start, PlanId);

        Assert.Empty(result.ToAdd);
        Assert.Empty(result.ToRemove);
        Assert.Equal(0, result.Preserved);
    }
}
