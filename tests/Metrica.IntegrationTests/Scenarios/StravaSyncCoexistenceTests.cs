using System.Net;
using System.Text.Json.Nodes;
using Metrica.Contracts;
using Metrica.IntegrationTests.Files;
using Metrica.IntegrationTests.Support;
using Metrica.TestInfrastructure;

namespace Metrica.IntegrationTests.Scenarios;

/// <summary>
/// strava-sync T14, convivenza di file e Strava: AC-014 (file FIT e GPX, e un messaggio v1 senza i campi nuovi, funzionano come prima
/// insieme a quelli di Strava, senza errori) e AC-019 (lo stesso allenamento da file e da Strava: due righe, ciascuna con la sua fonte).
/// </summary>
[Collection(E2eCollection.Name)]
[Trait("Category", StravaSyncSupport.Category)]
public sealed class StravaSyncCoexistenceTests(TimescaleFixture db, NatsFixture nats)
{
    [Fact]
    public async Task Ac014_FitAndGpxFilesAndAV1MessageWithoutTheNewFields_WorkAsBeforeAlongsideStrava_WithoutErrors()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, StravaSyncSupport.Options);
        var strava = system.Strava!;
        var activities = Enumerable.Range(0, 6).Select(i => StravaSyncSupport.Recent(1 + (i * 4))).ToList();
        strava.SetActivities(activities);
        system.ProtectActivities([.. activities]);

        // Il recupero di Strava e i caricamenti di file procedono INSIEME (stessi consumatori, stessa tabella, stesso database).
        await system.LinkStravaAsync(system.NewStravaAthlete());
        var ride = new FitRide { Seed = Guid.NewGuid() };
        var rideFile = ride.Build();
        var track = new GpxTrack { Seed = Guid.NewGuid(), Points = 200, Start = DateTimeOffset.UtcNow.AddDays(-20) };
        var gpxFile = track.Build();
        Expect.Status(HttpStatusCode.Accepted, await system.UploadAsync(rideFile));
        Expect.Status(HttpStatusCode.Accepted, await system.UploadAsync(gpxFile));
        await system.WaitForSyncAsync("completed");

        // Un messaggio v1 come lo scrivevano i produttori prima della feature: senza `sourceUpdatedAt` ne' `segments`.
        var legacy = EventFactory.Valid(system.UserId, new DateTimeOffset(2024, 6, 1, 6, 0, 0, TimeSpan.Zero));
        var inboxBefore = await system.Db.InboxCountAsync();
        await system.NatsProbe.PublishEventAsync(
            EventFactory.Mutate(legacy, root =>
            {
                var data = root["data"]!.AsObject();
                data.Remove("sourceUpdatedAt");
                data.Remove("segments");
                Assert.False(data.ContainsKey("sourceUpdatedAt") || data.ContainsKey("segments"));
            }));
        await Eventually.AssertAsync(
            async () => await system.Db.InboxCountAsync() > inboxBefore && await system.NatsProbe.DurableDrainedAsync(),
            Eventually.Normal,
            "il messaggio v1 e' stato elaborato");

        var all = await system.Api.WaitForTotalAsync(6 + 2 + 1, query: "?pageSize=100");
        Assert.Equal(6 + 2 + 1, all.Total);
        Assert.Equal(6, all.Items.Count(i => i.Source == "strava"));
        Assert.Equal(3, all.Items.Count(i => i.Source == "file"));

        // Il FIT e il GPX sono quelli di sempre: valori calcolati dal file, nessun segmento, fonte file.
        var fit = await system.Api.DetailOfAsync(all.Items.Single(i => i.ExternalId == rideFile.Sha256).Id);
        Assert.Equal("ride", fit.Sport);
        Assert.Equal("file", fit.Source);
        Expect.Close(ride.ExpectedAverageHeartRate, fit.Summary.AvgHeartRate, 0.001, "FC media");
        Expect.Close(ride.ExpectedAveragePower, fit.Summary.AvgPowerWatts, 0.001, "potenza media");
        Assert.Equal(ride.Records, fit.Stream.TimeOffsetSeconds.Count);
        Assert.Empty(fit.Segments!);
        var gpx = await system.Api.DetailOfAsync(all.Items.Single(i => i.ExternalId == gpxFile.Sha256).Id);
        Assert.Equal("run", gpx.Sport);
        Assert.Equal("file", gpx.Source);
        Assert.Equal(200, gpx.Stream.TimeOffsetSeconds.Count);
        var old = await system.Api.DetailOfAsync(all.Items.Single(i => i.ExternalId == legacy.Data.ExternalId).Id);
        Assert.Equal("file", old.Source);
        Assert.Empty(old.Segments!);
        Assert.Equal(5, old.Stream.TimeOffsetSeconds.Count);

        // E il filtro per fonte li separa.
        Assert.Equal(3, (await system.Api.ListPageAsync("?source=file&pageSize=100")).Total);
        Assert.Equal(6, (await system.Api.ListPageAsync("?source=strava&pageSize=100")).Total);

        // Nessun consumatore e' andato in errore.
        Assert.Equal(0, await system.NatsProbe.DlqCountAsync());
        Assert.Equal(0, await system.Db.SyncJobCountAsync(state: "failed"));
        system.AssertNoErrorsSince(0);
        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac019_TheSameWorkoutFromAFileAndFromStrava_AreTwoRows_EachWithItsOwnSource_NoAutomaticDeduplication()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, StravaSyncSupport.Options);
        var strava = system.Strava!;
        var start = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-3).AddHours(7).AddMinutes(13), TimeSpan.Zero);

        var file = new GpxTrack { Seed = Guid.NewGuid(), Points = 300, Start = start }.Build();
        Expect.Status(HttpStatusCode.Accepted, await system.UploadAsync(file));
        await system.Api.WaitForActivityAsync(file.Sha256);

        var fromStrava = TestStravaServer.NewActivity(start, points: 8, segments: 1);
        strava.SetActivities([fromStrava]);
        system.ProtectActivities(fromStrava);
        await system.LinkStravaAsync(system.NewStravaAthlete());
        await system.WaitForSyncAsync("completed");

        var list = await system.Api.WaitForTotalAsync(2, query: "?pageSize=100");
        Assert.True(list.Total == 2, $"{list.Total} attivita': {string.Join(", ", list.Items.Select(i => $"{i.Source}/{i.StartTime:u}/{i.ExternalId[..Math.Min(8, i.ExternalId.Length)]}"))}");
        Assert.Equal(["file", "strava"], list.Items.Select(i => i.Source).Order());
        Assert.All(list.Items, i => Expect.SameInstant(start, i.StartTime, "stesso inizio"));
        Assert.Equal(2, list.Items.Select(i => i.ExternalId).Distinct().Count());
        var rows = await system.Db.ActivitiesOfAsync(system.UserId);
        Assert.Equal(2, rows.Count);
        Assert.Equal(["file", "strava"], rows.Select(r => r.Source).Order());

        // Ciascuna ha il suo dettaglio e la sua fonte.
        var strava1 = list.Items.Single(i => i.Source == "strava");
        var file1 = list.Items.Single(i => i.Source == "file");
        Assert.Equal(fromStrava.ExternalId(), strava1.ExternalId);
        Assert.Equal(file.Sha256, file1.ExternalId);
        Assert.Equal("strava", (await system.Api.DetailOfAsync(strava1.Id)).Source);
        Assert.Equal("file", (await system.Api.DetailOfAsync(file1.Id)).Source);
        Assert.Equal(8, (await system.Api.DetailOfAsync(strava1.Id)).Stream.TimeOffsetSeconds.Count);
        Assert.Equal(300, (await system.Api.DetailOfAsync(file1.Id)).Stream.TimeOffsetSeconds.Count);

        system.AssertLogsContainNoPersonalData();
    }
}
