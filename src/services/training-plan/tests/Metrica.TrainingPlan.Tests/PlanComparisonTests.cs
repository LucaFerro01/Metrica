using System.Globalization;
using System.Text.Json;
using Metrica.TestInfrastructure;
using Microsoft.AspNetCore.Http;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Confronto settimanale tra pianificato e svolto (REQ-021; AC-026 lato servizio, DEC-015): pianificato dai microcicli E dalle voci generate dal piano, svolto da analytics fino a
/// oggi, settimane passate, in corso e future, analytics non disponibile, piano senza data di inizio. Analytics e' un finto con attivita' sintetiche che risponde come
/// <c>GET /summaries?period=week</c> (settimane lunedi'-domenica, totali solo dell'intervallo chiesto). "Oggi" del rig e' il 2026-09-15 (martedi').
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Plans")]
public sealed class PlanComparisonTests(TimescaleFixture db)
{
    private const string Monday0 = "2026-08-31";   // due settimane prima di lunedi' 2026-09-14

    /// <summary>Un analytics finto: profilo e zone sintetici e riepiloghi settimanali calcolati dalle attivita' date (giorno, TSS, secondi in movimento).</summary>
    private static FakeAnalytics Fake(params (string Day, double Tss, double Seconds)[] activities) => new(async context =>
    {
        string body;
        switch (context.Request.Path.Value)
        {
            case "/profile":
                body = SyntheticAnalytics.FullProfile;
                break;
            case "/zones":
                body = SyntheticAnalytics.FullZones;
                break;
            case "/summaries":
                var from = DateOnly.ParseExact(context.Request.Query["from"].ToString(), "yyyy-MM-dd", CultureInfo.InvariantCulture);
                var to = DateOnly.ParseExact(context.Request.Query["to"].ToString(), "yyyy-MM-dd", CultureInfo.InvariantCulture);
                var periods = activities
                    .Select(a => (Day: DateOnly.ParseExact(a.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture), a.Tss, a.Seconds))
                    .Where(a => a.Day >= from && a.Day <= to)
                    .GroupBy(a => CalendarPlanning.WeekStart(a.Day))
                    .OrderBy(g => g.Key)
                    .Select(g => new
                    {
                        start = g.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        end = g.Key.AddDays(6).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        total = new { distanceMeters = 1000.0, movingSeconds = g.Sum(a => a.Seconds), tss = g.Sum(a => a.Tss), activityCount = g.Count() },
                    });
                body = JsonSerializer.Serialize(new { periods });
                break;
            default:
                context.Response.StatusCode = 404;
                return;
        }

        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(body);
    });

    private async Task<(Guid User, ApiReply Plan, Guid Easy, Guid Intervals)> AppliedAsync(
        TemplateRig rig, string startDate, double? tss = 300, double? hours = 5)
    {
        var user = Guid.NewGuid();
        var easy = (await rig.CreateAsync(user, TemplateSamples.Body("Facile", "run", TemplateSamples.MinimalDocument))).Id;
        var intervals = (await rig.CreateAsync(user, TemplateSamples.Body("Ripetute", "run", TemplateSamples.Ac001Document))).Id;
        var created = await rig.CreatePlanAsync(user, PlanSamples.Body("Piano", "run", PlanSamples.Small(easy.ToString(), intervals.ToString(), tss: tss, hours: hours)));
        await rig.ApplyOkAsync(user, created.Id, startDate, created.ETag!);
        return (user, created, easy, intervals);
    }

    private static List<JsonElement> Weeks(ApiReply reply) => [.. reply.Json.GetProperty("weeks").EnumerateArray()];

    private static double? Num(JsonElement element, string name) =>
        element.GetProperty(name).ValueKind == JsonValueKind.Null ? null : element.GetProperty(name).GetDouble();

    // ---------- settimane passate, in corso e future ----------

    [Fact]
    public async Task Weeks_ArePastCurrentAndFuture_WithPlannedFromTargetsAndEntries_PerformedFromAnalyticsUpToToday_AndAdherence()
    {
        await using var analytics = Fake(
            ("2026-08-31", 100, 7200), ("2026-09-02", 170, 10800),   // settimana 0: 270 TSS, 5 ore
            ("2026-09-14", 100, 7200));                              // settimana 2 (in corso): 100 TSS, 2 ore
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var (user, plan, _, _) = await AppliedAsync(rig, Monday0);
        await rig.CreateEntryAsync(user, CalendarSamples.Run("2026-09-01", "A mano"));   // una voce manuale non e' del piano

        var reply = await rig.ComparisonAsync(user, plan.Id);

        Assert.Equal(200, reply.Code);
        Assert.Equal("application/json", reply.ContentType);
        Assert.Equal(plan.Id, reply.Json.GetProperty("planId").GetGuid());
        Assert.Equal(Monday0, reply.Json.GetProperty("startDate").GetString());
        Assert.Equal("2026-09-27", reply.Json.GetProperty("endDate").GetString());
        Assert.Equal("2026-09-15", reply.Json.GetProperty("today").GetString());
        Assert.True(reply.Json.GetProperty("analytics").GetProperty("available").GetBoolean());
        var weeks = Weeks(reply);
        Assert.Equal(["past", "past", "current", "future"], weeks.Select(w => w.GetProperty("state").GetString()));
        Assert.Equal([false, false, true, false], weeks.Select(w => w.GetProperty("isPartial").GetBoolean()));
        Assert.Equal(["2026-08-31", "2026-09-07", "2026-09-14", "2026-09-21"], weeks.Select(w => w.GetProperty("start").GetString()));
        Assert.Equal(["2026-09-06", "2026-09-13", "2026-09-20", "2026-09-27"], weeks.Select(w => w.GetProperty("end").GetString()));
        Assert.Equal(["base", "base", "build", "build"], weeks.Select(w => w.GetProperty("phase").GetString()));

        // Pianificato: l'obiettivo del microciclo E le voci generate (2 per settimana; ore = 600 + 2700 secondi).
        Assert.All(weeks, w =>
        {
            Assert.Equal(300, Num(w, "plannedTargetTss"));
            Assert.Equal(5, Num(w, "plannedTargetHours"));
            Assert.Equal(2, w.GetProperty("plannedEntryCount").GetInt32());
            Assert.True(Num(w, "plannedEntriesTss") > 0);
            Assert.InRange(Num(w, "plannedEntriesHours")!.Value, 3300.0 / 3600 - 1e-9, 3300.0 / 3600 + 1e-9);
            Assert.Equal(300, Num(w, "plannedTss"));
            Assert.Equal("target", w.GetProperty("plannedTssSource").GetString());
            Assert.Equal("target", w.GetProperty("plannedHoursSource").GetString());
        });

        // Svolto, scostamento e aderenza.
        Assert.Equal(270, Num(weeks[0], "performedTss"));
        Assert.Equal(5, Num(weeks[0], "performedHours"));
        Assert.Equal(-30, Num(weeks[0], "tssDeviation"));
        Assert.Equal(-10, Num(weeks[0], "tssDeviationPercent"));
        Assert.Equal(0.9, Num(weeks[0], "tssAdherence")!.Value, 9);
        Assert.Equal(0, Num(weeks[0], "hoursDeviation"));
        Assert.Equal(1.0, Num(weeks[0], "hoursAdherence")!.Value, 9);
        Assert.Equal(0, Num(weeks[1], "performedTss"));   // niente attivita' = zero, non assente
        Assert.Equal(0, Num(weeks[1], "performedHours"));
        Assert.Equal(0, Num(weeks[1], "tssAdherence"));
        Assert.Equal(100, Num(weeks[2], "performedTss"));
        Assert.Equal(2, Num(weeks[2], "performedHours"));
        Assert.Equal(100.0 / 300, Num(weeks[2], "tssAdherence")!.Value, 9);

        // Il futuro ha solo il pianificato (DEC-015).
        foreach (var name in new[] { "performedTss", "performedHours", "tssDeviation", "tssDeviationPercent", "hoursDeviation", "hoursDeviationPercent", "tssAdherence", "hoursAdherence" })
        {
            Assert.Null(Num(weeks[3], name));
        }

        Assert.Equal(300, Num(weeks[3], "plannedTss"));

        // UNA sola chiamata ai riepiloghi, fino a oggi (il futuro non si chiede); soglie e zone una volta per le voci. Il token dell'utente e' inoltrato.
        var summaries = analytics.Requests.Where(r => r.Path == "/summaries").ToList();
        var request = Assert.Single(summaries);
        Assert.Contains("from=2026-08-31", request.RawQuery, StringComparison.Ordinal);
        Assert.Contains("to=2026-09-15", request.RawQuery, StringComparison.Ordinal);
        Assert.Equal(1, analytics.Requests.Count(r => r.Path == "/profile"));
        Assert.Equal(1, analytics.Requests.Count(r => r.Path == "/zones"));
        Assert.Equal("Bearer " + rig.LastToken, request.Header("Authorization"));
    }

    [Fact]
    public async Task WhenTheClockAdvances_TheCurrentWeekBecomesPast_AndTheNextOneIsCurrent()
    {
        await using var analytics = Fake(("2026-09-14", 100, 7200), ("2026-09-22", 40, 3600));
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var (user, plan, _, _) = await AppliedAsync(rig, Monday0);
        Assert.Equal(["past", "past", "current", "future"], Weeks(await rig.ComparisonAsync(user, plan.Id)).Select(w => w.GetProperty("state").GetString()));

        rig.Clock.Advance(TimeSpan.FromDays(7));   // martedi' 2026-09-22
        var reply = await rig.ComparisonAsync(user, plan.Id);

        var weeks = Weeks(reply);
        Assert.Equal(["past", "past", "past", "current"], weeks.Select(w => w.GetProperty("state").GetString()));
        Assert.Equal([false, false, false, true], weeks.Select(w => w.GetProperty("isPartial").GetBoolean()));
        Assert.Equal(100, Num(weeks[2], "performedTss"));
        Assert.Equal(40, Num(weeks[3], "performedTss"));
        Assert.Contains("to=2026-09-22", analytics.Requests.Last(r => r.Path == "/summaries").RawQuery, StringComparison.Ordinal);

        rig.Clock.Advance(TimeSpan.FromDays(30));   // il piano e' finito: tutte passate, il confronto arriva fino all'ultimo giorno del piano
        var finished = await rig.ComparisonAsync(user, plan.Id);
        Assert.Equal(["past", "past", "past", "past"], Weeks(finished).Select(w => w.GetProperty("state").GetString()));
        Assert.Contains("to=2026-09-27", analytics.Requests.Last(r => r.Path == "/summaries").RawQuery, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APlanWhoseWeeksAreNotMondayToSunday_IsComparedOnItsOwnWindows_WithOneCallPerStartedWeek()
    {
        // Inizio mercoledi' 2026-09-02: finestre 09-02..09-08 (passata) e 09-09..09-15 (in corso, finisce oggi), poi future. Le attivita' del 09-01 e' fuori dal piano.
        await using var analytics = Fake(("2026-09-01", 50, 1800), ("2026-09-03", 80, 3600), ("2026-09-07", 20, 1800), ("2026-09-09", 40, 3600));
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var (user, plan, _, _) = await AppliedAsync(rig, "2026-09-02");

        var reply = await rig.ComparisonAsync(user, plan.Id);

        Assert.Equal(200, reply.Code);
        var weeks = Weeks(reply);
        Assert.Equal(["past", "current", "future", "future"], weeks.Select(w => w.GetProperty("state").GetString()));
        Assert.Equal(100, Num(weeks[0], "performedTss"));   // 09-03 e 09-07, non il 09-01 ne' il 09-09
        Assert.Equal(1.5, Num(weeks[0], "performedHours"));
        Assert.Equal(40, Num(weeks[1], "performedTss"));
        Assert.Equal(1, Num(weeks[1], "performedHours"));
        var queries = analytics.Requests.Where(r => r.Path == "/summaries").Select(r => r.RawQuery).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(2, queries.Count);
        Assert.Contains("from=2026-09-02&to=2026-09-08", queries[0], StringComparison.Ordinal);
        Assert.Contains("from=2026-09-09&to=2026-09-15", queries[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task APlanThatStartsInTheFuture_HasOnlyPlannedValues_AndNoCallToTheSummaries()
    {
        await using var analytics = Fake(("2026-09-14", 100, 7200));
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var (user, plan, _, _) = await AppliedAsync(rig, "2026-09-21");

        var reply = await rig.ComparisonAsync(user, plan.Id);

        Assert.Equal(200, reply.Code);
        Assert.True(reply.Json.GetProperty("analytics").GetProperty("available").GetBoolean());
        Assert.All(Weeks(reply), w =>
        {
            Assert.Equal("future", w.GetProperty("state").GetString());
            Assert.Null(Num(w, "performedTss"));
            Assert.Null(Num(w, "tssAdherence"));
            Assert.Equal(300, Num(w, "plannedTss"));
        });
        Assert.DoesNotContain(analytics.Requests, r => r.Path == "/summaries");
    }

    // ---------- pianificato dalle voci quando manca l'obiettivo ----------

    [Fact]
    public async Task WithoutATssTarget_ThePlannedTssComesFromTheEntries_AndWithoutEntriesItIsAbsent()
    {
        await using var analytics = Fake(("2026-09-01", 20, 3600));
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var (user, plan, _, _) = await AppliedAsync(rig, Monday0, tss: null, hours: 5);
        var noEntries = await rig.CreatePlanAsync(user, PlanSamples.Body("Senza voci", "run", PlanSamples.Document("run", [PlanSamples.Meso("base", [PlanSamples.Micro(null, 5), PlanSamples.Micro(null, 5)])], null, null, null, Monday0)));

        var withEntries = Weeks(await rig.ComparisonAsync(user, plan.Id));
        var without = Weeks(await rig.ComparisonAsync(user, noEntries.Id));

        Assert.Null(Num(withEntries[0], "plannedTargetTss"));
        var fromEntries = Num(withEntries[0], "plannedEntriesTss");
        Assert.True(fromEntries > 0);
        Assert.Equal(fromEntries, Num(withEntries[0], "plannedTss"));
        Assert.Equal("entries", withEntries[0].GetProperty("plannedTssSource").GetString());
        Assert.Equal("target", withEntries[0].GetProperty("plannedHoursSource").GetString());
        Assert.Equal(20 / fromEntries!.Value, Num(withEntries[0], "tssAdherence")!.Value, 9);

        Assert.Equal(0, without[0].GetProperty("plannedEntryCount").GetInt32());
        Assert.Null(Num(without[0], "plannedEntriesTss"));
        Assert.Null(Num(without[0], "plannedTss"));
        Assert.Equal(JsonValueKind.Null, without[0].GetProperty("plannedTssSource").ValueKind);
        Assert.Null(Num(without[0], "tssAdherence"));
        Assert.Equal(5, Num(without[0], "plannedHours"));
    }

    [Fact]
    public async Task OnlyTheEntriesOfThePlanInsideItsWindowCount_ForTheEntriesTotals()
    {
        await using var analytics = Fake();
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var (user, plan, _, _) = await AppliedAsync(rig, Monday0);
        var ids = await PlanSql.EntryIdsByDayAsync(db, user);
        var moved = await rig.GetEntryAsync(user, ids["2026-09-03"]);
        Assert.Equal(200, (await rig.MoveAsync(user, ids["2026-09-03"], CalendarSamples.DayBody("2026-12-01"), moved.ETag)).Code);   // fuori dalla finestra
        var deleted = await rig.GetEntryAsync(user, ids["2026-09-10"]);
        Assert.Equal(204, (await rig.DeleteEntryAsync(user, ids["2026-09-10"], deleted.ETag)).Code);

        var weeks = Weeks(await rig.ComparisonAsync(user, plan.Id));

        Assert.Equal([1, 1, 2, 2], weeks.Select(w => w.GetProperty("plannedEntryCount").GetInt32()));
    }


    // ---------- tempo massimo totale delle chiamate ai riepiloghi ----------

    [Fact]
    public async Task WhenTheSummariesDoNotAnswerBeforeTheTotalDeadline_TheComparisonIs200_WithReasonTimeout_AndPlannedValuesOnly()
    {
        await using var analytics = new FakeAnalytics(async context =>
        {
            if (context.Request.Path.Value == "/summaries")
            {
                await Task.Delay(Timeout.Infinite, context.RequestAborted);   // non risponde mai
                return;
            }

            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(context.Request.Path.Value == "/profile" ? SyntheticAnalytics.FullProfile : SyntheticAnalytics.FullZones);
        });
        await using var rig = await TemplateRig.StartAsync(
            db, analytics, extraSettings: new Dictionary<string, string?> { ["Plans:SummariesDeadlineSeconds"] = "0.5", ["Analytics:TimeoutSeconds"] = "60" });
        var (user, plan, _, _) = await AppliedAsync(rig, "2026-09-02");   // non lunedi': piu' finestre

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var reply = await rig.ComparisonAsync(user, plan.Id);
        watch.Stop();

        Assert.Equal(200, reply.Code);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 20);   // ben prima del tempo del client (60 s)
        Assert.False(reply.Json.GetProperty("analytics").GetProperty("available").GetBoolean());
        Assert.Equal("timeout", reply.Json.GetProperty("analytics").GetProperty("reason").GetString());
        Assert.All(Weeks(reply), w =>
        {
            Assert.Equal(300, Num(w, "plannedTss"));
            Assert.Null(Num(w, "performedTss"));
        });
    }

    [Fact]
    public async Task AMondayStart_MakesExactlyOneSummariesCall_AndANonMondayStartOfThe104WeekLimit_AtMostOneCallPerStartedWeek()
    {
        await using var analytics = Fake();
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        string Long(string start) => PlanSamples.Document(
            "run",
            [.. Enumerable.Range(0, 18).Select(i => PlanSamples.Meso("base", Enumerable.Range(0, i < 17 ? 6 : 2).Select(_ => PlanSamples.Micro(300, 5))))],
            null,
            null,
            null,
            start);

        var monday = await rig.CreatePlanAsync(user, PlanSamples.Body("Lunedi", "run", Long("2024-09-02")));
        var wednesday = await rig.CreatePlanAsync(user, PlanSamples.Body("Mercoledi", "run", Long("2024-09-04")));

        var one = await rig.ComparisonAsync(user, monday.Id);
        Assert.Equal(200, one.Code);
        Assert.Equal(104, Weeks(one).Count);
        Assert.Equal(1, analytics.Requests.Count(r => r.Path == "/summaries"));

        var before = analytics.Requests.Count(r => r.Path == "/summaries");
        var many = await rig.ComparisonAsync(user, wednesday.Id);
        Assert.Equal(200, many.Code);
        Assert.Equal(104, Weeks(many).Count);
        var calls = analytics.Requests.Count(r => r.Path == "/summaries") - before;
        Assert.InRange(calls, 1, (int)Math.Ceiling(104 * 7 / 7.0) + 1);
        Assert.Equal(104, calls);   // il piano e' tutto iniziato: una finestra per settimana
    }

    // ---------- analytics non disponibile ----------

    [Fact]
    public async Task WhenAnalyticsIsUnavailable_TheComparisonIs200_WithThePlannedValuesOnly_AndTheReason()
    {
        await using var rig = await TemplateRig.StartAsync(db);   // nessun analytics: porta chiusa
        var (user, plan, _, _) = await AppliedAsync(rig, Monday0);

        var reply = await rig.ComparisonAsync(user, plan.Id);

        Assert.Equal(200, reply.Code);
        var status = reply.Json.GetProperty("analytics");
        Assert.False(status.GetProperty("available").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(status.GetProperty("reason").GetString()));
        var weeks = Weeks(reply);
        Assert.Equal(["past", "past", "current", "future"], weeks.Select(w => w.GetProperty("state").GetString()));
        Assert.All(weeks, w =>
        {
            Assert.Equal(300, Num(w, "plannedTss"));
            Assert.Equal(5, Num(w, "plannedHours"));
            Assert.Null(Num(w, "performedTss"));
            Assert.Null(Num(w, "performedHours"));
            Assert.Null(Num(w, "tssAdherence"));
            Assert.Null(Num(w, "hoursAdherence"));
            Assert.Equal(2, w.GetProperty("plannedEntryCount").GetInt32());   // la durata delle voci non richiede soglie
            Assert.NotNull(Num(w, "plannedEntriesHours"));
        });
    }

    [Fact]
    public async Task WhenTheSummariesFail_TheReasonIsReported_AndTheRestStays200()
    {
        await using var analytics = FakeAnalytics.Status(500);
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var (user, plan, _, _) = await AppliedAsync(rig, Monday0);

        var reply = await rig.ComparisonAsync(user, plan.Id);

        Assert.Equal(200, reply.Code);
        Assert.False(reply.Json.GetProperty("analytics").GetProperty("available").GetBoolean());
        Assert.Equal("server-error", reply.Json.GetProperty("analytics").GetProperty("reason").GetString());
        Assert.All(Weeks(reply), w => Assert.Null(Num(w, "performedTss")));
    }

    // ---------- piano non applicato, isolamento ----------

    [Fact]
    public async Task APlanWithoutAStartDate_IsA400PlanNotApplied_AndNothingIsAskedToAnalytics()
    {
        await using var analytics = Fake();
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var created = await rig.CreatePlanAsync(user, PlanSamples.Body("Non applicato", "run", PlanSamples.Valid16(goalDate: "2027-01-24")));

        var reply = await rig.ComparisonAsync(user, created.Id);

        Assert.Equal(400, reply.Code);
        Assert.Equal("application/problem+json", reply.ContentType);
        Assert.Equal("plan-not-applied", reply.ProblemCode);
        Assert.Empty(analytics.Requests);
    }

    [Fact]
    public async Task APlanWithAStartDateInTheDocument_CanBeComparedWithoutApply()
    {
        await using var analytics = Fake(("2026-09-01", 50, 3600));
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var created = await rig.CreatePlanAsync(user, PlanSamples.Body("Con data", "run", PlanSamples.Valid16(Monday0)));

        var reply = await rig.ComparisonAsync(user, created.Id);

        Assert.Equal(200, reply.Code);
        var weeks = Weeks(reply);
        Assert.Equal(16, weeks.Count);
        Assert.Equal(50, Num(weeks[0], "performedTss"));
        Assert.Equal(0, weeks[0].GetProperty("plannedEntryCount").GetInt32());
        Assert.Equal(300, Num(weeks[0], "plannedTss"));
    }

    [Fact]
    public async Task AnotherUsersPlan_IsA404_NothingIsAskedToAnalytics_AndTheOwnersDataNeverLeaks()
    {
        await using var analytics = Fake(("2026-09-01", 50, 3600));
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var (owner, plan, _, _) = await AppliedAsync(rig, Monday0);
        var calls = analytics.Requests.Count;

        var foreign = await rig.ComparisonAsync(Guid.NewGuid(), plan.Id);
        var unknown = await rig.ComparisonAsync(Guid.NewGuid(), Guid.NewGuid());

        Assert.Equal(404, foreign.Code);
        Assert.Equal("plan-not-found", foreign.ProblemCode);
        Assert.Equal(unknown.Stable, foreign.Stable);
        Assert.Equal(calls, analytics.Requests.Count);
        Assert.Equal(200, (await rig.ComparisonAsync(owner, plan.Id)).Code);
    }
}
