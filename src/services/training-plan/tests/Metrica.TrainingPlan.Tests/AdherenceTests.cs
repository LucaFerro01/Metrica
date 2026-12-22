using System.Text.Json;
using Metrica.Contracts;
using Metrica.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using static Metrica.TrainingPlan.Tests.ActivityEvents;
using static Metrica.TrainingPlan.Tests.MatchApi;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Aderenza di un abbinamento (REQ-011, REQ-028; AC-013, AC-018; DEC-001): volume (durata e distanza svolte su pianificate), carico (TSS svolto dal batch di
/// <c>analytics</c> con il token dell'utente su TSS pianificato con le sue soglie), degradazione dichiarata con un codice stabile, una sola chiamata al batch
/// per richiesta e nessun 500 per un guasto di analytics. Piu' i campi aggiunti a <c>GET /calendar</c> (stato dell'abbinamento e riepilogo di volume).
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "MatchApi")]
public sealed class AdherenceTests(TimescaleFixture db)
{
    private static readonly DateOnly Day = ActivityEvents.Day;

    /// <summary>Voce minima (600 s, 1800 m, 3 m/s): con la soglia sintetica di 4,0 m/s il TSS pianificato e' 9,375.</summary>
    private const double PlannedTss = 9.375;

    private const string OpenStepDocument = """{"schemaVersion":1,"sport":"run","nodes":[{"type":"step","kind":"work","duration":{"kind":"open"}}]}""";
    private const string ZeroDocument = """{"schemaVersion":1,"sport":"run","nodes":[{"type":"step","kind":"work","duration":{"kind":"time","value":0},"absolute":{"unit":"m/s","min":3.0,"max":3.0}}]}""";

    /// <summary>Abbina a mano l'attivita' alla voce (versione 1) e restituisce l'id dell'attivita'.</summary>
    private async Task<(Guid Entry, Guid Activity)> MatchedAsync(
        TemplateRig rig, Guid user, double moving = 300, double distance = 900, string document = TemplateSamples.MinimalDocument)
    {
        var entry = Guid.NewGuid();
        await CalendarSql.SeedEntryAsync(db, user, Day, "Corsa", "run", document, entry);
        var activity = await FarActivityAsync(db, user, "ext-" + entry.ToString("N"), moving: moving, distance: distance);
        var put = await rig.PutMatchAsync(user, entry, Body(activity), Etag(1));
        Assert.Equal(200, put.Code);
        return (entry, activity);
    }

    private static JsonElement Adherence(ApiReply reply) => reply.Json.GetProperty("adherence");

    private static void AssertNull(JsonElement element) => Assert.Equal(JsonValueKind.Null, element.ValueKind);

    // ---------- volume ----------

    [Fact]
    public async Task Volume_IsPerformedOverPlanned_ForDurationAndDistance_WithoutACap()
    {
        await using var analytics = MatchAnalytics.Full();
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var (half, _) = await MatchedAsync(rig, user, moving: 300, distance: 900);
        var (over, _) = await MatchedAsync(rig, user, moving: 900, distance: 2700);

        var volumeHalf = Adherence(await rig.GetMatchAsync(user, half)).GetProperty("volume");
        var volumeOver = Adherence(await rig.GetMatchAsync(user, over)).GetProperty("volume");

        Assert.Equal(0.5, volumeHalf.GetProperty("durationRatio").GetDouble(), 9);
        Assert.Equal(0.5, volumeHalf.GetProperty("distanceRatio").GetDouble(), 9);
        Assert.Equal(1.5, volumeOver.GetProperty("durationRatio").GetDouble(), 9);
        Assert.Equal(1.5, volumeOver.GetProperty("distanceRatio").GetDouble(), 9);
    }

    [Fact]
    public async Task Volume_UsesThePlannedTotalsOfTheMatching_EvenWhenAnalyticsIsDown()
    {
        await using var rig = await TemplateRig.StartAsync(db);   // nessun analytics: porta chiusa
        var user = Guid.NewGuid();
        var (entry, _) = await MatchedAsync(rig, user, moving: 300, distance: 900);

        var reply = await rig.GetMatchAsync(user, entry);

        Assert.Equal(200, reply.Code);
        Assert.Equal(0.5, Adherence(reply).GetProperty("volume").GetProperty("durationRatio").GetDouble(), 9);
        AssertNull(Adherence(reply).GetProperty("load"));
        Assert.Equal("network", Adherence(reply).Str("loadUnavailableReason"));
    }

    [Fact]
    public async Task ARatioWithAnUnknownOrZeroPlannedPart_IsNull_NeverNaNOrInfinity()
    {
        await using var analytics = MatchAnalytics.Full();
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var (open, _) = await MatchedAsync(rig, user, document: OpenStepDocument);
        var (zero, _) = await MatchedAsync(rig, user, document: ZeroDocument);

        foreach (var entry in new[] { open, zero })
        {
            var reply = await rig.GetMatchAsync(user, entry);

            Assert.Equal(200, reply.Code);
            var volume = Adherence(reply).GetProperty("volume");
            AssertNull(volume.GetProperty("durationRatio"));
            Assert.DoesNotContain("NaN", reply.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("Infinity", reply.Body, StringComparison.Ordinal);
        }

        // Distanza: durata zero a 3 m/s = distanza pianificata zero.
        var (noDistance, _) = await MatchedAsync(rig, user, document: ZeroDocument);
        AssertNull(Adherence(await rig.GetMatchAsync(user, noDistance)).GetProperty("volume").GetProperty("distanceRatio"));
    }

    [Fact]
    public async Task ARatioWithAnUnknownPerformedPart_IsNull()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var (_, activity) = await CalendarSql.SeedFactAsync(db, user, Day);   // fatto senza durata ne' distanza
        await rig.PutMatchAsync(user, entry, Body(activity), Etag(1));
        Assert.Equal(1, await MatchData.CountAsync(db, "matches", user));

        var volume = Adherence(await rig.GetMatchAsync(user, entry)).GetProperty("volume");

        AssertNull(volume.GetProperty("durationRatio"));
        AssertNull(volume.GetProperty("distanceRatio"));
    }

    // ---------- carico ----------

    [Fact]
    public async Task Load_IsPerformedTssFromTheBatchOverThePlannedTssWithTheAthletesThresholds_OneCallWithTheCallersToken()
    {
        var activityHolder = new Dictionary<Guid, double>();
        await using var analytics = MatchAnalytics.Full(activityHolder);
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var (entry, activity) = await MatchedAsync(rig, user);
        activityHolder[activity] = 18.75;
        var before = analytics.Requests.Count;

        var reply = await rig.GetMatchAsync(user, entry);

        var load = Adherence(reply).GetProperty("load");
        Assert.Equal(18.75, load.GetProperty("performedTss").GetDouble(), 9);
        Assert.Equal(PlannedTss, load.GetProperty("plannedTss").GetDouble(), 9);
        Assert.Equal(2.0, load.GetProperty("ratio").GetDouble(), 9);
        AssertNull(Adherence(reply).GetProperty("loadUnavailableReason"));
        var calls = analytics.Requests.Skip(before).ToList();
        Assert.Equal(["/activities/load", "/profile", "/zones"], calls.Select(c => c.Path).Order(StringComparer.Ordinal));   // una chiamata per dato, mai una per attivita'
        var loadCall = Assert.Single(calls, c => c.Path == "/activities/load");
        Assert.Equal($"?ids={activity}", loadCall.RawQuery);
        Assert.Equal("Bearer " + rig.LastToken, loadCall.Header("Authorization"));
        Assert.All(calls, c => Assert.Equal("Bearer " + rig.LastToken, c.Header("Authorization")));
    }

    [Fact]
    public async Task Load_ForAZeroLengthPlannedStep_NeverProducesNaNOrInfinity_AndSaysWhyTheLoadIsMissing()
    {
        var tss = new Dictionary<Guid, double>();
        await using var analytics = MatchAnalytics.Full(tss);
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var (entry, activity) = await MatchedAsync(rig, user, document: ZeroDocument);
        tss[activity] = 30;

        var reply = await rig.GetMatchAsync(user, entry);

        Assert.Equal(200, reply.Code);
        Assert.DoesNotContain("Infinity", reply.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("NaN", reply.Body, StringComparison.Ordinal);
        AssertNull(Adherence(reply).GetProperty("load"));
        Assert.Equal("planned-load-unavailable", Adherence(reply).Str("loadUnavailableReason"));
    }

    [Fact]
    public async Task Ac018_AnAthleteWithoutThresholds_GetsOnlyTheVolume_AndTheReason_WithoutCallingTheLoadBatch()
    {
        await using var analytics = MatchAnalytics.NoThresholds();
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var (entry, _) = await MatchedAsync(rig, user, moving: 300, distance: 900);

        var reply = await rig.GetMatchAsync(user, entry);

        Assert.Equal(200, reply.Code);
        var adherence = Adherence(reply);
        Assert.Equal(0.5, adherence.GetProperty("volume").GetProperty("durationRatio").GetDouble(), 9);
        AssertNull(adherence.GetProperty("load"));
        Assert.Equal("thresholds-missing", adherence.Str("loadUnavailableReason"));
        Assert.Empty(analytics.LoadCalls());   // senza TSS pianificato il TSS svolto non serve
    }

    [Fact]
    public async Task Load_WhenTheActivityLoadIsNotComputedYet_IsOmitted_WithNotComputed()
    {
        await using var analytics = MatchAnalytics.Full();   // il batch non conosce l'attivita'
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var (entry, _) = await MatchedAsync(rig, user);

        var adherence = Adherence(await rig.GetMatchAsync(user, entry));

        AssertNull(adherence.GetProperty("load"));
        Assert.Equal("not-computed", adherence.Str("loadUnavailableReason"));
        Assert.Equal(0.5, adherence.GetProperty("volume").GetProperty("durationRatio").GetDouble(), 9);
    }

    [Fact]
    public async Task Load_WhenThePlannedLoadCannotBeComputedForOtherReasons_SaysSo()
    {
        await using var analytics = MatchAnalytics.Full();
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var (entry, _) = await MatchedAsync(rig, user, document: OpenStepDocument);

        var adherence = Adherence(await rig.GetMatchAsync(user, entry));

        AssertNull(adherence.GetProperty("load"));
        Assert.Equal("planned-load-unavailable", adherence.Str("loadUnavailableReason"));
        Assert.Empty(analytics.LoadCalls());
    }

    [Theory]
    [InlineData(500, "server-error")]
    [InlineData(503, "server-error")]
    [InlineData(401, "unauthorized")]
    [InlineData(403, "unauthorized")]
    [InlineData(404, "not-found")]
    [InlineData(400, "bad-request")]
    public async Task Load_WhenTheBatchFails_TheAdherenceDegradesToVolume_NeverA5xx(int status, string reason)
    {
        await using var analytics = MatchAnalytics.Full(loadHandler: context =>
        {
            context.Response.StatusCode = status;
            return Task.CompletedTask;
        });
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var (entry, _) = await MatchedAsync(rig, user);

        var reply = await rig.GetMatchAsync(user, entry);

        Assert.Equal(200, reply.Code);
        Assert.Equal(reason, Adherence(reply).Str("loadUnavailableReason"));
        AssertNull(Adherence(reply).GetProperty("load"));
        Assert.Equal(0.5, Adherence(reply).GetProperty("volume").GetProperty("durationRatio").GetDouble(), 9);
    }

    [Fact]
    public async Task Load_WhenTheBatchReturnsGarbage_IsInvalidResponse()
    {
        await using var analytics = MatchAnalytics.Full(loadHandler: async context =>
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("{\"not\":\"a list\"}");
        });
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var (entry, _) = await MatchedAsync(rig, user);

        var reply = await rig.GetMatchAsync(user, entry);

        Assert.Equal(200, reply.Code);
        Assert.Equal("invalid-response", Adherence(reply).Str("loadUnavailableReason"));
    }

    [Fact]
    public async Task Load_WhenAnalyticsIsSlow_TimesOutWithTheReason_AndTheResponseStaysA200()
    {
        await using var analytics = MatchAnalytics.Full(loadHandler: async context =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(8), context.RequestAborted);
            }
            catch (OperationCanceledException)
            {
            }
        });
        await using var rig = await TemplateRig.StartAsync(db, analytics, extraSettings: new Dictionary<string, string?> { ["Analytics:TimeoutSeconds"] = "0.5" });
        var user = Guid.NewGuid();
        var (entry, _) = await MatchedAsync(rig, user);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var reply = await rig.GetMatchAsync(user, entry);
        stopwatch.Stop();

        Assert.Equal(200, reply.Code);
        Assert.Equal("timeout", Adherence(reply).Str("loadUnavailableReason"));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(6), $"risposta troppo lenta: {stopwatch.Elapsed}");
    }

    [Fact]
    public async Task Load_WhenThresholdsCannotBeRead_UsesTheirReason()
    {
        await using var analytics = MatchAnalytics.With("{broken", SyntheticAnalytics.FullZones);
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var (entry, _) = await MatchedAsync(rig, user);

        var adherence = Adherence(await rig.GetMatchAsync(user, entry));

        Assert.Equal("invalid-response", adherence.Str("loadUnavailableReason"));
        Assert.Equal(0.5, adherence.GetProperty("volume").GetProperty("durationRatio").GetDouble(), 9);
    }

    [Fact]
    public async Task TheLoadBatchIsNeverCalledForAnEntryWithoutAnActiveMatch_OrForAMultisportEntry()
    {
        await using var analytics = MatchAnalytics.Full();
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var none = await EntrySeed.RunAsync(db, user, Day);
        var multisport = await EntrySeed.MultisportAsync(db, user, Day);
        var (dissolved, _) = await MatchedAsync(rig, user);
        await rig.DeleteMatchAsync(user, dissolved, Etag(2));
        var before = analytics.Requests.Count;

        foreach (var entry in new[] { none, multisport, dissolved })
        {
            Assert.Equal(200, (await rig.GetMatchAsync(user, entry)).Code);
        }

        Assert.Equal(before, analytics.Requests.Count);
    }

    [Fact]
    public async Task APutResponse_CarriesTheAdherenceToo_ComputedAfterTheTransaction()
    {
        var tss = new Dictionary<Guid, double>();
        await using var analytics = MatchAnalytics.Full(tss);
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var activity = await FarActivityAsync(db, user, "far", moving: 300, distance: 900);
        tss[activity] = 9.375;

        var put = await rig.PutMatchAsync(user, entry, Body(activity), Etag(1));

        Assert.Equal(200, put.Code);
        Assert.Equal(1.0, Adherence(put).GetProperty("load").GetProperty("ratio").GetDouble(), 9);
        Assert.Equal(0.5, Adherence(put).GetProperty("volume").GetProperty("durationRatio").GetDouble(), 9);
        Assert.Single(analytics.LoadCalls());
    }

    [Fact]
    public async Task AnAnalyticsFailureOnPut_DoesNotUndoTheMatch_AndIsNeverA500()
    {
        await using var rig = await TemplateRig.StartAsync(db);   // analytics non raggiungibile
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var activity = await FarActivityAsync(db, user, "far");

        var put = await rig.PutMatchAsync(user, entry, Body(activity), Etag(1));

        Assert.Equal(200, put.Code);
        Assert.Equal("network", Adherence(put).Str("loadUnavailableReason"));
        Assert.Equal(["Corsa:far:manual"], await MatchData.ActiveAsync(db, user));
    }

    // ---------- GET /calendar ----------

    [Fact]
    public async Task TheCalendarList_AddsTheMatchStateAndTheVolumeSummary_KeepingTheExistingFields_WithoutCallingTheLoadBatch()
    {
        await using var analytics = MatchAnalytics.Full();
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var (matched, _) = await MatchedAsync(rig, user, moving: 300, distance: 900);
        var none = await EntrySeed.RunAsync(db, user, Day.AddDays(1), "Nessuna");
        var multisport = await EntrySeed.MultisportAsync(db, user, Day.AddDays(2));
        var (dissolved, _) = await MatchedAsync(rig, user);
        await rig.DeleteMatchAsync(user, dissolved, Etag(2));
        var automatic = await EntrySeed.RunAsync(db, user, Day.AddDays(5), "Automatica");
        await Apply.StoredAsync(db, user, Snapshot("auto", start: T0.AddDays(5)), T0.AddSeconds(30));

        var loadCallsBefore = analytics.LoadCalls().Count;

        var reply = await rig.CalendarAsync(user, D(Day), D(Day.AddDays(6)));

        Assert.Equal(200, reply.Code);
        var item = reply.Entry(matched);
        Assert.Equal("manual", item.Str("matchState"));
        Assert.Equal("matched", item.Str("state"));   // campo esistente invariato
        Assert.Equal("manual", item.GetProperty("match").Str("state"));
        Assert.Equal(0.5, item.GetProperty("adherence").GetProperty("volume").GetProperty("durationRatio").GetDouble(), 9);
        Assert.Equal(0.5, item.GetProperty("adherence").GetProperty("volume").GetProperty("distanceRatio").GetDouble(), 9);
        Assert.False(item.GetProperty("adherence").TryGetProperty("load", out _));   // il carico solo con l'endpoint della voce

        Assert.Equal("none", reply.Entry(none).Str("matchState"));
        AssertNull(reply.Entry(none).GetProperty("adherence"));
        Assert.Equal("notMatchable", reply.Entry(multisport).Str("matchState"));
        AssertNull(reply.Entry(multisport).GetProperty("adherence"));
        Assert.Equal("dissolved", reply.Entry(dissolved).Str("matchState"));
        Assert.Equal("athlete-dissolved", reply.Entry(dissolved).Str("dissolvedReason"));
        AssertNull(reply.Entry(dissolved).GetProperty("adherence"));
        Assert.Equal("automatic", reply.Entry(automatic).Str("matchState"));
        AssertNull(item.GetProperty("dissolvedReason"));
        Assert.Equal(loadCallsBefore, analytics.LoadCalls().Count);
    }

    [Fact]
    public async Task TheCalendarList_OfAMonthWithMatchedEntries_StillReadsWithAFewSqlCommands()
    {
        var logs = new CapturingLogs();
        await using var analytics = MatchAnalytics.Full();
        await using var rig = await TemplateRig.StartAsync(db, analytics, logs, traceLogs: true);
        var user = Guid.NewGuid();
        await CalendarSql.SeedManyAsync(db, user, 60);
        await TrainingPlanSql.ExecuteAsync(db, "UPDATE training_plan.calendar_entries SET day = date '2026-09-01' + (random() * 29)::int WHERE user_id = @u", ("u", user));
        var ids = (await rig.CalendarAsync(user, "2026-09-01", "2026-09-30")).EntryIds();
        for (var i = 0; i < 30; i++)
        {
            var (fact, _) = await CalendarSql.SeedFactAsync(db, user, DateOnly.Parse("2026-09-01"));
            await CalendarSql.SeedMatchAsync(db, user, ids[i], fact, i % 3 == 0 ? "automatic" : i % 3 == 1 ? "manual" : "dissolved", 0.8);
        }

        static int Commands(CapturingLogs captured) =>
            captured.Entries.Count(e => e.StartsWith("Microsoft.EntityFrameworkCore.Database.Command|Executed DbCommand", StringComparison.Ordinal));

        var before = Commands(logs);
        var reply = await rig.CalendarAsync(user, "2026-09-01", "2026-09-30");

        Assert.Equal(200, reply.Code);
        Assert.InRange(Commands(logs) - before, 1, 3);
        Assert.Equal(10, reply.Json.GetProperty("entries").EnumerateArray().Count(e => e.Str("matchState") == "dissolved"));
    }

    // ---------- privacy ----------

    [Fact]
    public async Task NoTitleIdentifierOrValue_OfTheMatchApis_EverReachesTheLogs()
    {
        var logs = new CapturingLogs();
        var tss = new Dictionary<Guid, double>();
        await using var analytics = MatchAnalytics.Full(tss);
        await using var rig = await TemplateRig.StartAsync(db, analytics, logs, traceLogs: true);
        var user = Guid.NewGuid();
        const string secret = "TitoloSegretoQ4V";
        var created = await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(D(Day), secret, "run", TemplateSamples.MinimalDocument));
        var activity = await FarActivityAsync(db, user, "ext-privato-" + Marker);
        tss[activity] = 123.456;

        var put = await rig.PutMatchAsync(user, created.Id, Body(activity), created.ETag);
        await rig.GetMatchAsync(user, created.Id);
        await rig.GetActivityMatchAsync(user, activity);
        await rig.PutMatchAsync(user, created.Id, "{\"activityId\":\"" + Marker + "\"}", put.ETag);
        await rig.PutMatchAsync(user, Guid.NewGuid(), Body(activity), put.ETag);
        await rig.DeleteMatchAsync(user, created.Id, put.ETag);
        await rig.DeleteMatchAsync(user, created.Id, "\"99\"");
        await rig.CalendarAsync(user, D(Day), D(Day));

        Assert.NotEmpty(logs.Entries);
        foreach (var entry in logs.Entries)
        {
            Assert.DoesNotContain(secret, entry, StringComparison.Ordinal);
            Assert.DoesNotContain(Marker, entry, StringComparison.Ordinal);
            Assert.DoesNotContain(activity.ToString(), entry, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(created.Id.ToString(), entry, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(user.ToString(), entry, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("123.456", entry, StringComparison.Ordinal);
        }
    }
}
