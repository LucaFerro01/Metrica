using System.Net;
using Metrica.Contracts;
using Metrica.IntegrationTests.Files;
using Metrica.IntegrationTests.Support;
using Metrica.TestInfrastructure;

namespace Metrica.IntegrationTests.Scenarios;

/// <summary>
/// strava-sync T14, AC-011 con i servizi veri: le attivita' con fonte Strava si cancellano quando l'utente scollega Strava dal profilo
/// (<c>ConnectionRevoked</c>, anche con un recupero in corso) o quando Strava notifica la revoca (<c>athlete</c> con
/// <c>authorized=false</c>); quelle da file restano, i lavori sono annullati, nulla viene piu' importato e, ricollegando con gli stessi
/// dati, le attivita' tornano.
/// </summary>
[Collection(E2eCollection.Name)]
[Trait("Category", StravaSyncSupport.Category)]
public sealed class StravaSyncRevocationTests(TimescaleFixture db, NatsFixture nats)
{
    [Fact]
    public async Task Ac011_UnlinkingFromTheProfileMidHistory_DeletesTheStravaActivities_KeepsTheFile_AndRelinkingBringsThemBack()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, StravaSyncSupport.Options);
        var strava = system.Strava!;
        var activities = Enumerable.Range(0, 14).Select(i => StravaSyncSupport.Recent(1 + (i * 3))).ToList();
        system.ProtectActivities([.. activities]);
        strava.SetActivities(activities);

        // Un'attivita' da file, che deve restare.
        var track = new GpxTrack { Seed = Guid.NewGuid(), Points = 120, Start = DateTimeOffset.UtcNow.AddDays(-30) };
        var file = track.Build();
        Expect.Status(HttpStatusCode.Accepted, await system.UploadAsync(file));
        var fileItem = await system.Api.WaitForActivityAsync(file.Sha256);
        var fileStreamPoints = await system.Db.StreamPointCountAsync(fileItem.Id);
        Assert.True(fileStreamPoints > 0);

        // Il recupero parte lento e lo si interrompe a meta': c'e' ancora lavoro in coda.
        strava.ApiDelay = TimeSpan.FromMilliseconds(150);
        var athlete = system.NewStravaAthlete();
        await system.LinkStravaAsync(athlete);
        await Eventually.AssertAsync(
            () => Task.FromResult(strava.ApiRequestsEndingWith("/streams").Count >= 3),
            Eventually.Normal,
            "il recupero e' a meta'");
        Assert.True(await system.Db.SyncJobCountAsync(state: "queued") > 0, "serve ancora lavoro in coda al momento dello scollegamento");

        // Scollegamento dal Profilo (come il web: DELETE con CSRF).
        Expect.Status(HttpStatusCode.NoContent, await system.Session.SendAsync(HttpMethod.Delete, "/api/identity/external/strava"));
        await system.WaitForSyncAsync("revoked");

        // Cancellate con giri, stream e segmenti; resta il file; lavori annullati; nessuna nuova richiesta a Strava.
        await system.WaitForStravaActivitiesAsync(0);
        var rows = await system.Db.ActivitiesOfAsync(system.UserId);
        var remaining = Assert.Single(rows);
        Assert.Equal("file", remaining.Source);
        Assert.Equal(file.Sha256, remaining.ExternalId);
        Assert.Equal(fileStreamPoints, await system.Db.StreamPointTotalAsync());   // nessun punto di Strava rimasto
        Assert.Equal(0, await system.Db.SegmentTotalAsync());
        await Eventually.AssertAsync(
            async () => await system.Db.SyncJobCountAsync(state: "queued") == 0 && await system.Db.SyncJobCountAsync(state: "running") == 0,
            Eventually.Normal,
            "nessun lavoro in coda o in esecuzione dopo lo scollegamento");
        Assert.Equal(0L, await system.Db.StravaActivityStateCountAsync(system.UserId));
        var revokedAt = await Eventually.ValueAsync(
            () => system.Db.SourceRevocationAsync(system.UserId, "strava"),
            r => r is not null,
            Eventually.Normal,
            "activities ha registrato il marcatore di revoca");
        var requestsAfterRevocation = strava.ApiRequestCount;
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        Assert.Equal(requestsAfterRevocation, strava.ApiRequestCount);
        Assert.Equal("none", await system.StravaConnectionStatusAsync());

        // Un import ancora in volo al momento della revoca (versione anteriore) arriva dopo la purga: activities lo ignora.
        await system.PublishAndDrainAsync(
            StravaSyncSupport.StravaImport(system.UserId, activities[0].ExternalId(), activities[0].StartDate, revokedAt!.Value.AddSeconds(-1), Sport.Run));
        Assert.Equal(0, (await system.Api.ListPageAsync("?source=strava&pageSize=100")).Total);
        Assert.Equal(1, (await system.Api.ListPageAsync()).Total);

        // Ricollegando lo stesso atleta (stessi dati su Strava) il recupero riparte e le attivita' tornano; il file e' sempre uno.
        strava.ApiDelay = TimeSpan.Zero;
        await system.LinkStravaAsync(athlete);
        var final = await system.WaitForSyncAsync("completed");
        Assert.Equal(14, final.ImportedCount);
        var back = await system.WaitForStravaActivitiesAsync(14);
        Assert.Equal(activities.Select(a => a.ExternalId()).Order(), back.Select(i => i.ExternalId).Order());
        Assert.Equal(15, (await system.Api.ListPageAsync("?pageSize=100")).Total);
        Assert.Equal(14 * 2, await system.Db.SegmentTotalAsync());

        Assert.Equal(0, await system.NatsProbe.DlqCountAsync());
        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac011_StravaNotifiesTheDeauthorization_DeletesTheStravaActivities_KeepsTheFile_MarksTheLinkToRedo_AndRelinkingBringsThemBack()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, StravaSyncSupport.Options);
        var strava = system.Strava!;
        var activities = Enumerable.Range(0, 14).Select(i => StravaSyncSupport.Recent(1 + (i * 3))).ToList();
        system.ProtectActivities([.. activities]);
        strava.SetActivities(activities);

        var file = new GpxTrack { Seed = Guid.NewGuid(), Points = 120, Start = DateTimeOffset.UtcNow.AddDays(-40) }.Build();
        Expect.Status(HttpStatusCode.Accepted, await system.UploadAsync(file));
        var fileItem = await system.Api.WaitForActivityAsync(file.Sha256);
        var fileStreamPoints = await system.Db.StreamPointCountAsync(fileItem.Id);

        // Il recupero parte lento e la revoca arriva a meta': c'e' ancora lavoro in coda.
        strava.ApiDelay = TimeSpan.FromMilliseconds(150);
        var athlete = system.NewStravaAthlete();
        await system.LinkStravaAsync(athlete);
        await Eventually.AssertAsync(
            () => Task.FromResult(strava.ApiRequestsEndingWith("/streams").Count >= 3),
            Eventually.Normal,
            "il recupero e' a meta'");
        Assert.True(await system.Db.SyncJobCountAsync(state: "queued") > 0, "serve ancora lavoro in coda al momento della revoca");

        // Strava notifica che l'atleta ha revocato l'autorizzazione: evento `athlete` con authorized=false, sul webhook pubblico.
        Assert.Equal(HttpStatusCode.OK, await system.SendWebhookAsync(system.DeauthorizationEvent(athlete)));
        await system.WaitForSyncAsync("revoked");
        await system.WaitForStravaActivitiesAsync(0);
        var remaining = Assert.Single(await system.Db.ActivitiesOfAsync(system.UserId));
        Assert.Equal("file", remaining.Source);
        Assert.Equal(fileStreamPoints, await system.Db.StreamPointTotalAsync());
        Assert.Equal(0, await system.Db.SegmentTotalAsync());
        Assert.Equal(0L, await system.Db.StravaActivityStateCountAsync(system.UserId));

        // identity segna il collegamento «da ricollegare» (DEC-019) e il profilo lo mostra.
        await Eventually.AssertAsync(
            async () => await system.Db.StravaConnectionStatusOfAsync(system.UserId) == "reauth_required",
            Eventually.Normal,
            "identity ha segnato il collegamento da ricollegare");
        Assert.Equal("reauth_required", await system.StravaConnectionStatusAsync());
        await Eventually.AssertAsync(
            async () => await system.Db.SyncJobCountAsync(state: "queued") == 0 && await system.Db.SyncJobCountAsync(state: "running") == 0,
            Eventually.Normal,
            "nessun lavoro in coda o in esecuzione dopo la revoca");
        var requestsAfterRevocation = strava.ApiRequestCount;
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        Assert.Equal(requestsAfterRevocation, strava.ApiRequestCount);   // nulla viene piu' importato

        // Una sincronizzazione manuale non riparte da una revoca: serve ricollegare.
        var resync = await system.Session.SendAsync(HttpMethod.Post, "/api/ingestion/strava/sync");
        Expect.Status(HttpStatusCode.NotFound, resync);

        // Ricollegando lo stesso atleta (stessi dati) identity ripubblica ConnectionLinked e le attivita' tornano.
        strava.ApiDelay = TimeSpan.Zero;
        await system.LinkStravaAsync(athlete);
        Assert.Equal("active", await system.StravaConnectionStatusAsync());
        await system.WaitForSyncAsync("completed");
        var back = await system.WaitForStravaActivitiesAsync(14);
        Assert.Equal(activities.Select(a => a.ExternalId()).Order(), back.Select(i => i.ExternalId).Order());
        Assert.Equal(15, (await system.Api.ListPageAsync("?pageSize=100")).Total);

        Assert.Equal(0, await system.NatsProbe.DlqCountAsync());
        system.AssertLogsContainNoPersonalData();
    }
}
