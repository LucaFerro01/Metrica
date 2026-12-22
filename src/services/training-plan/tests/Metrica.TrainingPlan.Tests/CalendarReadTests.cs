using System.Diagnostics;
using System.Text.Json;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Lettura del calendario (REQ-011, REQ-044; AC-005, AC-007): intervallo di date, ordine deterministico, stato di ogni voce, abbinamento letto da
/// <c>matches</c> e <c>activity_facts</c>, carico pianificato per voce, giorno e settimana (lunedi'-domenica UTC) con le soglie di analytics e il
/// ripiego dichiarato, e il dettaglio di una voce con i dati risolti.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Calendar")]
public sealed class CalendarReadTests(TimescaleFixture db)
{
    private const double Tolerance = 1e-9;

    // "Oggi" nel rig e' martedi' 2026-09-15: la settimana lunedi'-domenica va dal 14 al 20.
    private const string Monday = "2026-09-14";
    private const string Tuesday = "2026-09-15";
    private const string Wednesday = "2026-09-16";
    private const string Sunday = "2026-09-20";
    private const string NextMonday = "2026-09-21";

    private static readonly DateOnly TodayDay = CalendarSamples.Today;

    private static string Day(int offsetFromToday) => CalendarSamples.D(TodayDay.AddDays(offsetFromToday));

    // ---------- intervallo, ordine, validazione dei parametri (AC-007) ----------

    [Fact]
    public async Task Ac007_ThreeWorkoutsOnThreeDays_OneSharedDay_AllPresentWithDayAndWeekTotals()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        var a = await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(Monday, "A", "run", TemplateSamples.MinimalDocument));
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        var b = await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(Wednesday, "B", "run", TemplateSamples.Ac001Document));
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        var c = await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(Wednesday, "C", "run", TemplateSamples.MinimalDocument));

        var reply = await rig.CalendarAsync(user, Monday, Sunday);

        Assert.Equal(200, reply.Code);
        Assert.Equal([a.Id, b.Id, c.Id], reply.EntryIds());
        Assert.Equal(Monday, reply.Json.GetProperty("from").GetString());
        Assert.Equal(Sunday, reply.Json.GetProperty("to").GetString());
        Assert.Equal(Tuesday, reply.Json.GetProperty("today").GetString());
        var days = reply.Json.GetProperty("days").EnumerateArray().ToList();
        Assert.Equal([Monday, Wednesday], days.Select(d => d.GetProperty("day").GetString()));
        Assert.Equal([1, 2], days.Select(d => d.GetProperty("entryCount").GetInt32()));
        var wednesday = days[1].GetProperty("planned");
        Assert.Equal(2700 + 600, wednesday.GetProperty("durationSeconds").GetDouble(), Tolerance);
        Assert.Equal(9150 + 1800, wednesday.GetProperty("distanceMeters").GetDouble(), Tolerance);
        Assert.Equal(56.90104166666667 + 9.375, wednesday.GetProperty("loadTss").GetDouble(), 9);
        Assert.False(wednesday.GetProperty("durationPartial").GetBoolean());
        Assert.False(wednesday.GetProperty("distancePartial").GetBoolean());
        Assert.False(wednesday.GetProperty("loadPartial").GetBoolean());
        var week = Assert.Single(reply.Json.GetProperty("weeks").EnumerateArray());
        Assert.Equal(Monday, week.GetProperty("start").GetString());
        Assert.Equal(Sunday, week.GetProperty("end").GetString());
        Assert.Equal(3, week.GetProperty("entryCount").GetInt32());
        Assert.Equal(600 + 2700 + 600, week.GetProperty("planned").GetProperty("durationSeconds").GetDouble(), Tolerance);
        Assert.Equal(56.90104166666667 + 2 * 9.375, week.GetProperty("planned").GetProperty("loadTss").GetDouble(), 9);

        // Il totale della voce e' quello del template letto (AC-001): 45 minuti, TSS fatto a mano.
        var entryB = reply.Entry(b.Id).GetProperty("planned");
        Assert.Equal(2700, entryB.GetProperty("durationSeconds").GetDouble(), Tolerance);
        Assert.Equal(56.90104166666667, entryB.GetProperty("loadTss").GetDouble(), 9);
    }

    [Fact]
    public async Task Entries_AreOrderedByDay_ThenCreatedAt_ThenId_Deterministically()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var t0 = new DateTimeOffset(2026, 1, 1, 8, 0, 0, TimeSpan.Zero);
        var low = Guid.Parse("00000000-0000-4000-8000-000000000001");
        var high = Guid.Parse("ffffffff-0000-4000-8000-000000000001");
        var mid = Guid.Parse("88888888-0000-4000-8000-000000000001");
        var later = Guid.Parse("00000000-0000-4000-8000-000000000002");
        var earlier = Guid.Parse("ffffffff-0000-4000-8000-000000000002");
        var d = DateOnly.Parse(Wednesday);
        // Stesso giorno e stesso createdAt: decide l'id. createdAt diverso: decide createdAt (anche se l'id e' "piu' alto").
        await CalendarSql.SeedEntryAsync(db, user, d, "high", id: high, createdAt: t0);
        await CalendarSql.SeedEntryAsync(db, user, d, "low", id: low, createdAt: t0);
        await CalendarSql.SeedEntryAsync(db, user, d, "mid", id: mid, createdAt: t0);
        await CalendarSql.SeedEntryAsync(db, user, d, "later", id: later, createdAt: t0.AddMinutes(1));
        await CalendarSql.SeedEntryAsync(db, user, d, "earlier", id: earlier, createdAt: t0.AddMinutes(-1));
        await CalendarSql.SeedEntryAsync(db, user, d.AddDays(-1), "day-before", id: Guid.NewGuid(), createdAt: t0.AddHours(9));

        var first = await rig.CalendarAsync(user, Monday, Sunday);
        var second = await rig.CalendarAsync(user, Monday, Sunday);

        var titles = first.Json.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("title").GetString()).ToList();
        Assert.Equal(["day-before", "earlier", "low", "mid", "high", "later"], titles);
        Assert.Equal(first.Stable, second.Stable);
    }

    [Fact]
    public async Task TheRangeIsInclusive_EntriesOutsideAreExcluded_AndTheFutureIsAllowed()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var inside1 = await rig.CreateEntryAsync(user, CalendarSamples.Run("2026-10-01"));
        var inside2 = await rig.CreateEntryAsync(user, CalendarSamples.Run("2026-10-10"));
        await rig.CreateEntryAsync(user, CalendarSamples.Run("2026-09-30"));
        await rig.CreateEntryAsync(user, CalendarSamples.Run("2026-10-11"));

        var reply = await rig.CalendarAsync(user, "2026-10-01", "2026-10-10");

        Assert.Equal(200, reply.Code);   // il calendario pianifica: "to" puo' stare nel futuro (diversamente da analytics)
        Assert.Equal([inside1.Id, inside2.Id], reply.EntryIds());
    }

    [Fact]
    public async Task AnEmptyRange_Is200_WithNoEntries_ZeroedWeeks_AndNoPartialFlags()
    {
        await using var rig = await TemplateRig.StartAsync(db);

        var reply = await rig.CalendarAsync(Guid.NewGuid(), Monday, NextMonday);

        Assert.Equal(200, reply.Code);
        Assert.Empty(reply.Json.GetProperty("entries").EnumerateArray());
        Assert.Empty(reply.Json.GetProperty("days").EnumerateArray());
        var weeks = reply.Json.GetProperty("weeks").EnumerateArray().ToList();
        Assert.Equal([Monday, NextMonday], weeks.Select(w => w.GetProperty("start").GetString()));
        foreach (var week in weeks)
        {
            Assert.Equal(0, week.GetProperty("entryCount").GetInt32());
            var planned = week.GetProperty("planned");
            Assert.Equal(0, planned.GetProperty("durationSeconds").GetDouble());
            Assert.False(planned.GetProperty("durationPartial").GetBoolean());
            Assert.Equal(0, planned.GetProperty("loadTss").GetDouble());
            Assert.False(planned.GetProperty("loadPartial").GetBoolean());
        }
    }

    [Fact]
    public async Task ARangeOfExactly366Days_IsAccepted_367IsRejectedWithRangeTooLarge()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var ok = await rig.CalendarAsync(user, "2026-01-01", "2027-01-01");   // 366 giorni con gli estremi
        var leap = await rig.CalendarAsync(user, "2024-01-01", "2024-12-31");   // anno bisestile: 366 giorni
        var tooLarge = await rig.CalendarAsync(user, "2026-01-01", "2027-01-02");   // 367

        Assert.Equal(200, ok.Code);
        Assert.Equal(200, leap.Code);
        Assert.Equal(400, tooLarge.Code);
        Assert.Equal("application/problem+json", tooLarge.ContentType);
        Assert.Equal("range-too-large", tooLarge.ProblemCode);
        Assert.DoesNotContain("2027", tooLarge.Body, StringComparison.Ordinal);   // nessuna data ricevuta nel messaggio
        // Il numero di settimane di un intervallo lungo e' limitato (53 o 54 con le settimane parziali agli estremi).
        Assert.InRange(ok.Json.GetProperty("weeks").GetArrayLength(), 52, 54);
    }

    [Fact]
    public async Task AnInvertedRange_Is400InvalidRange_EvenWhenItIsAlsoTooLarge()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var inverted = await rig.CalendarAsync(user, "2026-10-02", "2026-10-01");
        var invertedAndLarge = await rig.CalendarAsync(user, "2028-01-01", "2026-01-01");

        foreach (var reply in new[] { inverted, invertedAndLarge })
        {
            Assert.Equal(400, reply.Code);
            Assert.Equal("invalid-range", reply.ProblemCode);
        }

        Assert.Equal(200, (await rig.CalendarAsync(user, "2026-10-01", "2026-10-01")).Code);   // un solo giorno
    }

    [Theory]
    [InlineData("0001-01-01", "0001-01-03")]
    [InlineData("0001-01-02", "0001-01-10")]
    [InlineData("9999-12-25", "9999-12-31")]
    [InlineData("9999-12-31", "9999-12-31")]
    public async Task RangesAtTheEdgesOfTheDateType_AreHandled_WithoutA500(string from, string to)
    {
        await using var rig = await TemplateRig.StartAsync(db);

        var reply = await rig.CalendarAsync(Guid.NewGuid(), from, to);

        Assert.Equal(200, reply.Code);
        Assert.NotEmpty(reply.Json.GetProperty("weeks").EnumerateArray());
    }

    [Theory]
    [InlineData("from=2026-09-01")]
    [InlineData("to=2026-09-10")]
    [InlineData("")]
    [InlineData("from=&to=2026-09-10")]
    [InlineData("from=2026-09-01&to=")]
    [InlineData("from=2026-9-1&to=2026-09-10")]
    [InlineData("from=2026-09-01&to=20260910")]
    [InlineData("from=2026-13-01&to=2026-09-10")]
    [InlineData("from=2026-02-30&to=2026-09-10")]
    [InlineData("from=2026-09-01T00:00:00Z&to=2026-09-10")]
    [InlineData("from=ieri&to=2026-09-10")]
    [InlineData("from=2026-09-01&from=2026-09-02&to=2026-09-10")]
    [InlineData("from=2026-09-01&to=2026-09-10&to=2026-09-11")]
    public async Task MissingMalformedOrRepeatedDates_Are400InvalidQuery(string query)
    {
        await using var rig = await TemplateRig.StartAsync(db);

        var reply = await rig.GetAsync(Guid.NewGuid(), "/calendar" + (query.Length == 0 ? "" : "?" + query));

        Assert.Equal(400, reply.Code);
        Assert.Equal("application/problem+json", reply.ContentType);
        Assert.Equal("invalid-query", reply.ProblemCode);
    }

    // ---------- stato di ogni voce ----------

    [Fact]
    public async Task State_PlannedForToday_AndTheFuture_MissedForAPastDayWithoutAMatch()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var past = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day(-1)));
        var today = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day(0)));
        var future = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day(1)));

        var reply = await rig.CalendarAsync(user, Day(-1), Day(1));

        Assert.Equal("missed", reply.Entry(past.Id).GetProperty("state").GetString());
        Assert.Equal("planned", reply.Entry(today.Id).GetProperty("state").GetString());   // oggi non e' ancora "non svolto"
        Assert.Equal("planned", reply.Entry(future.Id).GetProperty("state").GetString());
        foreach (var id in new[] { past.Id, today.Id, future.Id })
        {
            Assert.Equal(JsonValueKind.Null, reply.Entry(id).GetProperty("match").ValueKind);
            Assert.Equal(JsonValueKind.Null, reply.Entry(id).GetProperty("notMatchableReason").ValueKind);
        }
    }

    [Fact]
    public async Task State_FollowsTheClock_ADayBecomesMissedAfterMidnightUtc()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day(0)));
        Assert.Equal("planned", (await rig.CalendarAsync(user, Day(0), Day(0))).Entry(entry.Id).GetProperty("state").GetString());

        rig.Clock.Advance(TimeSpan.FromHours(12));   // 2026-09-16 00:00 UTC

        var after = await rig.CalendarAsync(user, Day(0), Day(0));
        Assert.Equal("missed", after.Entry(entry.Id).GetProperty("state").GetString());
        Assert.Equal(Day(1), after.Json.GetProperty("today").GetString());
    }

    [Theory]
    [InlineData("automatic", 0.87)]
    [InlineData("manual", null)]
    public async Task State_Matched_WithAnAutomaticOrManualMatch_ReadsStateScoreAndActivityId(string state, double? score)
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day(-2)));
        var (factId, activityId) = await CalendarSql.SeedFactAsync(db, user, TodayDay.AddDays(-2));
        await CalendarSql.SeedMatchAsync(db, user, entry.Id, factId, state, score);

        var reply = await rig.CalendarAsync(user, Day(-2), Day(-2));

        var item = reply.Entry(entry.Id);
        Assert.Equal("matched", item.GetProperty("state").GetString());   // il passato abbinato non e' "missed"
        var match = item.GetProperty("match");
        Assert.Equal(state, match.GetProperty("state").GetString());
        Assert.Equal(activityId, match.GetProperty("activityId").GetGuid());
        if (score is { } expected)
        {
            Assert.Equal(expected, match.GetProperty("score").GetDouble(), Tolerance);
        }
        else
        {
            Assert.Equal(JsonValueKind.Null, match.GetProperty("score").ValueKind);
        }

        var detail = await rig.GetEntryAsync(user, entry.Id);
        Assert.Equal("matched", detail.Json.GetProperty("state").GetString());
        Assert.Equal(activityId, detail.Json.GetProperty("match").GetProperty("activityId").GetGuid());
    }

    [Fact]
    public async Task State_ADissolvedMatchIsIgnored_PastBecomesMissed_FutureStaysPlanned_AndAnActiveOneNextToItWins()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var past = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day(-3)));
        var future = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day(2)));
        var both = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day(-1)));
        var (pastFact, _) = await CalendarSql.SeedFactAsync(db, user, TodayDay.AddDays(-3));
        var (futureFact, _) = await CalendarSql.SeedFactAsync(db, user, TodayDay.AddDays(2));
        var (oldFact, _) = await CalendarSql.SeedFactAsync(db, user, TodayDay.AddDays(-1));
        var (newFact, newActivity) = await CalendarSql.SeedFactAsync(db, user, TodayDay.AddDays(-1));
        await CalendarSql.SeedMatchAsync(db, user, past.Id, pastFact, "dissolved");
        await CalendarSql.SeedMatchAsync(db, user, future.Id, futureFact, "dissolved");
        await CalendarSql.SeedMatchAsync(db, user, both.Id, oldFact, "dissolved");
        await CalendarSql.SeedMatchAsync(db, user, both.Id, newFact, "manual");

        var reply = await rig.CalendarAsync(user, Day(-3), Day(2));

        Assert.Equal("missed", reply.Entry(past.Id).GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, reply.Entry(past.Id).GetProperty("match").ValueKind);
        Assert.Equal("planned", reply.Entry(future.Id).GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, reply.Entry(future.Id).GetProperty("match").ValueKind);
        Assert.Equal("matched", reply.Entry(both.Id).GetProperty("state").GetString());
        Assert.Equal(newActivity, reply.Entry(both.Id).GetProperty("match").GetProperty("activityId").GetGuid());
        Assert.Equal(3, reply.Json.GetProperty("entries").GetArrayLength());   // le righe di match non duplicano le voci
    }

    [Fact]
    public async Task AMatchOfAnotherUser_IsNeverShown()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var entry = await rig.CreateEntryAsync(owner, CalendarSamples.Run(Day(-2)));
        var (foreignFact, _) = await CalendarSql.SeedFactAsync(db, other, TodayDay.AddDays(-2));
        await CalendarSql.SeedMatchAsync(db, other, entry.Id, foreignFact, "automatic", 0.5);   // riga incoerente di un altro utente

        var reply = await rig.CalendarAsync(owner, Day(-2), Day(-2));

        Assert.Equal("missed", reply.Entry(entry.Id).GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, reply.Entry(entry.Id).GetProperty("match").ValueKind);
    }

    [Fact]
    public async Task State_AMultisportEntryIsNotMatchable_WithTheReason_PastOrFuture()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var past = await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(Day(-2), "Tri passato", "multisport", TemplateSamples.TriathlonDocument));
        var future = await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(Day(2), "Tri futuro", "multisport", TemplateSamples.TriathlonDocument));

        var reply = await rig.CalendarAsync(user, Day(-2), Day(2));

        foreach (var id in new[] { past.Id, future.Id })
        {
            Assert.Equal("notMatchable", reply.Entry(id).GetProperty("state").GetString());
            Assert.Equal("multisport", reply.Entry(id).GetProperty("notMatchableReason").GetString());
            Assert.Equal(JsonValueKind.Null, reply.Entry(id).GetProperty("match").ValueKind);
        }

        var detail = await rig.GetEntryAsync(user, past.Id);
        Assert.Equal("notMatchable", detail.Json.GetProperty("state").GetString());
        Assert.Equal("multisport", detail.Json.GetProperty("notMatchableReason").GetString());
    }

    // ---------- AC-005: multisport, totali per segmento ----------

    [Fact]
    public async Task Ac005_APlannedTriathlon_HasTotalsPerSegment_AndTheEntryTotalIsTheirSum()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        var template = await rig.CreateAsync(user, TemplateSamples.Body("Triathlon", "multisport", TemplateSamples.TriathlonDocument));
        var entry = await rig.CreateEntryAsync(user, CalendarSamples.FromTemplate(Day(3), template.Id));

        var reply = await rig.CalendarAsync(user, Day(3), Day(3));

        var item = reply.Entry(entry.Id);
        Assert.Equal("multisport", item.GetProperty("sport").GetString());
        var segments = item.GetProperty("segments").EnumerateArray().ToList();
        Assert.Equal(5, segments.Count);
        Assert.Equal(["swim", null, "ride", null, "run"], segments.Select(s => s.GetProperty("sport").GetString()));
        Assert.Equal([750.0, 120.0, 3600.0, 90.0, 1500.0], segments.Select(s => s.GetProperty("durationSeconds").GetDouble()));
        Assert.Equal(750, segments[0].GetProperty("distanceMeters").GetDouble(), Tolerance);
        Assert.Equal(5000, segments[4].GetProperty("distanceMeters").GetDouble(), Tolerance);
        Assert.True(segments[2].GetProperty("distancePartial").GetBoolean());   // la bici a potenza non ha una velocita' di target
        Assert.Equal(64, segments[2].GetProperty("loadTss").GetDouble(), 9);   // 3600 s a 200 W con FTP 250: IF 0,8
        Assert.Equal(JsonValueKind.Null, segments[1].GetProperty("loadTss").ValueKind);   // le transizioni non hanno carico
        Assert.False(segments[1].GetProperty("loadPartial").GetBoolean());
        Assert.Equal(20.833333333333332, segments[0].GetProperty("loadTss").GetDouble(), 9);   // nuoto: 0,2083 h x IF^3 (1) x 100
        Assert.Equal(1500.0 / 3600 * Math.Pow(5000.0 / 1500 / 4.0, 2) * 100, segments[4].GetProperty("loadTss").GetDouble(), 9);

        var planned = item.GetProperty("planned");
        Assert.Equal(750 + 120 + 3600 + 90 + 1500, planned.GetProperty("durationSeconds").GetDouble(), Tolerance);
        Assert.Equal(750 + 5000, planned.GetProperty("distanceMeters").GetDouble(), Tolerance);
        Assert.True(planned.GetProperty("distancePartial").GetBoolean());
        Assert.Equal(segments.Sum(s => s.TryGetProperty("loadTss", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetDouble() : 0), planned.GetProperty("loadTss").GetDouble(), 9);
        Assert.Equal(planned.GetProperty("durationSeconds").GetDouble(), reply.Json.GetProperty("days")[0].GetProperty("planned").GetProperty("durationSeconds").GetDouble(), Tolerance);

        // Una voce a sport singolo non ha segmenti.
        var single = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day(3)));
        Assert.Empty((await rig.CalendarAsync(user, Day(3), Day(3))).Entry(single.Id).GetProperty("segments").EnumerateArray());
    }

    // ---------- carico per giorno e settimana ----------

    [Fact]
    public async Task Weeks_AreMondayToSundayUtc_SundayAndNextMondayAreDifferentWeeks_PartialRangesCountOnlyTheEntriesInside()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        await rig.CreateEntryAsync(user, CalendarSamples.Run("2026-09-13"));   // domenica della settimana precedente
        await rig.CreateEntryAsync(user, CalendarSamples.Run(Monday));
        await rig.CreateEntryAsync(user, CalendarSamples.Run(Sunday));
        await rig.CreateEntryAsync(user, CalendarSamples.Run(NextMonday));
        await rig.CreateEntryAsync(user, CalendarSamples.Run(NextMonday));

        var reply = await rig.CalendarAsync(user, Tuesday, "2026-09-22");   // da martedi' a martedi'

        var weeks = reply.Json.GetProperty("weeks").EnumerateArray().ToList();
        Assert.Equal([Monday, NextMonday], weeks.Select(w => w.GetProperty("start").GetString()));
        Assert.Equal([Sunday, "2026-09-27"], weeks.Select(w => w.GetProperty("end").GetString()));
        Assert.Equal([1, 2], weeks.Select(w => w.GetProperty("entryCount").GetInt32()));   // il lunedi' 14 e' fuori dall'intervallo
        Assert.Equal([600.0, 1200.0], weeks.Select(w => w.GetProperty("planned").GetProperty("durationSeconds").GetDouble()));
        Assert.Equal(3, reply.Json.GetProperty("entries").GetArrayLength());
    }

    [Fact]
    public async Task Totals_WithAnalyticsAvailable_UseThresholds_AndCallAnalyticsOnceForTheWholeRequest()
    {
        await using var analytics = SyntheticAnalytics.Full();
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        for (var i = 0; i < 12; i++)
        {
            await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(Day(i % 5), $"V{i}", "run", TemplateSamples.Ac001Document));
        }

        var reply = await rig.CalendarAsync(user, Day(0), Day(6));

        Assert.Equal(200, reply.Code);
        Assert.True(reply.Json.GetProperty("analytics").GetProperty("available").GetBoolean());
        Assert.Equal(JsonValueKind.Null, reply.Json.GetProperty("analytics").GetProperty("reason").ValueKind);
        Assert.Equal(1, analytics.Requests.Count(r => r.Path == "/profile"));   // una chiamata per le soglie e una per le zone, non una per voce
        Assert.Equal(1, analytics.Requests.Count(r => r.Path == "/zones"));
        Assert.Equal(2, analytics.Requests.Count);
        Assert.Equal(rig.LastToken is null ? null : "Bearer " + rig.LastToken, analytics.Requests[0].Header("Authorization"));   // token dell'utente inoltrato
        foreach (var entry in reply.Json.GetProperty("entries").EnumerateArray())
        {
            Assert.Equal(56.90104166666667, entry.GetProperty("planned").GetProperty("loadTss").GetDouble(), 9);
        }
    }

    [Fact]
    public async Task Totals_WithAnalyticsUnavailable_Is200_WithTheReason_DurationAndDistanceOnly_AndPartialLoad()
    {
        await using var rig = await TemplateRig.StartAsync(db);   // nessun analytics: porta chiusa
        var user = Guid.NewGuid();
        var minimal = await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(Wednesday, "Minima", "run", TemplateSamples.MinimalDocument));
        var zones = await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(Wednesday, "A zone", "run", TemplateSamples.Ac001Document));

        var reply = await rig.CalendarAsync(user, Monday, Sunday);

        Assert.Equal(200, reply.Code);
        var status = reply.Json.GetProperty("analytics");
        Assert.False(status.GetProperty("available").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(status.GetProperty("reason").GetString()));
        var m = reply.Entry(minimal.Id).GetProperty("planned");
        Assert.Equal(600, m.GetProperty("durationSeconds").GetDouble(), Tolerance);
        Assert.Equal(1800, m.GetProperty("distanceMeters").GetDouble(), Tolerance);
        Assert.False(m.GetProperty("durationPartial").GetBoolean());
        Assert.False(m.GetProperty("distancePartial").GetBoolean());
        Assert.Equal(JsonValueKind.Null, m.GetProperty("loadTss").ValueKind);
        Assert.True(m.GetProperty("loadPartial").GetBoolean());
        var z = reply.Entry(zones.Id).GetProperty("planned");
        Assert.Equal(2700, z.GetProperty("durationSeconds").GetDouble(), Tolerance);
        Assert.True(z.GetProperty("distancePartial").GetBoolean());   // lo step di zona non ha una velocita' senza le zone
        var day = Assert.Single(reply.Json.GetProperty("days").EnumerateArray()).GetProperty("planned");
        Assert.Equal(3300, day.GetProperty("durationSeconds").GetDouble(), Tolerance);
        Assert.False(day.GetProperty("durationPartial").GetBoolean());
        Assert.True(day.GetProperty("distancePartial").GetBoolean());
        Assert.Equal(JsonValueKind.Null, day.GetProperty("loadTss").ValueKind);
        Assert.True(day.GetProperty("loadPartial").GetBoolean());
        var week = Assert.Single(reply.Json.GetProperty("weeks").EnumerateArray()).GetProperty("planned");
        Assert.Equal(3300, week.GetProperty("durationSeconds").GetDouble(), Tolerance);
        Assert.True(week.GetProperty("loadPartial").GetBoolean());
    }

    [Fact]
    public async Task Totals_WithAnalyticsAvailableButNoThresholds_MarkTheLoadPartial_AndKeepTheKnownPart()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.NoThresholds());
        var user = Guid.NewGuid();
        var absolute = await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(Wednesday, "Assoluta", "run", TemplateSamples.MinimalDocument));
        var relative = await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(Wednesday, "Relativa", "run", TemplateSamples.RelativeOnlyDocument));

        var reply = await rig.CalendarAsync(user, Wednesday, Wednesday);

        Assert.True(reply.Json.GetProperty("analytics").GetProperty("available").GetBoolean());
        Assert.True(reply.Entry(absolute.Id).GetProperty("planned").GetProperty("loadPartial").GetBoolean());   // manca la soglia del ritmo
        var rel = reply.Entry(relative.Id).GetProperty("planned");
        Assert.Equal(600, rel.GetProperty("durationSeconds").GetDouble(), Tolerance);
        Assert.False(rel.GetProperty("durationPartial").GetBoolean());
        Assert.True(rel.GetProperty("distancePartial").GetBoolean());
        var day = Assert.Single(reply.Json.GetProperty("days").EnumerateArray()).GetProperty("planned");
        Assert.Equal(1200, day.GetProperty("durationSeconds").GetDouble(), Tolerance);
        Assert.Equal(1800, day.GetProperty("distanceMeters").GetDouble(), Tolerance);   // solo la parte nota
        Assert.True(day.GetProperty("distancePartial").GetBoolean());
    }

    // ---------- dettaglio di una voce ----------

    [Fact]
    public async Task GetEntry_ReturnsTheEntry_TheResolvedStepsAndTotals_LikeTheTemplateRead()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        var created = await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(Day(1), "Ripetute", "run", TemplateSamples.Ac001Document));

        var reply = await rig.GetEntryAsync(user, created.Id);

        Assert.Equal(200, reply.Code);
        Assert.Equal("\"1\"", reply.ETag);
        var json = reply.Json;
        Assert.Equal("Ripetute", json.GetProperty("title").GetString());
        Assert.Equal(Day(1), json.GetProperty("day").GetString());
        Assert.Equal("planned", json.GetProperty("state").GetString());
        Assert.True(json.GetProperty("analytics").GetProperty("available").GetBoolean());
        Assert.Equal(created.Json.GetProperty("document").GetRawText(), json.GetProperty("document").GetRawText());
        var totals = json.GetProperty("resolved").GetProperty("totals");
        Assert.Equal(2700, totals.GetProperty("durationSeconds").GetDouble(), Tolerance);
        Assert.Equal(56.90104166666667, totals.GetProperty("loadTss").GetDouble(), 9);
        var work = json.GetProperty("resolved").GetProperty("segments")[0].GetProperty("steps").EnumerateArray()
            .Single(s => s.GetProperty("path").GetString() == "nodes[1].children[0]");
        Assert.Equal("relative", work.GetProperty("origin").GetString());
        Assert.Equal("s/km", work.GetProperty("target").GetProperty("unit").GetString());
    }

    [Fact]
    public async Task GetEntry_WithAnalyticsDown_Is200_WithTheReason_AndTheDurationsOnly()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(Day(1), "Ripetute", "run", TemplateSamples.Ac001Document));

        var reply = await rig.GetEntryAsync(user, created.Id);

        Assert.Equal(200, reply.Code);
        Assert.False(reply.Json.GetProperty("analytics").GetProperty("available").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(reply.Json.GetProperty("analytics").GetProperty("reason").GetString()));
        var totals = reply.Json.GetProperty("resolved").GetProperty("totals");
        Assert.Equal(2700, totals.GetProperty("durationSeconds").GetDouble(), Tolerance);
        Assert.Equal(JsonValueKind.Null, totals.GetProperty("loadTss").ValueKind);
    }

    [Fact]
    public async Task AStoredDocumentThatCannotBeRead_Is500StoredDocumentInvalid_OnTheListAndTheDetail_WithoutData()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var id = Guid.NewGuid();
        await CalendarSql.SeedEntryAsync(db, user, DateOnly.Parse(Wednesday), "Segreto", document: "{}", id: id);

        var detail = await rig.GetEntryAsync(user, id);
        var list = await rig.CalendarAsync(user, Monday, Sunday);

        foreach (var reply in new[] { detail, list })
        {
            Assert.Equal(500, reply.Code);
            Assert.Equal("stored-document-invalid", reply.ProblemCode);
            Assert.DoesNotContain("Segreto", reply.Body, StringComparison.Ordinal);
        }
    }

    // ---------- prestazioni (REQ-044 si misura in T18): niente N+1 ----------

    [Fact]
    public async Task AMonthWith100Entries_IsReadWithExactlyOneSqlCommand_NotOnePerEntry()
    {
        var logs = new CapturingLogs();
        await using var analytics = SyntheticAnalytics.Full();
        await using var rig = await TemplateRig.StartAsync(db, analytics, logs, traceLogs: true);
        var user = Guid.NewGuid();
        await CalendarSql.SeedManyAsync(db, user, 100);   // giorni da 2026-01-01 a 2026-10-27 (300 giorni): ne servono 100 nel mese
        await TrainingPlanSql.ExecuteAsync(db, "UPDATE training_plan.calendar_entries SET day = date '2026-09-01' + (random() * 29)::int WHERE user_id = @u", ("u", user));
        var ids = (await rig.CalendarAsync(user, "2026-09-01", "2026-09-30")).EntryIds();
        Assert.Equal(100, ids.Count);
        for (var i = 0; i < 20; i++)
        {
            var (fact, _) = await CalendarSql.SeedFactAsync(db, user, DateOnly.Parse("2026-09-01"));
            await CalendarSql.SeedMatchAsync(db, user, ids[i], fact, i % 2 == 0 ? "automatic" : "manual", 0.8);
        }

        static int Commands(CapturingLogs captured) =>
            captured.Entries.Count(e => e.StartsWith("Microsoft.EntityFrameworkCore.Database.Command|Executed DbCommand", StringComparison.Ordinal));

        var before = Commands(logs);
        var stopwatch = Stopwatch.StartNew();
        var reply = await rig.CalendarAsync(user, "2026-09-01", "2026-09-30");
        stopwatch.Stop();
        var executed = Commands(logs) - before;

        Assert.Equal(200, reply.Code);
        Assert.Equal(100, reply.Json.GetProperty("entries").GetArrayLength());
        Assert.Equal(20, reply.Json.GetProperty("entries").EnumerateArray().Count(e => e.GetProperty("state").GetString() == "matched"));
        Assert.Equal(1, executed);   // UNA sola query (voci con l'abbinamento attivo): ne' una per voce ne' una per le soglie (analytics e' HTTP)
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"lettura troppo lenta: {stopwatch.Elapsed}");
    }

    [Fact]
    public async Task NoTitleOrDocumentContent_EverReachesTheLogs()
    {
        var logs = new CapturingLogs();
        await using var analytics = SyntheticAnalytics.Full();
        await using var rig = await TemplateRig.StartAsync(db, analytics, logs, traceLogs: true);
        var user = Guid.NewGuid();
        const string secret = "TitoloSegretoZ9Q";
        var document = TemplateSamples.MinimalDocument.Replace("\"kind\":\"work\",", "\"kind\":\"work\",\"label\":\"EtichettaSegretaK7\",");

        var created = await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(Day(0), secret, "run", document));
        await rig.GetEntryAsync(user, created.Id);
        await rig.CalendarAsync(user, Day(0), Day(0));
        await rig.PutEntryAsync(user, created.Id, CalendarSamples.Replace(secret, "run", document), created.ETag);
        await rig.MoveAsync(user, created.Id, CalendarSamples.DayBody(Day(1)), "\"2\"");
        await rig.CopyAsync(user, created.Id, CalendarSamples.DayBody(Day(2)), "\"3\"");
        await rig.PostEntryAsync(user, CalendarSamples.NewEntry("sbagliato", secret, "run", document));
        await rig.DeleteEntryAsync(user, created.Id, "\"3\"");

        Assert.NotEmpty(logs.Entries);
        foreach (var entry in logs.Entries)
        {
            Assert.DoesNotContain(secret, entry, StringComparison.Ordinal);
            Assert.DoesNotContain("EtichettaSegretaK7", entry, StringComparison.Ordinal);
            Assert.DoesNotContain(created.Id.ToString(), entry, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(user.ToString(), entry, StringComparison.OrdinalIgnoreCase);
        }
    }
}
