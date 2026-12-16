using Metrica.Contracts;
using Metrica.TestInfrastructure;
using static Metrica.TrainingPlan.Tests.ActivityEvents;
using static Metrica.TrainingPlan.Tests.MatchApi;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Tracciato dell'abbinamento (REQ-029; AC-027 lato servizio; DEC-013, DEC-020): <c>GET /calendar/entries/{id}/match</c> dice quale regola ha dato
/// l'esito (con punteggio e tolleranze) e <c>GET /activities/{activityId}/match</c> dà l'abbinamento corrente e i candidati.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "MatchApi")]
public sealed class MatchExplanationTests(TimescaleFixture db)
{
    private static readonly DateOnly Day = ActivityEvents.Day;

    [Fact]
    public async Task AnEntryWithoutAMatch_IsNone_WithNoActivityNoAdherenceAndNoAnalyticsCall()
    {
        await using var analytics = MatchAnalytics.Full();
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);

        var reply = await rig.GetMatchAsync(user, entry);

        Assert.Equal(200, reply.Code);
        Assert.Equal(Etag(1), reply.ETag);
        var json = reply.Json;
        Assert.Equal("none", json.Str("state"));
        Assert.Equal(entry, json.GetProperty("entryId").GetGuid());
        Assert.Equal(JsonValueKindNull, json.GetProperty("activityId").ValueKind);
        Assert.Equal(JsonValueKindNull, json.GetProperty("dissolvedReason").ValueKind);
        Assert.Equal(JsonValueKindNull, json.GetProperty("notMatchableReason").ValueKind);
        Assert.Equal(JsonValueKindNull, json.GetProperty("adherence").ValueKind);
        var explanation = reply.Explanation();
        Assert.Equal("no-match", explanation.Str("rule"));
        Assert.Equal(JsonValueKindNull, explanation.GetProperty("score").ValueKind);
        Assert.Equal(0.3, explanation.GetProperty("durationTolerance").GetDouble(), 12);
        Assert.Equal(0.3, explanation.GetProperty("distanceTolerance").GetDouble(), 12);
        Assert.Equal(3, explanation.GetProperty("windowDays").GetInt32());
        Assert.Empty(analytics.Requests);
    }

    private const System.Text.Json.JsonValueKind JsonValueKindNull = System.Text.Json.JsonValueKind.Null;

    [Fact]
    public async Task AnAutomaticMatch_ExplainsTheRuleTheScoreTheTolerancesAndTheCriterion()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var activity = Guid.NewGuid();
        // 540 s contro 600 s pianificati: scarto 10% sulla durata; 1800 m contro 1800 m: scarto 0 sulla distanza (decide la distanza).
        await Apply.StoredAsync(db, user, Snapshot("auto", activity, moving: 540, distance: 1800), T0.AddSeconds(1));

        var reply = await rig.GetMatchAsync(user, entry);

        Assert.Equal(200, reply.Code);
        Assert.Equal("automatic", reply.Json.Str("state"));
        Assert.Equal(activity, reply.Json.GetProperty("activityId").GetGuid());
        var explanation = reply.Explanation();
        Assert.Equal("auto-same-day-tolerance", explanation.Str("rule"));
        Assert.Equal(1.0, explanation.GetProperty("score").GetDouble(), 9);
        Assert.Equal("distance", explanation.Str("criterion"));
        Assert.Equal(0.3, explanation.GetProperty("durationTolerance").GetDouble(), 12);
        Assert.Equal(0.3, explanation.GetProperty("distanceTolerance").GetDouble(), 12);
        Assert.Equal(0, explanation.GetProperty("windowDays").GetInt32());
    }

    [Fact]
    public async Task AManualMatch_IsTheChoiceOfTheAthlete_WithTheManualWindowAndNoScore()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var activity = await FarActivityAsync(db, user, "far", dayOffset: 2);
        await rig.PutMatchAsync(user, entry, Body(activity), Etag(1));

        var reply = await rig.GetMatchAsync(user, entry);

        Assert.Equal("manual", reply.Json.Str("state"));
        var explanation = reply.Explanation();
        Assert.Equal("athlete-choice", explanation.Str("rule"));
        Assert.Equal(JsonValueKindNull, explanation.GetProperty("score").ValueKind);
        Assert.Equal(JsonValueKindNull, explanation.GetProperty("criterion").ValueKind);
        Assert.Equal(3, explanation.GetProperty("windowDays").GetInt32());
    }

    [Fact]
    public async Task ADissolvedByTheAthlete_ReportsTheReasonAsTheRule_AndKeepsTheActivityButNoAdherence()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var activity = await FarActivityAsync(db, user, "a");
        var put = await rig.PutMatchAsync(user, entry, Body(activity), Etag(1));
        await rig.DeleteMatchAsync(user, entry, put.ETag);

        var reply = await rig.GetMatchAsync(user, entry);

        Assert.Equal("dissolved", reply.Json.Str("state"));
        Assert.Equal("athlete-dissolved", reply.Json.Str("dissolvedReason"));
        Assert.Equal("athlete-dissolved", reply.Explanation().Str("rule"));
        Assert.Equal(activity, reply.Json.GetProperty("activityId").GetGuid());
        Assert.Equal(JsonValueKindNull, reply.Json.GetProperty("adherence").ValueKind);
    }

    [Fact]
    public async Task ADissolvedByReplacement_IsVisibleOnlyOnceTheReplacingActivityIsGone_AsManualReplaced()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var a = await FarActivityAsync(db, user, "a");
        var b = await FarActivityAsync(db, user, "b");
        var first = await rig.PutMatchAsync(user, entry, Body(a), Etag(1));
        await rig.PutMatchAsync(user, entry, Body(b), first.ETag);
        Assert.Equal("manual", (await rig.GetMatchAsync(user, entry)).Json.Str("state"));   // con un abbinamento in vigore lo scioglimento non si mostra

        await Apply.RemovedAsync(db, user, "b", T0.AddSeconds(9));   // l'attivita' sostitutiva sparisce: la coppia decade senza memoria

        var reply = await rig.GetMatchAsync(user, entry);
        Assert.Equal("dissolved", reply.Json.Str("state"));
        Assert.Equal("manual-replaced", reply.Json.Str("dissolvedReason"));
        Assert.Equal("manual-replaced", reply.Explanation().Str("rule"));
        Assert.Equal(a, reply.Json.GetProperty("activityId").GetGuid());
    }

    [Fact]
    public async Task TheEntryThatLostItsActivityToAnotherEntry_ReportsActivityReassigned()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day, "Prima");
        var second = await EntrySeed.RunAsync(db, user, Day.AddDays(1), "Seconda");
        var activity = await PerfectActivityAsync(db, user, "ext");
        await rig.PutMatchAsync(user, second, Body(activity), Etag(1));

        var reply = await rig.GetMatchAsync(user, entry);

        Assert.Equal("dissolved", reply.Json.Str("state"));
        Assert.Equal("activity-reassigned", reply.Json.Str("dissolvedReason"));
        Assert.Equal("activity-reassigned", reply.Explanation().Str("rule"));
        Assert.Equal(activity, reply.Json.GetProperty("activityId").GetGuid());
    }

    [Fact]
    public async Task AnEntryMovedFarFromItsManualActivity_ReportsEntryMoved()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateEntryAsync(user, CalendarSamples.Run(D(Day)));
        var activity = await FarActivityAsync(db, user, "far");
        var put = await rig.PutMatchAsync(user, created.Id, Body(activity), created.ETag);
        Assert.Equal(200, put.Code);

        var moved = await rig.MoveAsync(user, created.Id, CalendarSamples.DayBody(D(Day.AddDays(10))), put.ETag);
        Assert.Equal(200, moved.Code);

        var reply = await rig.GetMatchAsync(user, created.Id);
        Assert.Equal("dissolved", reply.Json.Str("state"));
        Assert.Equal("entry-moved", reply.Json.Str("dissolvedReason"));
        Assert.Equal("entry-moved", reply.Explanation().Str("rule"));
        Assert.Equal(moved.ETag, reply.ETag);
    }

    [Fact]
    public async Task AMultisportEntry_IsNotMatchable_WithTheReason()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.MultisportAsync(db, user, Day);

        var reply = await rig.GetMatchAsync(user, entry);

        Assert.Equal(200, reply.Code);
        Assert.Equal("notMatchable", reply.Json.Str("state"));
        Assert.Equal("multisport", reply.Json.Str("notMatchableReason"));
        Assert.Equal("multisport", reply.Explanation().Str("rule"));
        Assert.Equal(JsonValueKindNull, reply.Json.GetProperty("adherence").ValueKind);
    }

    [Fact]
    public async Task TheETag_IsTheEntryVersion_AndAnUnknownOrForeignEntryIsTheSame404()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        await PerfectActivityAsync(db, user, "auto");

        var reply = await rig.GetMatchAsync(user, entry);

        Assert.Equal(Etag(await MatchData.VersionAsync(db, entry)), reply.ETag);
        Assert.Equal(reply.ETag, (await rig.GetEntryAsync(user, entry)).ETag);
        var foreign = await rig.GetMatchAsync(Guid.NewGuid(), entry);
        var unknown = await rig.GetMatchAsync(Guid.NewGuid(), Guid.NewGuid());
        Assert.Equal((404, "entry-not-found"), (foreign.Code, foreign.ProblemCode));
        Assert.Equal(unknown.Stable, foreign.Stable);
    }

    // ---------- GET /activities/{activityId}/match ----------

    [Fact]
    public async Task ActivityMatch_ListsTheSameSportCandidatesWithin3Days_NotMultisportNorOtherSports_WithTheCurrentOneFlagged()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var activity = Guid.NewGuid();
        await Apply.StoredAsync(db, user, Snapshot("ext", activity, moving: 3000, distance: 9000), T0.AddSeconds(1));
        var same = await EntrySeed.RunAsync(db, user, Day, "Stesso giorno");
        var plus3 = await EntrySeed.RunAsync(db, user, Day.AddDays(3), "Piu 3");
        var minus3 = await EntrySeed.RunAsync(db, user, Day.AddDays(-3), "Meno 3");
        await EntrySeed.RunAsync(db, user, Day.AddDays(4), "Piu 4");
        await EntrySeed.RunAsync(db, user, Day.AddDays(-4), "Meno 4");
        await EntrySeed.RideAsync(db, user, Day, "Bici");
        await EntrySeed.MultisportAsync(db, user, Day, "Triathlon");
        await rig.PutMatchAsync(user, plus3, Body(activity), Etag(1));

        var reply = await rig.GetActivityMatchAsync(user, activity);

        Assert.Equal(200, reply.Code);
        Assert.Equal(activity, reply.Json.GetProperty("activityId").GetGuid());
        Assert.Equal("run", reply.Json.Str("sport"));
        var match = reply.Json.GetProperty("match");
        Assert.Equal((plus3, "manual", 2), (match.GetProperty("entryId").GetGuid(), match.Str("state"), match.GetProperty("version").GetInt32()));
        var candidates = reply.Json.GetProperty("candidates").EnumerateArray().ToList();
        Assert.Equal(
            [minus3, same, plus3],
            candidates.Select(c => c.GetProperty("entryId").GetGuid()));   // nessun punteggio: per giorno, poi id
        Assert.Equal([false, false, true], candidates.Select(c => c.GetProperty("isCurrent").GetBoolean()));
        Assert.Equal(["none", "none", "manual"], candidates.Select(c => c.Str("matchState")));
        Assert.All(candidates, c => Assert.Equal("run", c.Str("sport")));
        Assert.Equal(["Meno 3", "Stesso giorno", "Piu 3"], candidates.Select(c => c.Str("title")));
        Assert.Equal([1, 1, 2], candidates.Select(c => c.GetProperty("version").GetInt32()));
    }

    [Fact]
    public async Task ActivityMatch_OrdersCandidatesByScoreDescending_ThenDayThenId_Deterministically()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var activity = Guid.NewGuid();
        // 690 s e 1800 m: contro la voce minima scarto 15% (durata) e 0 (distanza): punteggio 1; la voce da 3600 s e' fuori tolleranza.
        await Apply.StoredAsync(db, user, Snapshot("ext", activity, moving: 690, distance: 1800), T0.AddSeconds(1));
        await CalendarSql.SeedEntryAsync(db, user, Day, "Lontana", "run", Run3600, Guid.Parse("00000000-0000-4000-8000-" + Guid.NewGuid().ToString("N")[..12]));
        await CalendarSql.SeedEntryAsync(db, user, Day.AddDays(1), "Vicina", "run", TemplateSamples.MinimalDocument, Guid.Parse("00000000-0000-4000-8000-" + Guid.NewGuid().ToString("N")[..12]));
        await CalendarSql.SeedEntryAsync(db, user, Day, "Perfetta B", "run", TemplateSamples.MinimalDocument, Guid.Parse("ffffffff-0000-4000-8000-" + Guid.NewGuid().ToString("N")[..12]));
        await CalendarSql.SeedEntryAsync(db, user, Day, "Perfetta A", "run", TemplateSamples.MinimalDocument, Guid.Parse("11111111-0000-4000-8000-000000000001"));

        var first = await rig.GetActivityMatchAsync(user, activity);
        var second = await rig.GetActivityMatchAsync(user, activity);

        var titles = first.Json.GetProperty("candidates").EnumerateArray().Select(c => c.Str("title")).ToList();
        // Il punteggio esiste solo per le voci dello stesso giorno nella tolleranza; le altre seguono, per giorno e id.
        Assert.Equal(["Perfetta A", "Perfetta B", "Lontana", "Vicina"], titles);
        var scores = first.Json.GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("score")).ToList();
        Assert.Equal(1.0, scores[0].GetDouble(), 9);
        Assert.Equal(1.0, scores[1].GetDouble(), 9);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, scores[2].ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, scores[3].ValueKind);
        Assert.Equal(first.Stable, second.Stable);
    }

    private const string Run3600 = """{"schemaVersion":1,"sport":"run","nodes":[{"type":"step","kind":"work","duration":{"kind":"time","value":3600},"absolute":{"unit":"m/s","min":3.0,"max":3.0}}]}""";

    [Fact]
    public async Task ActivityMatch_CapsTheCandidatesAt50_AndWithNoMatchTheMatchIsNull()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var activity = await FarActivityAsync(db, user, "ext");
        for (var i = 0; i < 60; i++)
        {
            await EntrySeed.RunAsync(db, user, Day.AddDays(i % 4), $"Voce {i}");
        }

        var reply = await rig.GetActivityMatchAsync(user, activity);

        Assert.Equal(200, reply.Code);
        Assert.Equal(50, reply.Json.GetProperty("candidates").GetArrayLength());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, reply.Json.GetProperty("match").ValueKind);
    }

    [Fact]
    public async Task ActivityMatch_OfAnActivityOfAnotherSportOrWithNoEntries_HasNoCandidates_AndATombstonedOneIs404()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        await EntrySeed.RunAsync(db, user, Day);
        var other = await FarActivityAsync(db, user, "other", sport: Sport.Other);
        var ride = await FarActivityAsync(db, user, "ride", sport: Sport.Ride);
        var gone = await FarActivityAsync(db, user, "gone");
        await Apply.RemovedAsync(db, user, "gone", T0.AddSeconds(9));

        Assert.Empty((await rig.GetActivityMatchAsync(user, other)).Json.GetProperty("candidates").EnumerateArray());
        Assert.Empty((await rig.GetActivityMatchAsync(user, ride)).Json.GetProperty("candidates").EnumerateArray());
        var removed = await rig.GetActivityMatchAsync(user, gone);
        Assert.Equal((404, "activity-not-found"), (removed.Code, removed.ProblemCode));
    }

    [Fact]
    public async Task ActivityMatch_ExposesNoMoreThanTheEntryAlreadyDoes_AndNoInternalIds()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        await EntrySeed.RunAsync(db, user, Day);
        var activity = await FarActivityAsync(db, user, "ext");
        var fact = (await MatchData.FactsAsync(db, user)).Single();

        var reply = await rig.GetActivityMatchAsync(user, activity);

        Assert.DoesNotContain(fact.Id.ToString(), reply.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ext", reply.Json.GetProperty("candidates").GetRawText(), StringComparison.Ordinal);
        var candidate = reply.Json.GetProperty("candidates").EnumerateArray().Single();
        Assert.Equal(
            ["day", "entryId", "isCurrent", "matchState", "score", "sport", "title", "version"],
            candidate.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    }
}
