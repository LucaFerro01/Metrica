using System.Net;
using Metrica.Contracts;
using Metrica.IntegrationTests.Files;
using Metrica.IntegrationTests.Support;
using Metrica.TestInfrastructure;

namespace Metrica.IntegrationTests.Scenarios;

/// <summary>
/// analytics T16, con i cinque servizi veri (NATS, outbox e relay di activities, inbox di analytics, gateway con sessione BFF): AC-001 (file e
/// Strava fino alle metriche), AC-002 (duplicati e ordine), AC-003 (aggiornamento e cancellazione: il carico del giorno e dei successivi),
/// AC-004 (revoca di Strava), AC-005 (ripubblicazione dello storico, idempotente).
/// </summary>
[Collection(E2eCollection.Name)]
[Trait("Category", AnalyticsSupport.Category)]
public sealed class AnalyticsFlowTests(TimescaleFixture db, NatsFixture nats)
{
    private const int Points = 1201;   // 1200 s a 1 Hz: TSS = 100 * (1200 / 3600) * (P / FTP)^2
    private const double Ftp = 250;

    [Fact]
    public async Task Ac001_AFitFile_ReachesAnalytics_WithZonesTssNpIfAndLoad_ThroughTheGateway()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, AnalyticsSupport.Options);
        var since = AnalyticsSupport.Iso(AnalyticsSupport.DayOf(AnalyticsSupport.DayAt(90)));
        await system.PutProfileValueAsync("ftp", since, Ftp);
        await system.PutProfileValueAsync("hr_max", since, 190);
        await system.PutProfileValueAsync("hr_rest", since, 52);

        var start = AnalyticsSupport.DayAt(3).UtcDateTime;
        var file = new FitRide { Seed = Guid.NewGuid(), Records = Points, ConstantPower = 250, ConstantHeartRate = 140, StartAt = start }.Build();
        Expect.Status(HttpStatusCode.Accepted, await system.UploadAsync(file));
        var item = await system.Api.WaitForActivityAsync(file.Sha256);

        var metrics = await system.WaitForMetricsAsync(item.Id);
        var expectedTss = AnalyticsSupport.ExpectedConstantPowerTss(Points - 1, 250, Ftp);
        Assert.Equal(expectedTss, metrics.GetProperty("load").GetProperty("tss").GetDouble(), 0.5);
        Assert.Equal(250, metrics.GetProperty("normalizedPower").GetDouble(), 1);
        Assert.Equal(1.0, metrics.GetProperty("intensityFactor").GetDouble(), 0.01);
        Assert.Equal(AnalyticsSupport.Iso(AnalyticsSupport.DayOf(new DateTimeOffset(start))), metrics.GetProperty("day").GetString());
        var zones = metrics.GetProperty("zones").EnumerateArray().ToList();
        Assert.Contains(zones, z => z.GetProperty("metric").GetString() == "power" && z.GetProperty("totalSeconds").GetDouble() > 0);
        Assert.Contains(zones, z => z.GetProperty("metric").GetString() == "hr" && z.GetProperty("totalSeconds").GetDouble() > 0);

        // Carico del giorno e dei successivi, dall'API: lo stesso valore del TSS e le medie mobili del calcolo indipendente.
        var day = AnalyticsSupport.DayOf(new DateTimeOffset(start));
        var load = await system.LoadAsync(day, day.AddDays(2));
        var expected = AnalyticsSupport.ExpectedCurve([expectedTss, 0, 0]);
        Assert.Equal(3, load.Count);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(day.AddDays(i), load[i].Day);
            Assert.Equal(expected[i].Load, load[i].Load, 0.5);
            Assert.Equal(expected[i].Ctl, load[i].Ctl, 0.05);
            Assert.Equal(expected[i].Atl, load[i].Atl, 0.05);
            Assert.Equal(expected[i].Tsb, load[i].Tsb, 0.05);
        }

        Assert.Equal(0, await system.NatsProbe.DlqTotalAsync());
        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac001_StravaActivities_ReachAnalytics_ThroughIngestionAndActivities()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, StravaSyncSupport.Options with { Analytics = true });
        var strava = system.Strava!;
        await system.PutProfileValueAsync("ftp", AnalyticsSupport.Iso(AnalyticsSupport.DayOf(AnalyticsSupport.DayAt(90))), Ftp);
        var activities = Enumerable.Range(0, 3).Select(i => StravaSyncSupport.Recent(2 + (i * 4), points: 301, sport: "Ride")).ToList();
        system.ProtectActivities([.. activities]);
        strava.SetActivities(activities);

        await system.LinkStravaAsync(system.NewStravaAthlete());
        await system.WaitForSyncAsync("completed");
        var items = await system.WaitForStravaActivitiesAsync(3);

        await system.WaitForAnalyticsActivitiesAsync(3, "strava");
        foreach (var item in items)
        {
            var metrics = await system.WaitForMetricsAsync(item.Id);
            Assert.Equal(item.Id, metrics.GetProperty("activityId").GetGuid());
            Assert.Equal(AnalyticsSupport.Iso(DateOnly.FromDateTime(item.StartTime.UtcDateTime)), metrics.GetProperty("day").GetString());
            // Valori numerici: NP e TSS calcolati sullo stream di Strava arrivano fino all'API e sono coerenti con la formula (TSS = ore * IF^2 * 100).
            var normalized = metrics.GetProperty("normalizedPower").GetDouble();
            Assert.True(normalized > 50, $"potenza normalizzata {normalized}");
            var intensity = metrics.GetProperty("intensityFactor").GetDouble();
            Assert.Equal(normalized / Ftp, intensity, 0.01);
            var tss = metrics.GetProperty("load").GetProperty("tss").GetDouble();
            Assert.True(tss > 0);
            Assert.Equal(100 * (3000.0 / 3600) * intensity * intensity, tss, tss * 0.03 + 0.1);   // lo stream del finto Strava: 301 punti ogni 10 s = 3000 s
        }

        Assert.Equal(0, await system.NatsProbe.DlqTotalAsync());
        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac002_StaleDuplicatedAndLateEvents_AreIgnored_AndDeleteWinsOverEverythingOlder()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, AnalyticsSupport.Options);
        await system.PutProfileValueAsync("ftp", AnalyticsSupport.Iso(AnalyticsSupport.DayOf(AnalyticsSupport.DayAt(90))), Ftp);

        var user = system.UserId;
        var activityId = Guid.NewGuid();
        var externalId = "ext-" + Guid.NewGuid().ToString("N");
        var start = AnalyticsSupport.DayAt(2);
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-10);
        var stored = AnalyticsSupport.Snapshot(activityId, "strava", externalId, start, Points, 200);
        var updated = AnalyticsSupport.Snapshot(activityId, "strava", externalId, start, Points, 300);
        var updatedEvent = AnalyticsSupport.UpdatedEvent(user, updated, t0.AddMinutes(1));

        // Arriva PRIMA l'aggiornamento (piu' recente), poi la memorizzazione vecchia: vince l'aggiornamento.
        await system.NatsProbe.PublishAsync(EventNames.ActivityUpdatedSubject, updatedEvent, updatedEvent.Id.ToString());
        await system.WaitForAnalyticsActivitiesAsync(1);
        await system.NatsProbe.PublishAsync(EventNames.ActivityStoredSubject, AnalyticsSupport.StoredEvent(user, stored, t0));
        await system.WaitForPipelineAsync();
        var metrics = await system.WaitForMetricsAsync(activityId);
        Assert.Equal(300, metrics.GetProperty("normalizedPower").GetDouble(), 1);

        // Duplicato dello stesso evento (stesso identificativo, altra consegna e senza Nats-Msg-Id) e un altro evento con lo stesso OccurredAt: nessun effetto.
        await system.NatsProbe.PublishAsync(EventNames.ActivityUpdatedSubject, updatedEvent);
        await system.NatsProbe.PublishAsync(
            EventNames.ActivityUpdatedSubject, AnalyticsSupport.UpdatedEvent(user, stored, t0.AddMinutes(1)));
        await system.WaitForPipelineAsync();
        Assert.Equal(1L, await system.Db.AnalyticsCountAsync("activities", user));
        Assert.Equal(300, (await system.MetricsAsync(activityId)).GetProperty("normalizedPower").GetDouble(), 1);

        // La cancellazione vince anche con lo stesso istante; poi una memorizzazione e un aggiornamento in ritardo non la riportano in vita.
        await system.NatsProbe.PublishAsync(
            EventNames.ActivityRemovedSubject, AnalyticsSupport.RemovedEvent(user, updated, t0.AddMinutes(1)));
        await system.WaitForAnalyticsActivitiesAsync(0);
        await system.NatsProbe.PublishAsync(EventNames.ActivityStoredSubject, AnalyticsSupport.StoredEvent(user, stored, t0.AddSeconds(30)));
        await system.NatsProbe.PublishAsync(EventNames.ActivityUpdatedSubject, AnalyticsSupport.UpdatedEvent(user, updated, t0.AddSeconds(50)));
        await system.WaitForPipelineAsync();
        Assert.Equal(0L, await system.Db.AnalyticsCountAsync("activities", user));
        Assert.Equal(0L, await system.Db.AnalyticsCountAsync("activity_metrics", user));
        Assert.Equal(1L, await system.Db.AnalyticsCountAsync("activity_tombstones", user));
        Expect.Status(HttpStatusCode.NotFound, await system.AnalyticsGetAsync($"/activities/{activityId}/metrics"));

        Assert.Equal(0, await system.NatsProbe.DlqTotalAsync());
        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac003_UpdatingAndDeletingAnActivity_ChangesTheLoadOfThatDayAndOfTheFollowingOnes()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, AnalyticsSupport.Options);
        await system.PutProfileValueAsync("ftp", AnalyticsSupport.Iso(AnalyticsSupport.DayOf(AnalyticsSupport.DayAt(90))), Ftp);

        var user = system.UserId;
        var day1 = AnalyticsSupport.DayAt(5);
        var day2 = AnalyticsSupport.DayAt(4);
        var from = AnalyticsSupport.DayOf(day1);
        var to = from.AddDays(3);
        var id1 = "ext-" + Guid.NewGuid().ToString("N");
        var id2 = "ext-" + Guid.NewGuid().ToString("N");
        var v = DateTimeOffset.UtcNow.AddHours(-2);

        await system.PublishAndDrainAsync(AnalyticsSupport.ImportedRide(user, "strava", id1, day1, Points, 250, sourceUpdatedAt: v));
        await system.PublishAndDrainAsync(AnalyticsSupport.ImportedRide(user, "strava", id2, day2, Points, 250, sourceUpdatedAt: v));
        await system.WaitForAnalyticsActivitiesAsync(2);
        var tss250 = AnalyticsSupport.ExpectedConstantPowerTss(Points - 1, 250, Ftp);
        await AssertLoadEventuallyAsync(system, from, to, [tss250, tss250, 0, 0]);

        // Aggiornamento (versione piu' recente della fonte, potenza minore): cambia il giorno dell'attivita' e i successivi.
        await system.PublishAndDrainAsync(AnalyticsSupport.ImportedRide(user, "strava", id1, day1, Points, 200, sourceUpdatedAt: v.AddMinutes(5)));
        var tss200 = AnalyticsSupport.ExpectedConstantPowerTss(Points - 1, 200, Ftp);
        await AssertLoadEventuallyAsync(system, from, to, [tss200, tss250, 0, 0]);

        // Cancellazione dell'altra attivita': il giorno successivo torna a zero e le medie mobili seguono.
        await system.PublishDeletedAsync(user, "strava", id2);
        await system.WaitForAnalyticsActivitiesAsync(1);
        await AssertLoadEventuallyAsync(system, from, to, [tss200, 0, 0, 0]);

        Assert.Equal(0, await system.NatsProbe.DlqTotalAsync());
        system.AssertLogsContainNoPersonalData();
    }

    private static async Task AssertLoadEventuallyAsync(EndToEndSystem system, DateOnly from, DateOnly to, double[] dailyLoads)
    {
        var expected = AnalyticsSupport.ExpectedCurve(dailyLoads);
        var load = await Eventually.ValueAsync(
            () => system.LoadAsync(from, to),
            days => days.Count == dailyLoads.Length && Math.Abs(days[0].Load - dailyLoads[0]) < 0.5 && Math.Abs(days[1].Load - dailyLoads[1]) < 0.5,
            Eventually.Long,
            "il carico dell'API riflette gli eventi",
            days => string.Join(", ", days.Select(d => $"{d.Day}:{d.Load:F1}")));
        for (var i = 0; i < dailyLoads.Length; i++)
        {
            Assert.Equal(from.AddDays(i), load[i].Day);
            Assert.Equal(expected[i].Load, load[i].Load, 0.5);
            Assert.Equal(expected[i].Ctl, load[i].Ctl, 0.05);
            Assert.Equal(expected[i].Atl, load[i].Atl, 0.05);
            Assert.Equal(expected[i].Tsb, load[i].Tsb, 0.05);
        }
    }

    [Fact]
    public async Task Ac004_UnlinkingStrava_RemovesTheActivitiesMetricsAndRecordsFromAnalytics_KeepsTheFile()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, StravaSyncSupport.Options with { Analytics = true });
        var strava = system.Strava!;
        var activities = Enumerable.Range(0, 4).Select(i => StravaSyncSupport.Recent(2 + (i * 3), sport: "Ride")).ToList();
        system.ProtectActivities([.. activities]);
        strava.SetActivities(activities);

        var file = new FitRide { Seed = Guid.NewGuid(), Records = Points, ConstantPower = 223, StartAt = AnalyticsSupport.DayAt(20).UtcDateTime }.Build();
        Expect.Status(HttpStatusCode.Accepted, await system.UploadAsync(file));
        var fileItem = await system.Api.WaitForActivityAsync(file.Sha256);

        await system.LinkStravaAsync(system.NewStravaAthlete());
        await system.WaitForSyncAsync("completed");
        await system.WaitForStravaActivitiesAsync(4);
        await system.WaitForAnalyticsActivitiesAsync(4, "strava");
        await system.WaitForMetricsAsync(fileItem.Id);
        Assert.Equal(5L, await system.Db.AnalyticsCountAsync("activities", system.UserId));
        foreach (var id in await IdsAsync(system, "strava", "activity_id"))
        {
            await system.WaitForMetricsAsync(id);   // le metriche si calcolano a parte dopo l'arrivo dell'attivita'
        }

        // Prima della revoca: le attivita' di Strava hanno metriche e record, indicati per identificativo (il controllo dopo non e' a vuoto).
        // Le tabelle delle metriche usano l'identificativo di analytics (colonna id), non quello di activities (activity_id).
        var stravaIds = await IdsAsync(system, "strava", "id");
        Assert.Equal(4, stravaIds.Length);
        Assert.Equal(4L, await CountForAsync(system, "activity_metrics", stravaIds));
        Assert.True(await CountForAsync(system, "best_efforts", stravaIds) > 0, "le attivita' di Strava devono avere record prima della revoca");
        var fileIds = await IdsAsync(system, "file", "id");
        Assert.Single(fileIds);
        var fileMetricsBefore = await CountForAsync(system, "activity_metrics", fileIds);
        var fileEffortsBefore = await CountForAsync(system, "best_efforts", fileIds);
        Assert.Equal(1L, fileMetricsBefore);
        Assert.True(fileEffortsBefore > 0);
        var removedBefore = await system.Db.ActivitiesOutboxTypeCountAsync("ActivityRemoved");

        Expect.Status(HttpStatusCode.NoContent, await system.Session.SendAsync(HttpMethod.Delete, "/api/identity/external/strava"));
        await system.WaitForSyncAsync("revoked");
        await system.WaitForStravaActivitiesAsync(0);

        // activities pubblica un ActivityRemoved per ciascuna attivita' cancellata; analytics le toglie, con metriche e record.
        await Eventually.AssertAsync(
            async () => await system.Db.ActivitiesOutboxTypeCountAsync("ActivityRemoved") - removedBefore == 4,
            Eventually.Long,
            "un ActivityRemoved per ciascuna delle 4 attivita' di Strava");
        await system.WaitForAnalyticsActivitiesAsync(0, "strava");
        await system.WaitForPipelineAsync();
        Assert.Equal(1L, await system.Db.AnalyticsCountAsync("activities", system.UserId));
        Assert.Equal(1L, await system.Db.AnalyticsCountAsync("activity_metrics", system.UserId));
        Assert.Equal(0L, await CountForAsync(system, "activity_metrics", stravaIds));
        Assert.Equal(0L, await CountForAsync(system, "best_efforts", stravaIds));
        Assert.Equal(0L, await system.Db.ScalarAsync<long>("SELECT count(*) FROM analytics.activities WHERE id = ANY(@ids)", ("ids", stravaIds)));
        Assert.Equal(fileMetricsBefore, await CountForAsync(system, "activity_metrics", fileIds));
        Assert.Equal(fileEffortsBefore, await CountForAsync(system, "best_efforts", fileIds));
        Expect.Status(HttpStatusCode.OK, await system.AnalyticsGetAsync($"/activities/{fileItem.Id}/metrics"));

        Assert.Equal(0, await system.NatsProbe.DlqTotalAsync());
        system.AssertLogsContainNoPersonalData();
    }

    private static async Task<Guid[]> IdsAsync(EndToEndSystem system, string source, string column)
    {
        await using var connection = await system.Db.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand($"SELECT {column} FROM analytics.activities WHERE user_id = @u AND source = @s", connection);
        command.Parameters.AddWithValue("u", system.UserId);
        command.Parameters.AddWithValue("s", source);
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetGuid(0));
        }

        return [.. ids];
    }

    private static Task<long> CountForAsync(EndToEndSystem system, string table, Guid[] activityIds) =>
        system.Db.ScalarAsync<long>($"SELECT count(*) FROM analytics.{table} WHERE {(table == "activities" ? "id" : "activity_id")} = ANY(@ids)", ("ids", activityIds));

    [Fact]
    public async Task Ac005_RepublishingTheHistory_FillsAnalyticsWithThePreexistingActivities_AndIsIdempotent()
    {
        await using var system = await EndToEndSystem.StartAsync(
            db, nats, AnalyticsSupport.Options with { AnalyticsDeferred = true });

        // Attivita' preesistenti: esistono in activities PRIMA che analytics esista e i loro eventi non sono piu' nello stream.
        var files = new List<(GeneratedFile File, ListItem Item)>();
        for (var i = 0; i < 3; i++)
        {
            var file = new FitRide { Seed = Guid.NewGuid(), Records = 61, ConstantPower = 213 + (i * 17), StartAt = AnalyticsSupport.DayAt(10 + i).UtcDateTime }.Build();
            Expect.Status(HttpStatusCode.Accepted, await system.UploadAsync(file));
            files.Add((file, await system.Api.WaitForActivityAsync(file.Sha256)));
        }

        await Eventually.AssertAsync(
            async () => await system.Db.ActivitiesOutboxUnpublishedAsync() == 0,
            Eventually.Long,
            "il relay di activities ha pubblicato gli eventi");
        await system.NatsProbe.PurgeEventsAsync("activities.activity.>");
        Assert.Equal(0, await system.NatsProbe.EventsCountAsync("activities.activity.>"));

        await system.StartAnalyticsAsync();
        await system.PutProfileValueAsync("ftp", AnalyticsSupport.Iso(AnalyticsSupport.DayOf(AnalyticsSupport.DayAt(90))), Ftp);
        Assert.Equal(0L, await system.Db.AnalyticsCountAsync("activities", system.UserId));

        // Primo giro: tutte le attivita' arrivano (un ActivityStored per ciascuna, dal servizio vero).
        await system.RestartActivitiesAsync(new Dictionary<string, string> { ["Republish:Enabled"] = "true", ["Republish:Round"] = "1" });
        await system.WaitForAnalyticsActivitiesAsync(3);
        var first = new List<string>();
        foreach (var (_, item) in files)
        {
            first.Add((await system.WaitForMetricsAsync(item.Id)).GetProperty("load").GetProperty("tss").GetDouble().ToString("F3", System.Globalization.CultureInfo.InvariantCulture));
        }

        await system.WaitForPipelineAsync();
        Assert.Equal((1, "completed"), await system.Db.RepublishStateAsync());
        var eventsAfterRound1 = await system.NatsProbe.EventsCountAsync("activities.activity.>");
        Assert.True(eventsAfterRound1 >= 3);

        // Secondo giro (stesso storico): idempotente, stesse attivita' e stessi risultati, nessun duplicato.
        await system.RestartActivitiesAsync(new Dictionary<string, string> { ["Republish:Enabled"] = "true", ["Republish:Round"] = "2" });
        await Eventually.AssertAsync(
            async () => (await system.Db.RepublishStateAsync()) is { Round: 2, Status: "completed" },
            Eventually.Long,
            "la ripubblicazione del secondo giro e' conclusa");
        await system.WaitForPipelineAsync();
        // Il giro 2 ha davvero ripubblicato (altrimenti l'idempotenza passerebbe a vuoto): un altro ActivityStored per ciascuna attivita'.
        Assert.Equal(eventsAfterRound1 + 3, await system.NatsProbe.EventsCountAsync("activities.activity.>"));
        Assert.Equal(3L, await system.Db.AnalyticsCountAsync("activities", system.UserId));
        Assert.Equal(3L, await system.Db.AnalyticsCountAsync("activity_metrics", system.UserId));
        var second = new List<string>();
        foreach (var (_, item) in files)
        {
            second.Add((await system.MetricsAsync(item.Id)).GetProperty("load").GetProperty("tss").GetDouble().ToString("F3", System.Globalization.CultureInfo.InvariantCulture));
        }

        Assert.Equal(first, second);
        Assert.Equal(0, await system.NatsProbe.DlqTotalAsync());
        system.AssertLogsContainNoPersonalData();
    }
}
