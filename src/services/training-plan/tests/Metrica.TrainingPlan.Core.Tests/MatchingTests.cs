namespace Metrica.TrainingPlan.Core.Tests;

/// <summary>Matching tra allenamenti pianificati e attivita' svolte (REQ-023..REQ-029, DEC-013, DEC-020): regole, soluzione uno-a-uno e transizioni.</summary>
public sealed class MatchingTests
{
    private static readonly DateOnly D = new(2030, 1, 10);

    private static PlannedWorkoutFacts W(string id, DateOnly? day = null, WorkoutSport sport = WorkoutSport.Run, double? seconds = 3600, double? meters = null) =>
        new(id, day ?? D, sport, seconds, meters);

    private static ActivityFacts A(string id, DateOnly? day = null, int minute = 0, ActivitySport sport = ActivitySport.Run, double? seconds = 3600, double? meters = null)
    {
        var d = day ?? D;
        var start = new DateTimeOffset(d.Year, d.Month, d.Day, 7, 0, 0, TimeSpan.Zero).AddMinutes(minute);
        return new ActivityFacts(id, d, start, sport, seconds, meters);
    }

    private static ExistingMatch Auto(string w, string a) => new(w, a, MatchState.Automatic, null);

    private static ExistingMatch Manual(string w, string a) => new(w, a, MatchState.Manual, null);

    private static ExistingMatch Dissolved(string w, string a, string reason = MatchReasons.AthleteDissolved) => new(w, a, MatchState.Dissolved, reason);

    private static string[] Pairs(MatchSolution s) => [.. s.Matches.Select(m => m.WorkoutId + ">" + m.ActivityId)];

    private static string[] Pairs(IEnumerable<ExistingMatch> matches, MatchState state) =>
        [.. matches.Where(m => m.State == state).Select(m => m.WorkoutId + ">" + m.ActivityId).Order(StringComparer.Ordinal)];

    private static IEnumerable<T[]> Permutations<T>(IReadOnlyList<T> items)
    {
        if (items.Count <= 1)
        {
            yield return [.. items];
            yield break;
        }

        for (var i = 0; i < items.Count; i++)
        {
            var rest = items.Where((_, index) => index != i).ToList();
            foreach (var tail in Permutations(rest))
            {
                yield return [items[i], .. tail];
            }
        }
    }

    // --- regole ---

    [Fact]
    public void Rules_AreInOnePlace()
    {
        Assert.Equal(0.30, MatchingRules.Tolerance);
        Assert.Equal(3, MatchingRules.ManualDayWindow);
    }

    [Fact]
    public void Ac013_AutomaticMatch_SameSportSameDayCompatibleDuration()
    {
        var result = Matcher.Solve([W("w1", seconds: 3600)], [A("a1", seconds: 3500)], []);

        var match = Assert.Single(result.Matches);
        Assert.Equal(("w1", "a1"), (match.WorkoutId, match.ActivityId));
        Assert.Empty(result.NotMatchable);
    }

    [Fact]
    public void ToleranceBoundary_ExactlyThirtyPercent_IsCandidate_AndJustOverIsNot()
    {
        var inside = Matcher.Solve([W("w", seconds: 1000)], [A("a", seconds: 1300)], []);
        var insideLow = Matcher.Solve([W("w", seconds: 1000)], [A("a", seconds: 700)], []);
        var outside = Matcher.Solve([W("w", seconds: 1000)], [A("a", seconds: 1300.01)], []);

        Assert.Single(inside.Matches);
        Assert.Single(insideLow.Matches);
        Assert.Empty(outside.Matches);
        Assert.Equal(0.7, inside.Matches[0].Explanation.Score, 12);
    }

    [Fact]
    public void OnlyDistancePlanned_MatchesOnDistance()
    {
        var result = Matcher.Solve([W("w", seconds: null, meters: 10000)], [A("a", seconds: 99999, meters: 9500)], []);

        var match = Assert.Single(result.Matches);
        Assert.Equal(MatchCriterion.Distance, match.Explanation.Criterion);
        Assert.Equal(0.95, match.Explanation.Score, 12);
    }

    [Fact]
    public void OnlyDurationPlanned_MatchesOnDuration_AndIgnoresActivityDistance()
    {
        var result = Matcher.Solve([W("w", seconds: 3600, meters: null)], [A("a", seconds: 3600, meters: 1)], []);

        var match = Assert.Single(result.Matches);
        Assert.Equal(MatchCriterion.Duration, match.Explanation.Criterion);
        Assert.Equal(1.0, match.Explanation.Score, 12);
    }

    [Fact]
    public void ActivityWithoutTheCommonCriterion_IsNotCandidate()
    {
        var onlyDistancePlanned = Matcher.Solve([W("w", seconds: null, meters: 10000)], [A("a", seconds: 3600, meters: null)], []);
        var onlyDurationPlanned = Matcher.Solve([W("w", seconds: 3600, meters: null)], [A("a", seconds: null, meters: 10000)], []);

        Assert.Empty(onlyDistancePlanned.Matches);
        Assert.Empty(onlyDurationPlanned.Matches);
    }

    [Fact]
    public void BothCriteria_UsesTheSmallerGap_EvenIfTheOtherIsOutOfTolerance()
    {
        var result = Matcher.Solve([W("w", seconds: 3600, meters: 10000)], [A("a", seconds: 7200, meters: 10500)], []);

        var match = Assert.Single(result.Matches);
        Assert.Equal(MatchCriterion.Distance, match.Explanation.Criterion);
        Assert.Equal(0.95, match.Explanation.Score, 12);
    }

    [Fact]
    public void DifferentSportOrDay_IsNotCandidate_AndOtherNeverMatches()
    {
        var w = W("w");

        Assert.Empty(Matcher.Solve([w], [A("a", sport: ActivitySport.Ride)], []).Matches);
        Assert.Empty(Matcher.Solve([w], [A("a", day: D.AddDays(1))], []).Matches);
        Assert.Empty(Matcher.Solve([w], [A("a", sport: ActivitySport.Other)], []).Matches);
    }

    [Fact]
    public void Multisport_IsNotMatchable()
    {
        var result = Matcher.Solve([W("w", sport: WorkoutSport.Multisport)], [A("a")], []);

        Assert.Empty(result.Matches);
        var nm = Assert.Single(result.NotMatchable);
        Assert.Equal(("w", MatchReasons.Multisport), (nm.WorkoutId, nm.Reason));
        Assert.Equal("multisport", nm.Reason);
    }

    [Fact]
    public void WorkoutWithoutPlannedValues_IsNotAutoMatchable_ButIsManualCandidate()
    {
        var w = W("w", seconds: null, meters: null);
        var a = A("a", day: D.AddDays(1));

        var result = Matcher.Solve([w], [A("a")], []);

        var nm = Assert.Single(result.NotMatchable);
        Assert.Equal("no-planned-values", nm.Reason);
        Assert.Empty(result.Matches);
        Assert.True(MatchingRules.IsManualCandidate(w, a));
    }

    [Fact]
    public void ManualCandidate_SameSport_NeverMultisport_WithinThreeUtcDays()
    {
        var w = W("w");

        Assert.True(MatchingRules.IsManualCandidate(w, A("a", day: D.AddDays(3))));
        Assert.True(MatchingRules.IsManualCandidate(w, A("a", day: D.AddDays(-3))));
        Assert.False(MatchingRules.IsManualCandidate(w, A("a", day: D.AddDays(4))));
        Assert.False(MatchingRules.IsManualCandidate(w, A("a", day: D.AddDays(-4))));
        Assert.False(MatchingRules.IsManualCandidate(w, A("a", sport: ActivitySport.Swim)));
        Assert.False(MatchingRules.IsManualCandidate(w, A("a", sport: ActivitySport.Other)));
        Assert.False(MatchingRules.IsManualCandidate(W("m", sport: WorkoutSport.Multisport), A("a")));
    }

    // --- soluzione uno-a-uno ---

    [Fact]
    public void Ac014_TwoActivities_CompatibleOneWins_InAnyInputOrder()
    {
        var workouts = new[] { W("w1", seconds: 3600) };
        var activities = new[] { A("short", seconds: 900), A("ok", minute: 5, seconds: 3500) };

        foreach (var ordered in Permutations(activities))
        {
            var result = Matcher.Solve(workouts, ordered, []);

            Assert.Equal(["w1>ok"], Pairs(result));
        }
    }

    [Fact]
    public void Solve_IsIndependentOfInputOrder_ForUpToFourByFour()
    {
        // Punteggi misti, un attributo incrociato e una parita' esatta tra due attivita'.
        var workouts = new[]
        {
            W("w1", seconds: 3600),
            W("w2", seconds: 3000),
            W("w3", day: D.AddDays(1), seconds: 5400),
            W("w4", seconds: null, meters: 8000),
        };
        var activities = new[]
        {
            A("a1", seconds: 3400, meters: 8100),
            A("a2", minute: 10, seconds: 3400),
            A("a3", day: D.AddDays(1), seconds: 5000),
            A("a4", minute: 20, seconds: 2800, meters: 7000),
        };
        var expected = Pairs(Matcher.Solve(workouts, activities, []));
        Assert.NotEmpty(expected);

        var count = 0;
        foreach (var ws in Permutations(workouts))
        {
            foreach (var acts in Permutations(activities))
            {
                Assert.Equal(expected, Pairs(Matcher.Solve(ws, acts, [])));
                count++;
            }
        }

        Assert.Equal(576, count);
    }

    [Fact]
    public void Solve_IsOneToOne()
    {
        var result = Matcher.Solve([W("w1"), W("w2")], [A("a1")], []);

        Assert.Single(result.Matches);
        Assert.Equal(result.Matches.Select(m => m.ActivityId).Distinct().Count(), result.Matches.Count);
    }

    [Fact]
    public void CrossingScores_GreedyByDescendingScore_IsDeterministic()
    {
        // w1 (3600): a1 3600 score 1,0; a2 4320 score 0,8.  w2 (3000): a1 3600 score 0,8; a2 4320 score ~0,56 -> fuori tolleranza (0,44).
        // Il punteggio migliore (w1,a1) e' assegnato per primo; w2 resta senza candidati residui.
        var workouts = new[] { W("w1", seconds: 3600), W("w2", seconds: 3000) };
        var activities = new[] { A("a1", seconds: 3600), A("a2", minute: 5, seconds: 4320) };

        foreach (var ws in Permutations(workouts))
        {
            foreach (var acts in Permutations(activities))
            {
                Assert.Equal(["w1>a1"], Pairs(Matcher.Solve(ws, acts, [])));
            }
        }
    }

    [Fact]
    public void CrossingScores_BothAssigned_WhenEachWorkoutHasItsBest()
    {
        var workouts = new[] { W("w1", seconds: 3600), W("w2", seconds: 1800) };
        var activities = new[] { A("a1", seconds: 3500), A("a2", minute: 5, seconds: 1900) };

        foreach (var ws in Permutations(workouts))
        {
            foreach (var acts in Permutations(activities))
            {
                Assert.Equal(["w1>a1", "w2>a2"], [.. Pairs(Matcher.Solve(ws, acts, [])).Order(StringComparer.Ordinal)]);
            }
        }
    }

    [Fact]
    public void Ties_AreBrokenByWorkoutDay_WorkoutId_ActivityStart_ThenActivityId()
    {
        // Una sola attivita' e due allenamenti con lo stesso punteggio: vince il giorno piu' presto, poi l'id.
        var early = W("wb", day: D);
        var sameDayLowId = W("wa", day: D);
        var result = Matcher.Solve([early, sameDayLowId], [A("a1")], []);
        Assert.Equal(["wa>a1"], Pairs(result));

        // Un solo allenamento e due attivita' identiche: vince l'inizio piu' presto, a parita' l'id.
        var byStart = Matcher.Solve([W("w")], [A("z", minute: 0), A("a", minute: 30)], []);
        Assert.Equal(["w>z"], Pairs(byStart));

        var sameStart = new[] { A("b", minute: 5), A("a", minute: 5) };
        foreach (var acts in Permutations(sameStart))
        {
            Assert.Equal(["w>a"], Pairs(Matcher.Solve([W("w")], acts, [])));
        }
    }

    [Fact]
    public void Solve_NeverTouchesManualMatches_AndExcludesTheirWorkoutAndActivity()
    {
        var workouts = new[] { W("w1"), W("w2") };
        var activities = new[] { A("a1"), A("a2", minute: 5) };

        var result = Matcher.Solve(workouts, activities, [Manual("w1", "a2")]);

        // w1 e a2 sono occupati dal manuale: w2 prende a1.
        Assert.Equal(["w2>a1"], Pairs(result));
    }

    [Fact]
    public void Solve_NeverProposesADissolvedPairAgain_ButOtherPairsStayAvailable()
    {
        var workouts = new[] { W("w1") };
        var activities = new[] { A("a1"), A("a2", minute: 5) };

        var result = Matcher.Solve(workouts, activities, [Dissolved("w1", "a1")]);

        Assert.Equal(["w1>a2"], Pairs(result));
        Assert.Empty(Matcher.Solve([W("w1")], [A("a1")], [Dissolved("w1", "a1")]).Matches);
    }

    [Fact]
    public void Solve_IgnoresExistingAutomaticMatches_RecomputingThem()
    {
        var result = Matcher.Solve([W("w1")], [A("a1")], [Auto("w1", "gone")]);

        Assert.Equal(["w1>a1"], Pairs(result));
    }

    [Fact]
    public void Explanation_ReportsRuleScoreToleranceCriterionAndValues()
    {
        var result = Matcher.Solve([W("w", seconds: 3600, meters: 10000)], [A("a", seconds: 3240, meters: 10500)], []);

        var e = Assert.Single(result.Matches).Explanation;
        Assert.Equal(MatchingRules.AutomaticRuleId, e.RuleId);
        Assert.Equal(0.3, e.Tolerance);
        Assert.Equal(MatchCriterion.Distance, e.Criterion);   // scarto 0,05 sulla distanza contro 0,10 sulla durata
        Assert.Equal(10000, e.PlannedValue);
        Assert.Equal(10500, e.ActualValue);
        Assert.Equal(0.05, e.RelativeGap, 12);
        Assert.Equal(0.95, e.Score, 12);
    }

    // --- transizioni ---

    [Fact]
    public void Confirm_TurnsAutomaticIntoManual()
    {
        var t = MatchTransitions.Confirm([Auto("w1", "a1")], "w1", "a1");

        Assert.Equal(["w1>a1"], Pairs(t.Matches, MatchState.Manual));
        var change = Assert.Single(t.Changes);
        Assert.Equal(MatchChangeKind.Confirmed, change.Kind);
    }

    [Fact]
    public void Confirm_WithoutAnAutomaticPair_ChangesNothing()
    {
        var existing = new[] { Manual("w1", "a1"), Dissolved("w2", "a2") };

        Assert.Empty(MatchTransitions.Confirm(existing, "w1", "a1").Changes);
        Assert.Empty(MatchTransitions.Confirm(existing, "w2", "a2").Changes);
        Assert.Equal(2, MatchTransitions.Confirm(existing, "w3", "a3").Matches.Count);
    }

    [Fact]
    public void ManualReplace_DissolvesThePreviousPairOfTheWorkout()
    {
        var t = MatchTransitions.ManualReplace([Auto("w1", "a1")], W("w1"), A("a2", day: D.AddDays(2)));

        Assert.Equal(["w1>a2"], Pairs(t.Matches, MatchState.Manual));
        Assert.Equal(["w1>a1"], Pairs(t.Matches, MatchState.Dissolved));
        Assert.Equal(MatchReasons.ManualReplaced, t.Matches.Single(m => m.State == MatchState.Dissolved).DissolvedReason);
    }

    [Fact]
    public void ManualReplace_WithActivityAlreadyMatchedElsewhere_DissolvesThatOtherPair()
    {
        var t = MatchTransitions.ManualReplace([Auto("w1", "a1"), Manual("w2", "a2")], W("w1"), A("a2"));

        Assert.Equal(["w1>a2"], Pairs(t.Matches, MatchState.Manual));
        Assert.Equal(["w1>a1", "w2>a2"], Pairs(t.Matches, MatchState.Dissolved));
        Assert.Equal(MatchReasons.ManualReplaced, t.Matches.Single(m => m.WorkoutId == "w1" && m.State == MatchState.Dissolved).DissolvedReason);
        Assert.Equal(MatchReasons.ActivityReassigned, t.Matches.Single(m => m.WorkoutId == "w2").DissolvedReason);
        Assert.Equal(3, t.Changes.Count);
    }

    [Fact]
    public void ManualReplace_OnTheSamePairAlreadyManual_ChangesNothing()
    {
        var t = MatchTransitions.ManualReplace([Manual("w1", "a1")], W("w1"), A("a1"));

        Assert.Empty(t.Changes);
        Assert.Equal(["w1>a1"], Pairs(t.Matches, MatchState.Manual));
    }

    [Fact]
    public void ManualReplace_OnADissolvedPair_ReactivatesItAsManual()
    {
        var t = MatchTransitions.ManualReplace([Dissolved("w1", "a1")], W("w1"), A("a1"));

        Assert.Equal(["w1>a1"], Pairs(t.Matches, MatchState.Manual));
        Assert.Empty(Pairs(t.Matches, MatchState.Dissolved));
    }

    [Fact]
    public void ManualReplace_RejectsNonCandidates()
    {
        Assert.Throws<InvalidOperationException>(() => MatchTransitions.ManualReplace([], W("w1"), A("a1", day: D.AddDays(4))));
        Assert.Throws<InvalidOperationException>(() => MatchTransitions.ManualReplace([], W("w1"), A("a1", sport: ActivitySport.Ride)));
        Assert.Throws<InvalidOperationException>(() => MatchTransitions.ManualReplace([], W("w1", sport: WorkoutSport.Multisport), A("a1")));
    }

    [Fact]
    public void Ac015_ManualSurvivesUpdate_AndDissolvedIsNotProposedAgain()
    {
        var workouts = new[] { W("w1") };
        var activities = new[] { A("a1"), A("a2", minute: 5) };

        var afterReplace = MatchTransitions.ManualReplace([Auto("w1", "a1")], workouts[0], activities[1]);
        var afterUpdate = MatchTransitions.ActivityUpdated("a2", workouts, activities, afterReplace.Matches);
        Assert.Equal(["w1>a2"], Pairs(afterUpdate.Matches, MatchState.Manual));

        var afterDissolve = MatchTransitions.Dissolve(afterUpdate.Matches, "w1", "a2");
        var recomputed = MatchTransitions.Reevaluate(workouts, activities, afterDissolve.Matches);

        // a1 era stata sciolta dalla sostituzione, a2 dallo scioglimento: nessuna coppia riproposta.
        Assert.Empty(Pairs(recomputed.Matches, MatchState.Automatic));
        Assert.Empty(Pairs(recomputed.Matches, MatchState.Manual));
        Assert.Equal(["w1>a1", "w1>a2"], Pairs(recomputed.Matches, MatchState.Dissolved));
    }

    [Fact]
    public void Dissolve_MarksThePairWithReason_AndIsIdempotent()
    {
        var t = MatchTransitions.Dissolve([Manual("w1", "a1")], "w1", "a1");

        var dissolved = Assert.Single(t.Matches);
        Assert.Equal((MatchState.Dissolved, MatchReasons.AthleteDissolved), (dissolved.State, dissolved.DissolvedReason));
        Assert.Empty(MatchTransitions.Dissolve(t.Matches, "w1", "a1").Changes);
    }

    [Theory]
    [InlineData(MatchState.Automatic)]
    [InlineData(MatchState.Manual)]
    public void Ac016_ActivityRemoved_DropsThePair_EvenManual_AndWorkoutCanGetAnotherCandidate(MatchState state)
    {
        var workouts = new[] { W("w1") };
        var activities = new[] { A("a2", minute: 5) };
        var existing = new[] { new ExistingMatch("w1", "a1", state, null) };

        var removed = MatchTransitions.ActivityRemoved(existing, "a1");

        Assert.Empty(removed.Matches);
        var change = Assert.Single(removed.Changes);
        Assert.Equal((MatchChangeKind.Removed, MatchReasons.ActivityRemoved), (change.Kind, change.Reason));

        var next = MatchTransitions.Reevaluate(workouts, activities, removed.Matches);
        Assert.Equal(["w1>a2"], Pairs(next.Matches, MatchState.Automatic));
    }

    [Fact]
    public void ActivityRemoved_KeepsDissolvedRecords()
    {
        var removed = MatchTransitions.ActivityRemoved([Dissolved("w1", "a1")], "a1");

        Assert.Equal(["w1>a1"], Pairs(removed.Matches, MatchState.Dissolved));
        Assert.Empty(removed.Changes);
    }

    [Fact]
    public void ActivityUpdated_ReevaluatesAutomatic_AndKeepsManual()
    {
        var workouts = new[] { W("w1", seconds: 3600), W("w2", day: D.AddDays(1), seconds: 3600) };
        var updated = A("a1", seconds: 1000);   // ora fuori tolleranza per w1
        var other = A("a2", day: D.AddDays(1), seconds: 3600);

        var t = MatchTransitions.ActivityUpdated("a1", workouts, [updated, other], [Auto("w1", "a1"), Manual("w2", "a2")]);

        Assert.Empty(Pairs(t.Matches, MatchState.Automatic));
        Assert.Equal(["w2>a2"], Pairs(t.Matches, MatchState.Manual));
        Assert.Contains(t.Changes, c => c.Kind == MatchChangeKind.Removed && c.WorkoutId == "w1" && c.Reason == MatchReasons.Reevaluated);
    }

    [Fact]
    public void ActivityUpdated_WithAnActivityThatIsNoLongerKnown_BehavesAsRemoval()
    {
        var t = MatchTransitions.ActivityUpdated("a1", [W("w1")], [], [Manual("w1", "a1")]);

        Assert.Empty(t.Matches);
    }

    [Fact]
    public void Reevaluate_CreatesNewAutomaticMatches_WithExplanation()
    {
        var t = MatchTransitions.Reevaluate([W("w1")], [A("a1")], []);

        Assert.Equal(["w1>a1"], Pairs(t.Matches, MatchState.Automatic));
        var change = Assert.Single(t.Changes);
        Assert.Equal(MatchChangeKind.Created, change.Kind);
        Assert.NotNull(change.Explanation);
    }

    [Fact]
    public void Reevaluate_ResultIsIndependentOfInputOrder_AndOfAnExistingAutomaticOrder()
    {
        var workouts = new[] { W("w1", seconds: 3600), W("w2", seconds: 1800), W("w3", seconds: 3000) };
        var activities = new[] { A("a1", seconds: 3500), A("a2", minute: 5, seconds: 1900), A("a3", minute: 9, seconds: 2900) };
        var expected = MatchTransitions.Reevaluate(workouts, activities, []).Matches;

        foreach (var ws in Permutations(workouts))
        {
            foreach (var acts in Permutations(activities))
            {
                Assert.Equal(expected, MatchTransitions.Reevaluate(ws, acts, []).Matches);
            }
        }
    }

    [Fact]
    public void OnEntryChanged_ManualWithinThreeDaysOfNewDay_Survives()
    {
        var moved = W("w1", day: D.AddDays(3));

        var t = MatchTransitions.OnEntryChanged("w1", [moved], [A("a1")], [Manual("w1", "a1")]);

        Assert.Equal(["w1>a1"], Pairs(t.Matches, MatchState.Manual));
        Assert.Empty(t.Changes);
    }

    [Fact]
    public void OnEntryChanged_MovedBeyondThreeDays_DissolvesManualWithEntryMoved()
    {
        var moved = W("w1", day: D.AddDays(4));

        var t = MatchTransitions.OnEntryChanged("w1", [moved], [A("a1")], [Manual("w1", "a1")]);

        var m = Assert.Single(t.Matches);
        Assert.Equal((MatchState.Dissolved, "entry-moved"), (m.State, m.DissolvedReason));
        Assert.Equal(MatchReasons.EntryMoved, m.DissolvedReason);
        Assert.Contains(t.Changes, c => c.Kind == MatchChangeKind.Dissolved && c.Reason == MatchReasons.EntryMoved);
    }

    [Fact]
    public void OnEntryChanged_MovedBackwardsBeyondThreeDays_AlsoDissolves()
    {
        var t = MatchTransitions.OnEntryChanged("w1", [W("w1", day: D.AddDays(-4))], [A("a1")], [Manual("w1", "a1")]);

        Assert.Equal(MatchReasons.EntryMoved, Assert.Single(t.Matches).DissolvedReason);
    }

    [Theory]
    [InlineData(WorkoutSport.Ride)]
    [InlineData(WorkoutSport.Multisport)]
    public void OnEntryChanged_SportChanged_DissolvesManualWithSportChanged(WorkoutSport newSport)
    {
        var t = MatchTransitions.OnEntryChanged("w1", [W("w1", sport: newSport)], [A("a1")], [Manual("w1", "a1")]);

        var m = Assert.Single(t.Matches);
        Assert.Equal((MatchState.Dissolved, MatchReasons.SportChanged), (m.State, m.DissolvedReason));
    }

    [Fact]
    public void OnEntryChanged_AutomaticIsReevaluated_AndCanMoveToTheNewDayActivity()
    {
        var moved = W("w1", day: D.AddDays(1));
        var activities = new[] { A("a1"), A("a2", day: D.AddDays(1), minute: 5) };

        var t = MatchTransitions.OnEntryChanged("w1", [moved], activities, [Auto("w1", "a1")]);

        Assert.Equal(["w1>a2"], Pairs(t.Matches, MatchState.Automatic));
        Assert.Contains(t.Changes, c => c.Kind == MatchChangeKind.Removed && c.ActivityId == "a1");
        Assert.Contains(t.Changes, c => c.Kind == MatchChangeKind.Created && c.ActivityId == "a2");
        Assert.Empty(Pairs(t.Matches, MatchState.Dissolved));   // l'automatico rivalutato non diventa "sciolto"
    }

    [Fact]
    public void OnEntryChanged_DoesNotTouchOtherWorkoutsManualMatches()
    {
        var t = MatchTransitions.OnEntryChanged("w1", [W("w1", day: D.AddDays(9)), W("w2")], [A("a2")], [Manual("w2", "a2")]);

        Assert.Equal(["w2>a2"], Pairs(t.Matches, MatchState.Manual));
    }
}
