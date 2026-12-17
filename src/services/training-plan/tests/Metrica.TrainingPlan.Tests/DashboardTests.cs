using System.Globalization;
using System.Text.Json;
using Metrica.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using static Metrica.TrainingPlan.Tests.DashboardApi;

namespace Metrica.TrainingPlan.Tests;

/// <summary>Analytics finto per la Dashboard: soglie e zone sintetiche piu' <c>GET /summaries</c> con i totali della settimana richiesta (periodo unico, o nessuno).</summary>
internal static class DashboardAnalytics
{
    public static FakeAnalytics With(string profile, string zones, double tss = 0, double moving = 0, double distance = 0, int count = 0, Func<HttpContext, Task>? summaries = null) =>
        new(async context =>
        {
            switch (context.Request.Path.Value)
            {
                case "/profile":
                    await Json(context, profile);
                    return;
                case "/zones":
                    await Json(context, zones);
                    return;
                case "/summaries":
                    if (summaries is not null)
                    {
                        await summaries(context);
                        return;
                    }

                    var from = DateOnly.ParseExact(context.Request.Query["from"].ToString(), "yyyy-MM-dd", CultureInfo.InvariantCulture);
                    var periods = count == 0 && tss == 0
                        ? string.Empty
                        : string.Create(
                            CultureInfo.InvariantCulture,
                            $$$"""{"start":"{{{from:yyyy-MM-dd}}}","end":"{{{from.AddDays(6):yyyy-MM-dd}}}","total":{"distanceMeters":{{{distance}}},"movingSeconds":{{{moving}}},"tss":{{{tss}}},"activityCount":{{{count}}}}}""");
                    await Json(context, "{\"periods\":[" + periods + "]}");
                    return;
                default:
                    context.Response.StatusCode = 404;
                    return;
            }
        });

    public static FakeAnalytics Full(double tss = 0, double moving = 0, double distance = 0, int count = 0, Func<HttpContext, Task>? summaries = null) =>
        With(SyntheticAnalytics.FullProfile, SyntheticAnalytics.FullZones, tss, moving, distance, count, summaries);

    public static FakeAnalytics NoThresholds(double tss = 0, double moving = 0, double distance = 0, int count = 0) =>
        With(SyntheticAnalytics.Profile(), SyntheticAnalytics.EmptyZones, tss, moving, distance, count);

    /// <summary>Ogni percorso risponde con lo stato dato (guasto totale di analytics).</summary>
    public static FakeAnalytics Failing(int status) => FakeAnalytics.Status(status);

    /// <summary>Ogni percorso resta appeso piu' a lungo del tempo massimo di una chiamata.</summary>
    public static FakeAnalytics Hanging() => new(async context =>
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(8), context.RequestAborted);
        }
        catch (OperationCanceledException)
        {
        }
    });

    private static async Task Json(HttpContext context, string body)
    {
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(body);
    }

    public static IReadOnlyList<SeenRequest> Calls(this FakeAnalytics analytics, string path) => [.. analytics.Requests.Where(r => r.Path == path)];
}

/// <summary>Chiamate e dati preparati per la Dashboard (tutto sintetico).</summary>
internal static class DashboardApi
{
    /// <summary>Oggi del rig: martedi' 2026-09-15; la settimana va da lunedi' 2026-09-14 a domenica 2026-09-20.</summary>
    public static readonly DateOnly Today = CalendarSamples.Today;

    public static readonly DateOnly Monday = Today.AddDays(-1);
    public static readonly DateOnly Sunday = Today.AddDays(5);

    /// <summary>Piano di 6 settimane: base 2, sviluppo 3, taper 1 (senza allenamenti: la lettura non li usa).</summary>
    public static readonly string SixWeekPlan = PlanSamples.Document(
        "run",
        [
            PlanSamples.Meso("base", [PlanSamples.Micro(300), PlanSamples.Micro(300)]),
            PlanSamples.Meso("build", [PlanSamples.Micro(300), PlanSamples.Micro(300), PlanSamples.Micro(300)]),
            PlanSamples.Meso("taper", [PlanSamples.Micro(150)], taperDays: 7),
        ]);

    public static readonly string OneWeekPlan = PlanSamples.Document("run", [PlanSamples.Meso("base", [PlanSamples.Micro(300)])]);

    public static string D(DateOnly day) => CalendarSamples.D(day);

    public static Task<ApiReply> DashboardAsync(this TemplateRig rig, Guid? user, string query = "") => rig.GetAsync(user, "/dashboard" + query);

    public static async Task<JsonElement> OkAsync(this TemplateRig rig, Guid user)
    {
        var reply = await rig.DashboardAsync(user);
        Assert.True(reply.Code == 200, $"GET /dashboard: {reply.Code} {reply.Body}");
        return reply.Json;
    }

    public static bool IsNull(this JsonElement element, string name) => element.GetProperty(name).ValueKind == JsonValueKind.Null;

    public static double Num(this JsonElement element, string name) => element.GetProperty(name).GetDouble();

    public static List<Guid> Ids(this JsonElement list, string name = "id") => [.. list.EnumerateArray().Select(e => e.GetProperty(name).GetGuid())];

    /// <summary>Un fatto di attivita' con durata e distanza scelte; restituisce l'id della riga del fatto.</summary>
    public static async Task<Guid> SeedFactAsync(TimescaleFixture db, Guid user, DateOnly day, double? moving, double? distance, string sport = "run")
    {
        var factId = Guid.NewGuid();
        await TrainingPlanSql.ExecuteAsync(
            db,
            """
            INSERT INTO training_plan.activity_facts (id, user_id, source, external_id, activity_id, sport, start_time, day, moving_seconds, distance_meters, last_event_at)
            VALUES (@id, @u, 'src', @ext, @a, @s, now(), @d, @m, @dist, now())
            """,
            ("id", factId), ("u", user), ("ext", factId.ToString("N")), ("a", Guid.NewGuid()), ("s", sport), ("d", day),
            ("m", (object?)moving ?? DBNull.Value), ("dist", (object?)distance ?? DBNull.Value));
        return factId;
    }

    /// <summary>Abbina (stato <paramref name="state"/>) una voce a un nuovo fatto con durata e distanza date.</summary>
    public static async Task MatchAsync(TimescaleFixture db, Guid user, Guid entry, double? moving, double? distance, string state = "automatic")
    {
        var fact = await SeedFactAsync(db, user, Today, moving, distance);
        await CalendarSql.SeedMatchAsync(db, user, entry, fact, state, 0.9);
    }

    public static Task SeedPlanAsync(
        TimescaleFixture db,
        Guid user,
        DateOnly? startDate,
        string? document = null,
        string name = "Piano",
        DateTimeOffset? createdAt = null,
        Guid? id = null,
        string? goalName = null,
        DateOnly? goalDate = null) =>
        TrainingPlanSql.ExecuteAsync(
            db,
            """
            INSERT INTO training_plan.plans (id, user_id, name, sport, goal_name, goal_date, start_date, document, schema_version, version, created_at, updated_at)
            VALUES (@id, @u, @n, 'run', @gn, @gd, @sd, @doc::jsonb, 1, 3, @c, @c)
            """,
            ("id", id ?? Guid.NewGuid()), ("u", user), ("n", name), ("gn", (object?)goalName ?? DBNull.Value), ("gd", (object?)goalDate ?? DBNull.Value),
            ("sd", (object?)startDate ?? DBNull.Value), ("doc", document ?? SixWeekPlan), ("c", createdAt ?? DateTimeOffset.UtcNow));
}

/// <summary>
/// Dashboard (DEC-021; REQ-011, REQ-021, REQ-028, REQ-036, REQ-039, REQ-043; AC-026 lato servizio): settimana UTC corrente, voci con stato e aderenza, carico pianificato,
/// carico svolto da analytics, aderenza di volume e carico, prossimi 5 allenamenti non svolti e piano attivo. "Oggi" del rig: martedi' 2026-09-15 alle 12:00 UTC.
/// Voce minima: 600 s, 1800 m, TSS pianificato 9,375 con le soglie sintetiche.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Dashboard")]
public sealed class DashboardTests(TimescaleFixture db)
{
    private const double PlannedTss = 9.375;

    private static readonly string[] TopLevel =
        ["today", "week", "analytics", "entries", "plannedLoad", "performedLoad", "performedLoadUnavailableReason", "adherence", "upcoming", "activePlan"];

    // ---------- settimana con voci svolte e future ----------

    [Fact]
    public async Task AWeekWithPerformedMissedPlannedAndFutureEntries_ReportsStatesAdherenceLoadsAndUpcoming()
    {
        await using var analytics = DashboardAnalytics.Full(tss: 42.5, moving: 3600, distance: 12000, count: 2);
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var t0 = new DateTimeOffset(2026, 9, 1, 8, 0, 0, TimeSpan.Zero);
        var matched = await EntrySeed.RunAsync(db, user, Monday, "Svolta");
        await TrainingPlanSql.ExecuteAsync(db, "UPDATE training_plan.calendar_entries SET created_at = @c WHERE id = @i", ("c", t0), ("i", matched));
        var missed = Guid.NewGuid();
        await CalendarSql.SeedEntryAsync(db, user, Monday, "Saltata", id: missed, createdAt: t0.AddMinutes(1));
        var todayEntry = await EntrySeed.RunAsync(db, user, Today, "Oggi");
        var future = await EntrySeed.RunAsync(db, user, Today.AddDays(2), "Giovedi");
        var nextWeek = await EntrySeed.RunAsync(db, user, Today.AddDays(6), "Prossima settimana");
        var lastWeek = await EntrySeed.RunAsync(db, user, Monday.AddDays(-1), "Settimana scorsa");
        await MatchAsync(db, user, matched, 300, 900);

        var reply = await rig.DashboardAsync(user);

        Assert.Equal(200, reply.Code);
        var json = reply.Json;
        Assert.Equal("2026-09-15", json.GetProperty("today").GetString());
        Assert.Equal(("2026-09-14", "2026-09-20"), (json.GetProperty("week").GetProperty("from").GetString(), json.GetProperty("week").GetProperty("to").GetString()));

        var entries = json.GetProperty("entries");
        Assert.Equal([matched, missed, todayEntry, future], entries.Ids());   // giorno, poi creazione, poi id; niente settimana scorsa o prossima
        Assert.Equal(["matched", "missed", "planned", "planned"], entries.EnumerateArray().Select(e => e.GetProperty("state").GetString()));
        Assert.Equal(["automatic", "none", "none", "none"], entries.EnumerateArray().Select(e => e.GetProperty("matchState").GetString()));
        var volume = entries[0].GetProperty("adherence").GetProperty("volume");
        Assert.Equal(0.5, volume.Num("durationRatio"), 9);
        Assert.True(entries[1].IsNull("adherence"));

        var planned = json.GetProperty("plannedLoad");
        Assert.Equal(4, planned.GetProperty("entryCount").GetInt32());
        var week = planned.GetProperty("week");
        Assert.Equal(2400, week.Num("durationSeconds"));
        Assert.Equal(7200, week.Num("distanceMeters"));
        Assert.Equal(4 * PlannedTss, week.Num("loadTss"), 9);
        Assert.False(week.GetProperty("loadPartial").GetBoolean());
        var days = planned.GetProperty("days");
        Assert.Equal(["2026-09-14", "2026-09-15", "2026-09-17"], days.EnumerateArray().Select(d => d.GetProperty("day").GetString()));
        Assert.Equal([2, 1, 1], days.EnumerateArray().Select(d => d.GetProperty("entryCount").GetInt32()));

        var performed = json.GetProperty("performedLoad");
        Assert.Equal(42.5, performed.Num("tss"), 9);
        Assert.Equal(3600, performed.Num("movingSeconds"));
        Assert.Equal(12000, performed.Num("distanceMeters"));
        Assert.Equal(2, performed.GetProperty("activityCount").GetInt32());
        Assert.True(json.IsNull("performedLoadUnavailableReason"));

        var adherence = json.GetProperty("adherence");
        Assert.Equal(1, adherence.GetProperty("matchedEntryCount").GetInt32());
        Assert.Equal(0.5, adherence.GetProperty("volume").Num("durationRatio"), 9);
        Assert.Equal(0.5, adherence.GetProperty("volume").Num("distanceRatio"), 9);
        Assert.Equal(42.5, adherence.GetProperty("load").Num("performedTss"), 9);
        Assert.Equal(4 * PlannedTss, adherence.GetProperty("load").Num("plannedTss"), 9);
        Assert.Equal(42.5 / (4 * PlannedTss), adherence.GetProperty("load").Num("ratio"), 9);
        Assert.True(adherence.IsNull("loadUnavailableReason"));

        Assert.Equal([todayEntry, future, nextWeek], json.GetProperty("upcoming").Ids("entryId"));
        Assert.True(json.GetProperty("analytics").GetProperty("available").GetBoolean());
        Assert.DoesNotContain(lastWeek.ToString(), reply.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("no-store", reply.Headers["Cache-Control"]);
        Assert.Equal(TopLevel.Order(StringComparer.Ordinal), json.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task TheEntryItems_HaveExactlyTheShapeOfTheCalendarList()
    {
        await using var analytics = DashboardAnalytics.Full();
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        await EntrySeed.RunAsync(db, user, Today);

        var dashboard = (await rig.OkAsync(user)).GetProperty("entries")[0];
        var calendar = (await rig.CalendarAsync(user, D(Monday), D(Sunday))).Json.GetProperty("entries")[0];

        Assert.Equal(calendar.EnumerateObject().Select(p => p.Name), dashboard.EnumerateObject().Select(p => p.Name));
        Assert.Equal(calendar.GetRawText(), dashboard.GetRawText());
    }

    [Fact]
    public async Task AnEmptyCalendar_Is200WithZerosNullsAndOneAnalyticsCall()
    {
        await using var analytics = DashboardAnalytics.Full();
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();

        var reply = await rig.DashboardAsync(user);

        Assert.Equal(200, reply.Code);
        var json = reply.Json;
        Assert.Empty(json.GetProperty("entries").EnumerateArray());
        Assert.Empty(json.GetProperty("upcoming").EnumerateArray());
        Assert.True(json.IsNull("activePlan"));
        var planned = json.GetProperty("plannedLoad");
        Assert.Equal(0, planned.GetProperty("entryCount").GetInt32());
        Assert.Empty(planned.GetProperty("days").EnumerateArray());
        foreach (var field in new[] { "durationSeconds", "distanceMeters", "loadTss" })
        {
            Assert.Equal(0, planned.GetProperty("week").Num(field));
        }

        Assert.False(planned.GetProperty("week").GetProperty("loadPartial").GetBoolean());
        var performed = json.GetProperty("performedLoad");
        Assert.Equal((0, 0), (performed.GetProperty("activityCount").GetInt32(), (int)performed.Num("tss")));
        var adherence = json.GetProperty("adherence");
        Assert.Equal(0, adherence.GetProperty("matchedEntryCount").GetInt32());
        Assert.True(adherence.GetProperty("volume").IsNull("durationRatio"));
        Assert.True(adherence.GetProperty("volume").IsNull("distanceRatio"));
        Assert.Equal(0, adherence.GetProperty("load").Num("plannedTss"));
        Assert.True(adherence.GetProperty("load").IsNull("ratio"));
        Assert.Equal(["/summaries"], analytics.Requests.Select(r => r.Path));   // nessuna voce: niente soglie e zone
        Assert.DoesNotContain("NaN", reply.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Infinity", reply.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheVolumeAdherence_SumsTheMatchedEntries_AndIsNullWhenAnyPartIsUnknown()
    {
        await using var analytics = DashboardAnalytics.Full();
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var one = await EntrySeed.RunAsync(db, user, Monday);
        var two = await EntrySeed.RunAsync(db, user, Today);
        await MatchAsync(db, user, one, 300, 900);
        await MatchAsync(db, user, two, 900, 2700, "manual");

        var volume = (await rig.OkAsync(user)).GetProperty("adherence");
        Assert.Equal(2, volume.GetProperty("matchedEntryCount").GetInt32());
        Assert.Equal(1.0, volume.GetProperty("volume").Num("durationRatio"), 9);   // 1200 su 1200
        Assert.Equal(1.0, volume.GetProperty("volume").Num("distanceRatio"), 9);

        var three = await EntrySeed.RunAsync(db, user, Today.AddDays(1));
        await MatchAsync(db, user, three, null, null);   // attivita' senza durata ne' distanza
        var unknown = (await rig.OkAsync(user)).GetProperty("adherence");
        Assert.Equal(3, unknown.GetProperty("matchedEntryCount").GetInt32());
        Assert.True(unknown.GetProperty("volume").IsNull("durationRatio"));
        Assert.True(unknown.GetProperty("volume").IsNull("distanceRatio"));
    }

    // ---------- confini della settimana (UTC) ----------

    [Fact]
    public async Task SundayNight_BelongsToTheOldWeek_AndMondayMidnightStartsTheNewOne()
    {
        await using var analytics = DashboardAnalytics.Full();
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var sunday = await EntrySeed.RunAsync(db, user, Sunday, "Domenica");
        var nextMonday = await EntrySeed.RunAsync(db, user, Sunday.AddDays(1), "Lunedi");
        var thisMonday = await EntrySeed.RunAsync(db, user, Monday, "Lunedi corrente");

        rig.Clock.Advance(new TimeSpan(5, 11, 59, 59));   // domenica 2026-09-20 23:59:59 UTC
        var old = await rig.OkAsync(user);
        Assert.Equal("2026-09-20", old.GetProperty("today").GetString());
        Assert.Equal(("2026-09-14", "2026-09-20"), (old.GetProperty("week").GetProperty("from").GetString(), old.GetProperty("week").GetProperty("to").GetString()));
        Assert.Equal([thisMonday, sunday], old.GetProperty("entries").Ids());
        Assert.Equal([sunday, nextMonday], old.GetProperty("upcoming").Ids("entryId"));

        rig.Clock.Advance(TimeSpan.FromSeconds(1));   // lunedi' 2026-09-21 00:00:00 UTC
        var next = await rig.OkAsync(user);
        Assert.Equal("2026-09-21", next.GetProperty("today").GetString());
        Assert.Equal(("2026-09-21", "2026-09-27"), (next.GetProperty("week").GetProperty("from").GetString(), next.GetProperty("week").GetProperty("to").GetString()));
        Assert.Equal([nextMonday], next.GetProperty("entries").Ids());
        Assert.Equal([nextMonday], next.GetProperty("upcoming").Ids("entryId"));
        Assert.Contains("from=2026-09-21&to=2026-09-21", analytics.Calls("/summaries")[^1].RawQuery, StringComparison.Ordinal);
        Assert.Contains("from=2026-09-14&to=2026-09-20", analytics.Calls("/summaries")[0].RawQuery, StringComparison.Ordinal);
    }

    // ---------- prossimi allenamenti ----------

    [Fact]
    public async Task Upcoming_IsAtMostFive_ExcludesPerformedAndPast_AndIsOrderedByDayCreationAndId()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = new DateTimeOffset(2026, 9, 1, 8, 0, 0, TimeSpan.Zero);
        var past = await EntrySeed.RunAsync(db, user, Today.AddDays(-1), "Passata");
        var performed = await EntrySeed.RunAsync(db, user, Today, "Svolta");
        await MatchAsync(db, user, performed, 600, 1800);
        var far = await EntrySeed.RunAsync(db, user, Today.AddDays(91), "Oltre l'orizzonte");
        var lowId = Guid.Parse("00000000-0000-4000-8000-" + Guid.NewGuid().ToString("N")[..12]);
        var highId = Guid.Parse("ffffffff-0000-4000-8000-" + Guid.NewGuid().ToString("N")[..12]);
        await CalendarSql.SeedEntryAsync(db, user, Today.AddDays(1), "Stesso giorno B", id: highId, createdAt: created);
        await CalendarSql.SeedEntryAsync(db, user, Today.AddDays(1), "Stesso giorno A", id: lowId, createdAt: created);
        var early = Guid.NewGuid();
        await CalendarSql.SeedEntryAsync(db, user, Today.AddDays(1), "Creata prima", id: early, createdAt: created.AddDays(-1));
        var later = new List<Guid>();
        for (var i = 2; i <= 6; i++)
        {
            later.Add(await EntrySeed.RunAsync(db, user, Today.AddDays(i), "Futura " + i));
        }

        var upcoming = (await rig.OkAsync(user)).GetProperty("upcoming");

        Assert.Equal(5, upcoming.GetArrayLength());
        Assert.Equal([early, lowId, highId, later[0], later[1]], upcoming.Ids("entryId"));
        var all = upcoming.Ids("entryId");
        Assert.DoesNotContain(past, all);
        Assert.DoesNotContain(performed, all);
        Assert.DoesNotContain(far, all);
        Assert.Equal(["Creata prima", "Stesso giorno A", "Stesso giorno B", "Futura 2", "Futura 3"], upcoming.EnumerateArray().Select(u => u.GetProperty("title").GetString()));
    }

    [Fact]
    public async Task Upcoming_ItemsCarryDayTitleSportStateAndPlannedTotals_AndAMultisportIsIncludedAsNotMatchable()
    {
        await using var analytics = DashboardAnalytics.Full();
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var run = await EntrySeed.RunAsync(db, user, Today.AddDays(10), "Corsa lontana");
        var multisport = await EntrySeed.MultisportAsync(db, user, Today.AddDays(3), "Triathlon");
        var dissolvedEntry = await EntrySeed.RunAsync(db, user, Today.AddDays(4), "Sciolta");
        var fact = await SeedFactAsync(db, user, Today, 600, 1800);
        await CalendarSql.SeedMatchAsync(db, user, dissolvedEntry, fact, "dissolved");

        var upcoming = (await rig.OkAsync(user)).GetProperty("upcoming");

        Assert.Equal([multisport, dissolvedEntry, run], upcoming.Ids("entryId"));
        var first = upcoming[0];
        Assert.Equal(["day", "entryId", "planned", "sport", "state", "title"], first.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("notMatchable", first.GetProperty("state").GetString());
        Assert.Equal("multisport", first.GetProperty("sport").GetString());
        Assert.Equal("planned", upcoming[1].GetProperty("state").GetString());
        Assert.Equal("2026-09-25", upcoming[2].GetProperty("day").GetString());
        var planned = upcoming[2].GetProperty("planned");
        Assert.Equal((600, 1800), (planned.Num("durationSeconds"), planned.Num("distanceMeters")));
        Assert.Equal(PlannedTss, planned.Num("loadTss"), 9);
    }

    [Fact]
    public async Task Upcoming_IncludesAnEntryWhoseMatchedActivityIsATombstone()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Today, "Attivita rimossa");
        var live = await EntrySeed.RunAsync(db, user, Today.AddDays(1), "Attivita viva");
        var tombstone = await SeedFactAsync(db, user, Today, 600, 1800);
        await CalendarSql.SeedMatchAsync(db, user, entry, tombstone, "automatic", 0.9);
        await TrainingPlanSql.ExecuteAsync(db, "UPDATE training_plan.activity_facts SET deleted_at = now() WHERE id = @f", ("f", tombstone));
        await MatchAsync(db, user, live, 600, 1800);

        var json = await rig.OkAsync(user);

        Assert.Equal([entry], json.GetProperty("upcoming").Ids("entryId"));   // lapide = non abbinata; l'abbinamento su attivita' viva resta escluso
    }

    [Fact]
    public async Task ActivePlan_ANewerPlanWhoseDocumentIsShorterThanTheWindow_DoesNotHideAnOlderOneContainingToday()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var older = Guid.NewGuid();
        await SeedPlanAsync(db, user, DateOnly.Parse("2026-09-07"), id: older);
        await SeedPlanAsync(db, user, DateOnly.Parse("2026-09-08"), OneWeekPlan);   // piu' recente ma finito il 09-14

        Assert.Equal(older, (await rig.OkAsync(user)).GetProperty("activePlan").GetProperty("id").GetGuid());
    }

    // ---------- piano attivo ----------

    [Fact]
    public async Task ActivePlan_IsTheOneWithTheMostRecentStartDate_AmongSeveralCandidates()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var older = Guid.NewGuid();
        var newer = Guid.NewGuid();
        await SeedPlanAsync(db, user, DateOnly.Parse("2026-09-07"), id: older, name: "Meno recente");
        await SeedPlanAsync(db, user, DateOnly.Parse("2026-09-14"), id: newer, name: "Piu recente", createdAt: DateTimeOffset.UtcNow.AddDays(-30));
        await SeedPlanAsync(db, user, DateOnly.Parse("2026-09-16"), name: "Domani");   // non ancora iniziato

        var plan = (await rig.OkAsync(user)).GetProperty("activePlan");

        Assert.Equal(newer, plan.GetProperty("id").GetGuid());
        Assert.Equal("Piu recente", plan.GetProperty("name").GetString());
    }

    [Fact]
    public async Task ActivePlan_WithTheSameStartDate_TheMostRecentlyCreatedWins_ThenTheLowestId()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var early = Guid.NewGuid();
        var late = Guid.NewGuid();
        await SeedPlanAsync(db, user, DateOnly.Parse("2026-09-14"), id: early, createdAt: new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero));
        await SeedPlanAsync(db, user, DateOnly.Parse("2026-09-14"), id: late, createdAt: new DateTimeOffset(2026, 8, 2, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(late, (await rig.OkAsync(user)).GetProperty("activePlan").GetProperty("id").GetGuid());

        var other = Guid.NewGuid();
        var lowId = Guid.Parse("00000000-0000-4000-8000-" + Guid.NewGuid().ToString("N")[..12]);
        var highId = Guid.Parse("ffffffff-0000-4000-8000-" + Guid.NewGuid().ToString("N")[..12]);
        var same = new DateTimeOffset(2026, 8, 3, 0, 0, 0, TimeSpan.Zero);
        await SeedPlanAsync(db, other, DateOnly.Parse("2026-09-14"), id: highId, createdAt: same);
        await SeedPlanAsync(db, other, DateOnly.Parse("2026-09-14"), id: lowId, createdAt: same);
        Assert.Equal(lowId, (await rig.OkAsync(other)).GetProperty("activePlan").GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task ActivePlan_IsNull_ForNoPlan_NotYetStarted_EndedYesterday_OrWithoutStartDate()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var none = Guid.NewGuid();
        Assert.True((await rig.OkAsync(none)).IsNull("activePlan"));

        var user = Guid.NewGuid();
        await SeedPlanAsync(db, user, DateOnly.Parse("2026-09-16"), name: "Parte domani");
        await SeedPlanAsync(db, user, DateOnly.Parse("2026-09-08"), OneWeekPlan, "Finito ieri");   // 09-08..09-14
        await SeedPlanAsync(db, user, null, name: "Mai applicato");

        Assert.True((await rig.OkAsync(user)).IsNull("activePlan"));
    }

    [Fact]
    public async Task ActivePlan_WindowIncludesTheFirstAndTheLastDay()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var first = Guid.NewGuid();
        var last = Guid.NewGuid();
        var firstPlan = Guid.NewGuid();
        var lastPlan = Guid.NewGuid();
        await SeedPlanAsync(db, first, Today, id: firstPlan);               // oggi e' il primo giorno
        await SeedPlanAsync(db, last, Today.AddDays(-6), OneWeekPlan, id: lastPlan);   // oggi e' l'ultimo giorno

        var firstJson = (await rig.OkAsync(first)).GetProperty("activePlan");
        var lastJson = (await rig.OkAsync(last)).GetProperty("activePlan");

        Assert.Equal(firstPlan, firstJson.GetProperty("id").GetGuid());
        Assert.Equal(1, firstJson.GetProperty("weekNumber").GetInt32());
        Assert.Equal(lastPlan, lastJson.GetProperty("id").GetGuid());
        Assert.Equal(1, lastJson.GetProperty("weekNumber").GetInt32());
        Assert.Equal("2026-09-15", lastJson.GetProperty("endDate").GetString());
    }

    [Fact]
    public async Task ActivePlan_ReportsWeekNumberTotalWeeksPhaseEndDateGoalAndVersion()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var id = Guid.NewGuid();
        await SeedPlanAsync(db, user, DateOnly.Parse("2026-08-31"), id: id, name: "Mezza", goalName: "Gara sintetica", goalDate: DateOnly.Parse("2026-10-11"));

        var plan = (await rig.OkAsync(user)).GetProperty("activePlan");

        Assert.Equal(
            ["currentPhase", "endDate", "goalDate", "goalName", "id", "name", "startDate", "totalWeeks", "version", "weekNumber"],
            plan.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(id, plan.GetProperty("id").GetGuid());
        Assert.Equal("Mezza", plan.GetProperty("name").GetString());
        Assert.Equal("Gara sintetica", plan.GetProperty("goalName").GetString());
        Assert.Equal("2026-10-11", plan.GetProperty("goalDate").GetString());
        Assert.Equal("2026-08-31", plan.GetProperty("startDate").GetString());
        Assert.Equal("2026-10-11", plan.GetProperty("endDate").GetString());   // 6 settimane: ultimo giorno incluso
        Assert.Equal(3, plan.GetProperty("weekNumber").GetInt32());            // 08-31 + 14 giorni = 09-14: terza settimana
        Assert.Equal(6, plan.GetProperty("totalWeeks").GetInt32());
        Assert.Equal("build", plan.GetProperty("currentPhase").GetString());
        Assert.Equal(3, plan.GetProperty("version").GetInt32());

        rig.Clock.Advance(TimeSpan.FromDays(27));   // 2026-10-12: il piano e' finito ieri
        Assert.True((await rig.OkAsync(user)).IsNull("activePlan"));
        rig.Clock.Advance(TimeSpan.FromDays(-1));   // 2026-10-11, ultima settimana: taper
        var last = (await rig.OkAsync(user)).GetProperty("activePlan");
        Assert.Equal((6, "taper"), (last.GetProperty("weekNumber").GetInt32(), last.GetProperty("currentPhase").GetString()));
    }

    [Fact]
    public async Task ActivePlan_WithAGoalLessPlan_HasNullGoalFields()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        await SeedPlanAsync(db, user, Monday);

        var plan = (await rig.OkAsync(user)).GetProperty("activePlan");

        Assert.True(plan.IsNull("goalName"));
        Assert.True(plan.IsNull("goalDate"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"schemaVersion\":1,\"sport\":\"run\",\"mesocycles\":\"x\"}")]
    [InlineData("{\"schemaVersion\":1,\"sport\":\"ride\",\"mesocycles\":[]}")]
    public async Task ACorruptPlanDocument_DegradesToNoActivePlan_Not500_AndTheRestOfTheDashboardIsIntact(string corrupt)
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Today);
        await SeedPlanAsync(db, user, Monday, corrupt, "Segreto");

        var reply = await rig.DashboardAsync(user);

        Assert.Equal(200, reply.Code);
        Assert.True(reply.Json.IsNull("activePlan"));
        Assert.Equal([entry], reply.Json.GetProperty("entries").Ids());
        Assert.DoesNotContain("Segreto", reply.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACorruptCandidate_IsSkipped_AnOlderReadablePlanContainingTodayStaysActive()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var good = Guid.NewGuid();
        await SeedPlanAsync(db, user, DateOnly.Parse("2026-09-07"), id: good);
        await SeedPlanAsync(db, user, Monday, "{}");

        Assert.Equal(good, (await rig.OkAsync(user)).GetProperty("activePlan").GetProperty("id").GetGuid());
    }

    // ---------- analytics non disponibile ----------

    [Fact]
    public async Task WhenThresholdsAreMissing_PlannedTssIsPartial_TheLoadAdherenceSaysSo_AndVolumeStays()
    {
        await using var analytics = DashboardAnalytics.NoThresholds(tss: 30, moving: 3600, distance: 9000, count: 1);
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Monday);
        await MatchAsync(db, user, entry, 300, 900);

        var json = await rig.OkAsync(user);

        var week = json.GetProperty("plannedLoad").GetProperty("week");
        Assert.True(week.IsNull("loadTss"));
        Assert.True(week.GetProperty("loadPartial").GetBoolean());
        Assert.Equal(600, week.Num("durationSeconds"));
        Assert.Equal(30, json.GetProperty("performedLoad").Num("tss"));
        var adherence = json.GetProperty("adherence");
        Assert.True(adherence.IsNull("load"));
        Assert.Equal("thresholds-missing", adherence.GetProperty("loadUnavailableReason").GetString());
        Assert.Equal(0.5, adherence.GetProperty("volume").Num("durationRatio"), 9);
        Assert.True(json.GetProperty("analytics").GetProperty("available").GetBoolean());
    }

    [Fact]
    public async Task WhenAnOpenStepMakesThePlannedLoadUnknown_TheReasonIsPlannedLoadUnavailable()
    {
        await using var analytics = DashboardAnalytics.Full(tss: 10, count: 1);
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        const string open = """{"schemaVersion":1,"sport":"run","nodes":[{"type":"step","kind":"work","duration":{"kind":"open"}}]}""";
        await CalendarSql.SeedEntryAsync(db, user, Today, "Aperta", "run", open);

        var adherence = (await rig.OkAsync(user)).GetProperty("adherence");

        Assert.True(adherence.IsNull("load"));
        Assert.Equal("planned-load-unavailable", adherence.GetProperty("loadUnavailableReason").GetString());
    }

    [Theory]
    [InlineData(500, "server-error")]
    [InlineData(503, "server-error")]
    [InlineData(401, "unauthorized")]
    [InlineData(403, "unauthorized")]
    [InlineData(404, "not-found")]
    [InlineData(400, "bad-request")]
    public async Task WhenAnalyticsFailsEntirely_TheDashboardIs200_WithTheReasons_NeverA5xx(int status, string reason)
    {
        await using var analytics = DashboardAnalytics.Failing(status);
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Today);
        await MatchAsync(db, user, entry, 300, 900);

        var reply = await rig.DashboardAsync(user);

        Assert.Equal(200, reply.Code);
        var json = reply.Json;
        Assert.True(json.IsNull("performedLoad"));
        Assert.Equal(reason, json.GetProperty("performedLoadUnavailableReason").GetString());
        Assert.False(json.GetProperty("analytics").GetProperty("available").GetBoolean());
        Assert.Equal(reason, json.GetProperty("analytics").GetProperty("reason").GetString());
        Assert.True(json.GetProperty("plannedLoad").GetProperty("week").IsNull("loadTss"));
        Assert.Equal(600, json.GetProperty("plannedLoad").GetProperty("week").Num("durationSeconds"));
        Assert.True(json.GetProperty("adherence").IsNull("load"));
        Assert.Equal(reason, json.GetProperty("adherence").GetProperty("loadUnavailableReason").GetString());
        Assert.Equal(0.5, json.GetProperty("adherence").GetProperty("volume").Num("durationRatio"), 9);
        Assert.Equal(1, json.GetProperty("entries").GetArrayLength());
    }

    [Fact]
    public async Task WhenOnlyTheSummariesFail_PlannedValuesStay_AndTheLoadAdherenceTakesTheSummariesReason()
    {
        await using var analytics = DashboardAnalytics.Full(summaries: context =>
        {
            context.Response.StatusCode = 500;
            return Task.CompletedTask;
        });
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        await EntrySeed.RunAsync(db, user, Today);

        var json = await rig.OkAsync(user);

        Assert.True(json.IsNull("performedLoad"));
        Assert.Equal("server-error", json.GetProperty("performedLoadUnavailableReason").GetString());
        Assert.Equal(PlannedTss, json.GetProperty("plannedLoad").GetProperty("week").Num("loadTss"), 9);
        Assert.True(json.GetProperty("analytics").GetProperty("available").GetBoolean());
        Assert.Equal("server-error", json.GetProperty("adherence").GetProperty("loadUnavailableReason").GetString());
    }

    [Fact]
    public async Task WhenTheSummariesAreGarbage_TheReasonIsInvalidResponse()
    {
        await using var analytics = DashboardAnalytics.Full(summaries: async context =>
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("{broken");
        });
        await using var rig = await TemplateRig.StartAsync(db, analytics);

        var json = await rig.OkAsync(Guid.NewGuid());

        Assert.Equal("invalid-response", json.GetProperty("performedLoadUnavailableReason").GetString());
    }

    [Fact]
    public async Task WhenAnalyticsIsDown_TheReasonIsNetwork()
    {
        await using var rig = await TemplateRig.StartAsync(db);   // porta chiusa
        var user = Guid.NewGuid();
        await EntrySeed.RunAsync(db, user, Today);

        var json = await rig.OkAsync(user);

        Assert.Equal("network", json.GetProperty("performedLoadUnavailableReason").GetString());
        Assert.Equal("network", json.GetProperty("analytics").GetProperty("reason").GetString());
        Assert.Equal(1, json.GetProperty("entries").GetArrayLength());
    }

    [Fact]
    public async Task WhenAnalyticsIsSlow_TheDashboardTimesOut_With200AndTheReason_WithinTheBudget()
    {
        await using var analytics = DashboardAnalytics.Hanging();
        await using var rig = await TemplateRig.StartAsync(db, analytics, extraSettings: new Dictionary<string, string?> { ["Analytics:TimeoutSeconds"] = "0.5" });
        var user = Guid.NewGuid();
        await EntrySeed.RunAsync(db, user, Today);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var reply = await rig.DashboardAsync(user);
        stopwatch.Stop();

        Assert.Equal(200, reply.Code);
        Assert.Equal("timeout", reply.Json.GetProperty("performedLoadUnavailableReason").GetString());
        Assert.Equal("timeout", reply.Json.GetProperty("analytics").GetProperty("reason").GetString());
        Assert.Equal("timeout", reply.Json.GetProperty("adherence").GetProperty("loadUnavailableReason").GetString());
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4), $"le chiamate sono parallele: risposta troppo lenta ({stopwatch.Elapsed})");
    }

    // ---------- chiamate ad analytics e comandi SQL ----------

    [Fact]
    public async Task AnalyticsCallsAreBounded_OneProfileOneZonesOneSummaries_NeverPerEntry_WithTheCallersToken()
    {
        await using var analytics = DashboardAnalytics.Full(tss: 20, count: 1);
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        for (var i = 0; i < 30; i++)
        {
            var entry = await EntrySeed.RunAsync(db, user, Monday.AddDays(i % 7), "Voce " + i);
            if (i % 2 == 0)
            {
                await MatchAsync(db, user, entry, 300, 900);
            }
        }

        var reply = await rig.DashboardAsync(user);

        Assert.Equal(200, reply.Code);
        Assert.Equal(30, reply.Json.GetProperty("entries").GetArrayLength());
        Assert.Equal(["/profile", "/summaries", "/zones"], analytics.Requests.Select(r => r.Path).Order(StringComparer.Ordinal));
        Assert.Empty(analytics.Calls("/activities/load"));   // la fonte del svolto sono i riepiloghi: nessun batch, nessun id
        Assert.All(analytics.Requests, r => Assert.Equal("Bearer " + rig.LastToken, r.Header("Authorization")));
        Assert.Contains("period=week&from=2026-09-14&to=2026-09-15", analytics.Calls("/summaries")[0].RawQuery, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheDashboard_ReadsWithAConstantNumberOfSqlCommands_NotOnePerEntryOrPlan()
    {
        var logs = new CapturingLogs();
        await using var analytics = DashboardAnalytics.Full();
        await using var rig = await TemplateRig.StartAsync(db, analytics, logs, traceLogs: true);
        var user = Guid.NewGuid();
        for (var i = 0; i < 40; i++)
        {
            var entry = await EntrySeed.RunAsync(db, user, Today.AddDays(i % 20 - 5), "Voce " + i);
            if (i % 3 == 0)
            {
                await MatchAsync(db, user, entry, 300, 900);
            }
        }

        for (var i = 0; i < 6; i++)
        {
            await SeedPlanAsync(db, user, Monday.AddDays(-i));
        }

        static int Commands(CapturingLogs captured) =>
            captured.Entries.Count(e => e.StartsWith("Microsoft.EntityFrameworkCore.Database.Command|Executed DbCommand", StringComparison.Ordinal));

        var before = Commands(logs);
        var reply = await rig.DashboardAsync(user);

        Assert.Equal(200, reply.Code);
        Assert.Equal(3, Commands(logs) - before);   // voci della settimana, prossimi allenamenti, piani candidati
    }

    // ---------- determinismo, forma e isolamento ----------

    [Fact]
    public async Task TheSameState_GivesTheSameBody_AndUnknownQueryParametersChangeNothing()
    {
        await using var analytics = DashboardAnalytics.Full(tss: 12, moving: 100, distance: 100, count: 1);
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        await EntrySeed.RunAsync(db, user, Today);
        await SeedPlanAsync(db, user, Monday);
        var other = Guid.NewGuid();
        await EntrySeed.RunAsync(db, other, Today, "Altrui");

        var first = await rig.DashboardAsync(user);
        var second = await rig.DashboardAsync(user);
        var withQuery = await rig.DashboardAsync(user, $"?userId={other}&from=2020-01-01&to=2030-01-01&day=2026-01-01");

        Assert.Equal(first.Stable, second.Stable);
        Assert.Equal(first.Stable, withQuery.Stable);
        Assert.DoesNotContain("Altrui", withQuery.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnotherUsersEntriesPlansAndMatches_NeverAppear_AndTheUserComesOnlyFromTheToken()
    {
        await using var analytics = DashboardAnalytics.Full();
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var owner = Guid.NewGuid();
        var intruder = Guid.NewGuid();
        const string secret = "TitoloSegretoD7K";
        var entry = await EntrySeed.RunAsync(db, owner, Today, secret);
        await EntrySeed.RunAsync(db, owner, Today.AddDays(3), secret + "2");
        await MatchAsync(db, owner, entry, 600, 1800);
        await SeedPlanAsync(db, owner, Monday, name: secret + "Piano");
        var mine = await EntrySeed.RunAsync(db, intruder, Today, "Mia");

        var theirs = await rig.DashboardAsync(intruder);
        var ownerView = await rig.DashboardAsync(owner);

        Assert.Equal(200, theirs.Code);
        Assert.Equal([mine], theirs.Json.GetProperty("entries").Ids());
        Assert.Equal([mine], theirs.Json.GetProperty("upcoming").Ids("entryId"));
        Assert.True(theirs.Json.IsNull("activePlan"));
        Assert.Equal(0, theirs.Json.GetProperty("adherence").GetProperty("matchedEntryCount").GetInt32());
        Assert.DoesNotContain(secret, theirs.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(owner.ToString(), theirs.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, ownerView.Json.GetProperty("entries").GetArrayLength());
        Assert.Equal(1, ownerView.Json.GetProperty("adherence").GetProperty("matchedEntryCount").GetInt32());
        Assert.Equal(secret + "Piano", ownerView.Json.GetProperty("activePlan").GetProperty("name").GetString());
    }

    [Fact]
    public async Task TheBody_NeverLeaksTheUserIdTheDocumentOrInternalFields()
    {
        await using var analytics = DashboardAnalytics.Full();
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Today);
        await MatchAsync(db, user, entry, 600, 1800);
        await SeedPlanAsync(db, user, Monday);

        var reply = await rig.DashboardAsync(user);

        Assert.DoesNotContain(user.ToString(), reply.Body, StringComparison.OrdinalIgnoreCase);
        foreach (var internalField in new[] { "userId", "user_id", "\"document\"", "activityFactId", "activity_fact", "\"nodes\"", "schemaVersion" })
        {
            Assert.DoesNotContain(internalField, reply.Body, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("NaN", reply.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Infinity", reply.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutAValidToken_TheDashboardIs401()
    {
        await using var rig = await TemplateRig.StartAsync(db);

        Assert.Equal(401, (await rig.DashboardAsync(null)).Code);
        Assert.Equal(401, (await rig.SendAsync(Guid.NewGuid(), HttpMethod.Get, "/dashboard", audience: "metrica-analytics")).Code);
    }

    [Fact]
    public async Task AnEntryWhoseStoredDocumentCannotBeRead_Is500StoredDocumentInvalid_WithoutData()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        await CalendarSql.SeedEntryAsync(db, user, Today, "Segreto", document: "{}");

        var reply = await rig.DashboardAsync(user);

        Assert.Equal(500, reply.Code);
        Assert.Equal("stored-document-invalid", reply.ProblemCode);
        Assert.DoesNotContain("Segreto", reply.Body, StringComparison.Ordinal);
    }

    // ---------- privacy ----------

    [Fact]
    public async Task NoTitleIdentifierOrValue_OfTheDashboard_EverReachesTheLogs()
    {
        var logs = new CapturingLogs();
        await using var analytics = DashboardAnalytics.Full(tss: 123.456, moving: 7777, distance: 8888, count: 1);
        await using var rig = await TemplateRig.StartAsync(db, analytics, logs, traceLogs: true);
        var user = Guid.NewGuid();
        const string secret = "TitoloSegretoQ9W";
        var entry = await EntrySeed.RunAsync(db, user, Today, secret);
        await MatchAsync(db, user, entry, 300, 900);
        var plan = Guid.NewGuid();
        await SeedPlanAsync(db, user, Monday, name: secret + "Piano", id: plan, goalName: secret + "Gara");
        await SeedPlanAsync(db, user, Monday.AddDays(-1), "{}", secret + "Rotto");

        await rig.DashboardAsync(user);
        await rig.DashboardAsync(user, "?x=" + secret);
        rig.Clock.Advance(TimeSpan.FromDays(1));
        await rig.DashboardAsync(user);

        Assert.NotEmpty(logs.Entries);
        foreach (var line in logs.Entries)
        {
            Assert.DoesNotContain(secret, line, StringComparison.Ordinal);
            Assert.DoesNotContain(entry.ToString(), line, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(plan.ToString(), line, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(user.ToString(), line, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("123.456", line, StringComparison.Ordinal);
        }
    }
}
