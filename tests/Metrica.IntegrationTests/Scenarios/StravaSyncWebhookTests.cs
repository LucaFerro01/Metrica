using System.Diagnostics;
using System.Net;
using System.Text;
using Metrica.Contracts;
using Metrica.IntegrationTests.Support;
using Metrica.TestInfrastructure;

namespace Metrica.IntegrationTests.Scenarios;

/// <summary>
/// strava-sync T14, webhook pubblico raggiunto SEMPRE attraverso il gateway (senza sessione ne' intestazione anti-CSRF, come Strava):
/// AC-002 (create), AC-003 (update, A-B-A e messaggio piu' vecchio), AC-004 (delete), AC-005 (sfida e CSRF), AC-006 (difese).
/// </summary>
[Collection(E2eCollection.Name)]
[Trait("Category", StravaSyncSupport.Category)]
public sealed class StravaSyncWebhookTests(TimescaleFixture db, NatsFixture nats)
{
    [Fact]
    public async Task Ac002_ACreateEventThroughTheGateway_AnswersWithin2Seconds_AndTheActivityAppearsWithStreamAndSegments()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, StravaSyncSupport.Options);
        var strava = system.Strava!;
        var athlete = system.NewStravaAthlete();
        await system.LinkStravaAsync(athlete);
        await system.WaitForSyncAsync("completed");   // storico vuoto: da qui in poi arrivano solo gli eventi

        var activity = StravaSyncSupport.Recent(0.1, points: 7, segments: 2);
        system.ProtectActivities(activity);
        strava.UpsertActivity(activity);

        // La sfida di verifica precede sempre gli eventi (e scalda il percorso del gateway: la misura riguarda l'evento).
        using var challenge = await TestStravaServer.SendWebhookVerificationAsync(system.WebhookUrl(), system.Webhook!.VerifyToken, "ciao");
        Assert.Equal(HttpStatusCode.OK, challenge.StatusCode);

        // Strava risponde in 3 s a ogni richiesta: il 200 del webhook non puo' attendere l'import (il lavoro e' in background).
        strava.ApiDelay = TimeSpan.FromSeconds(3);
        var clock = Stopwatch.StartNew();
        var status = await system.SendWebhookAsync(system.ActivityEvent(athlete, activity.Id, "create"));
        clock.Stop();
        strava.ApiDelay = TimeSpan.Zero;
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"il webhook ha risposto in {clock.Elapsed.TotalMilliseconds:0} ms (limite 2000)");

        var item = await system.Api.WaitForActivityAsync(activity.ExternalId());
        Assert.Equal("strava", item.Source);
        Assert.Equal("run", item.Sport);
        var detail = await system.Api.DetailOfAsync(item.Id);
        Assert.Equal(7, detail.Stream.TimeOffsetSeconds.Count);
        Assert.Equal(2, detail.Segments!.Count);
        Assert.Equal(activity.Segments.Select(s => s.SegmentName), detail.Segments.Select(s => s.Name));
        Assert.Equal(1, (await system.Api.ListPageAsync()).Total);
        Assert.Equal(1L, await system.Db.OutboxTypeCountAsync(EventNames.ActivityImported));

        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac003_AnUpdateReplacesTheActivity_BackToThePreviousContentWorks_AndAnOlderMessageDoesNotRegressIt()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, StravaSyncSupport.Options);
        var strava = system.Strava!;
        var athlete = system.NewStravaAthlete();
        await system.LinkStravaAsync(athlete);
        await system.WaitForSyncAsync("completed");

        var a = StravaSyncSupport.Recent(2, points: 6, segments: 2);
        var b = a with
        {
            Name = "Rinominata-" + Guid.NewGuid().ToString("N")[..8],
            SportType = "Ride",
            Distance = 9999.5,
            Streams = StravaSyncSupport.SecondBySecond(9),
            Segments = [.. a.Segments.Take(1)],
        };
        system.ProtectActivities(a, b);

        // create: il contenuto A.
        strava.UpsertActivity(a);
        await system.SendAcceptedWebhookAsync(system.ActivityEvent(athlete, a.Id, "create"));
        var first = await system.Api.WaitForActivityAsync(a.ExternalId());
        var original = await system.Api.DetailOfAsync(first.Id);
        Assert.Equal("run", original.Sport);
        Assert.Equal(6, original.Stream.TimeOffsetSeconds.Count);
        Assert.Equal(2, original.Segments!.Count);

        // update A -> B (nome, sport, distanza, stream e segmenti cambiati): stessa attivita', nessun doppione, stream sostituito.
        strava.UpsertActivity(b);
        await system.SendAcceptedWebhookAsync(system.ActivityEvent(athlete, a.Id, "update"));
        var updated = await WaitForDetailAsync(system, a.ExternalId(), d => d.Sport == "ride");
        Assert.Equal(first.Id, updated.Id);
        Expect.Close(9999.5, updated.DistanceMeters, 0.01, "distanza aggiornata");
        Assert.Equal(9, updated.Stream.TimeOffsetSeconds.Count);
        Assert.Single(updated.Segments!);
        Assert.Equal(1, (await system.Api.ListPageAsync("?pageSize=100")).Total);
        Assert.Equal(9, await system.Db.StreamPointCountAsync(updated.Id));   // niente punti del vecchio stream
        Assert.Equal(1, await system.Db.SegmentCountAsync(updated.Id));
        Assert.Single(await system.Db.ActivitiesOfAsync(system.UserId));

        // update B -> A (ritorno al contenuto precedente): non e' scartato come gia' visto.
        strava.UpsertActivity(a);
        await system.SendAcceptedWebhookAsync(system.ActivityEvent(athlete, a.Id, "update"));
        var back = await WaitForDetailAsync(system, a.ExternalId(), d => d.Sport == "run");
        Assert.Equal(first.Id, back.Id);
        Expect.Close(a.Distance, back.DistanceMeters, 0.01, "distanza tornata quella di A");
        Assert.Equal(6, back.Stream.TimeOffsetSeconds.Count);
        Assert.Equal(2, back.Segments!.Count);
        Assert.Equal(6, await system.Db.StreamPointCountAsync(back.Id));
        Assert.Equal(3L, await system.Db.OutboxTypeCountAsync(EventNames.ActivityImported));

        // Un messaggio piu' vecchio dello stato memorizzato (arriva dopo): activities non regredisce.
        var older = StravaSyncSupport.StravaImport(
            system.UserId, a.ExternalId(), a.StartDate, sourceUpdatedAt: DateTimeOffset.UtcNow.AddHours(-1), sport: Sport.Swim, points: 3);
        await system.PublishAndDrainAsync(older);
        var after = await system.Api.DetailOfAsync(first.Id);
        Assert.Equal("run", after.Sport);
        Assert.Equal(6, after.Stream.TimeOffsetSeconds.Count);
        Assert.Equal(2, after.Segments!.Count);
        Assert.Equal(1, (await system.Api.ListPageAsync("?pageSize=100")).Total);
        Assert.Equal(0, await system.NatsProbe.DlqCountAsync());

        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac004_ADeleteEvent_RemovesTheActivityWithLapsStreamAndSegments_AlsoRepeatedAndBeforeTheImport_AndItDoesNotComeBack()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, StravaSyncSupport.Options);
        var strava = system.Strava!;
        var athlete = system.NewStravaAthlete();
        await system.LinkStravaAsync(athlete);
        await system.WaitForSyncAsync("completed");

        var x = StravaSyncSupport.Recent(1, points: 6, segments: 2);
        var y = StravaSyncSupport.Recent(2, points: 6, segments: 2);
        system.ProtectActivities(x, y);
        strava.SetActivities([x, y]);
        await system.SendAcceptedWebhookAsync(system.ActivityEvent(athlete, x.Id, "create"));
        await system.SendAcceptedWebhookAsync(system.ActivityEvent(athlete, y.Id, "create"));
        await system.WaitForStravaActivitiesAsync(2);
        var xRow = Assert.Single(await system.Db.ActivitiesOfAsync(system.UserId), r => r.ExternalId == x.ExternalId());
        Assert.Equal(6, await system.Db.StreamPointCountAsync(xRow.Id));
        Assert.Equal(2, await system.Db.SegmentCountAsync(xRow.Id));

        // delete di X, inviato due volte con lo stesso event_time (duplicato) e poi ancora, come nuovo evento.
        strava.RemoveActivity(x.Id);
        var delete = system.ActivityEvent(athlete, x.Id, "delete");
        Assert.Equal(HttpStatusCode.OK, await system.SendWebhookAsync(delete));
        Assert.Equal(HttpStatusCode.OK, await system.SendWebhookAsync(delete));
        Assert.Equal(1, await system.Db.WebhookEventCountAsync(x.Id, "delete"));
        var remaining = await system.WaitForStravaActivitiesAsync(1);
        Assert.Equal(y.ExternalId(), remaining.Single().ExternalId);
        await system.SendAcceptedWebhookAsync(system.ActivityEvent(athlete, x.Id, "delete"));

        // Niente di X resta: ne' la riga, ne' i giri, ne' lo stream (ipertabella senza chiave esterna), ne' i segmenti.
        Assert.Equal(0, await system.Db.StreamPointCountAsync(xRow.Id));
        Assert.Equal(0, await system.Db.SegmentCountAsync(xRow.Id));
        Assert.Equal(0, await system.Db.LapCountAsync(xRow.Id));
        Assert.Equal(6, await system.Db.StreamPointTotalAsync());   // solo quelli di Y
        Assert.Equal(2, await system.Db.SegmentTotalAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await system.Api.DetailAsync(xRow.Id)).Status);
        Assert.Equal(1L, await system.Db.StravaActivityStateCountAsync(system.UserId));   // ingestion ricorda solo Y

        // delete PRIMA della create (eventi fuori ordine): Z non e' mai stata importata e su Strava non esiste piu'.
        // Z non esiste su Strava (cancellata): una create tardiva darebbe 404. Se Z esistesse ancora, un recupero fatto DOPO la lapide
        // sarebbe una versione piu' recente e verrebbe importato correttamente: la lapide ferma solo i messaggi anteriori (straggler sotto).
        var z = StravaSyncSupport.Recent(3);
        await system.SendAcceptedWebhookAsync(system.ActivityEvent(athlete, z.Id, "delete"));
        var tombstone = await Eventually.ValueAsync(
            () => system.Db.TombstoneAsync(system.UserId, "strava", z.ExternalId()),
            t => t is not null,
            Eventually.Normal,
            "activities ha registrato la lapide dell'attivita' cancellata prima dell'import");
        await system.SendAcceptedWebhookAsync(system.ActivityEvent(athlete, z.Id, "create"));   // la create arriva dopo ed e' inutile
        // ...e anche un import che Strava avesse gia' in volo (versione anteriore alla cancellazione) viene ignorato da activities.
        await system.PublishAndDrainAsync(
            StravaSyncSupport.StravaImport(system.UserId, z.ExternalId(), z.StartDate, tombstone!.Value.AddMinutes(-1), Sport.Run));

        var final = await system.WaitForStravaActivitiesAsync(1);
        Assert.Equal(y.ExternalId(), final.Single().ExternalId);
        Assert.DoesNotContain(final, i => i.ExternalId == z.ExternalId() || i.ExternalId == x.ExternalId());
        Assert.Equal(0, await system.Db.SyncJobCountAsync(state: "failed"));
        Assert.Equal(0, await system.NatsProbe.DlqCountAsync());
        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac005_TheChallengeAndTheEventsGoThroughTheGatewayWithoutSessionOrCsrf_WhileAnApiPostWithoutTheHeaderIsStill403()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, StravaSyncSupport.Options);
        var webhook = system.Webhook!;

        // Sfida con il token giusto: la risposta riporta la sfida (nessun cookie, nessuna intestazione anti-CSRF).
        using (var ok = await TestStravaServer.SendWebhookVerificationAsync(system.WebhookUrl(), webhook.VerifyToken, "sfida-" + Guid.NewGuid().ToString("N")))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            var body = await ok.Content.ReadAsStringAsync();
            Assert.Contains("hub.challenge", body, StringComparison.Ordinal);
            Assert.Contains("sfida-", body, StringComparison.Ordinal);
        }

        // Token errato, o segreto del percorso errato: rifiutata, senza dire quale dei due.
        using var wrongToken = await TestStravaServer.SendWebhookVerificationAsync(system.WebhookUrl(), "token-sbagliato", "x");
        using var wrongPath = await TestStravaServer.SendWebhookVerificationAsync(system.WebhookUrl("percorso-sbagliato-" + Guid.NewGuid().ToString("N")), webhook.VerifyToken, "x");
        Assert.Equal(HttpStatusCode.NotFound, wrongToken.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, wrongPath.StatusCode);
        Assert.Equal(await wrongToken.Content.ReadAsStringAsync(), await wrongPath.Content.ReadAsStringAsync());

        // Un POST di evento non e' fermato dal controllo CSRF: arriva a ingestion (200), non e' un 403 del gateway.
        var athlete = system.NewStravaAthlete();
        Assert.Equal(HttpStatusCode.OK, await system.SendWebhookAsync(system.ActivityEvent(athlete, 1234567, "create")));

        // Lo stesso gateway: un POST su /api/* senza l'intestazione resta 403, con la sessione e senza, e con l'intestazione passa il controllo.
        var noHeader = await system.Session.SendAsync(HttpMethod.Post, "/api/ingestion/strava/sync", csrf: false);
        Assert.Equal(HttpStatusCode.Forbidden, noHeader.Status);
        using var anonymous = new ServiceClient(system.Gateway.Address);
        var anonymousPost = await anonymous.SendAsync(HttpMethod.Post, "/api/ingestion/strava/sync", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Forbidden, anonymousPost.Status);
        var withHeader = await system.Session.SendAsync(HttpMethod.Post, "/api/ingestion/strava/sync", csrf: true);
        Assert.NotEqual(HttpStatusCode.Forbidden, withHeader.Status);   // 404 not-linked: il controllo CSRF e' superato
        Assert.Equal(HttpStatusCode.NotFound, withHeader.Status);

        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac006_TheWebhookDefences_WrongSubscriptionUnlinkedAthleteMalformedWrongPathBigBodyAndDuplicate_CreateNoActivityAndNoWork()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, StravaSyncSupport.Options);
        var strava = system.Strava!;
        var athlete = system.NewStravaAthlete();
        await system.LinkStravaAsync(athlete);
        await system.WaitForSyncAsync("completed");
        using var client = new ServiceClient(system.Gateway.Address);
        var webhook = system.Webhook!;
        var path = $"/webhooks/strava/{webhook.PathSecret}";
        // Forma valida con il VERO id di sottoscrizione: le varianti malformate falliscono per la malformazione, non per l'id.
        var validShape = $$$"""{"object_type":"activity","object_id":42,"aspect_type":"create","owner_id":1,"subscription_id":{{{webhook.SubscriptionId}}},"event_time":1700000000,"updates":{}}""";

        async Task<(long Events, long Jobs)> SnapshotAsync() => (await system.Db.WebhookEventCountAsync(), await system.Db.SyncJobCountAsync());
        void AssertNoDetails(ApiResponse response)
        {
            Assert.True(response.Body.Length < 400, "la risposta e' troppo ricca per non contenere dettagli: " + response.Body.Length);
            foreach (var secret in new[] { webhook.PathSecret, webhook.VerifyToken, system.Ingestion.Address, system.IngestionClientSecret })
            {
                Assert.DoesNotContain(secret, response.Body, StringComparison.Ordinal);
            }

            Assert.DoesNotContain("Exception", response.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("   at ", response.Body, StringComparison.Ordinal);
        }

        var before = await SnapshotAsync();

        // 1. id di sottoscrizione sbagliato -> 400, nessun effetto.
        var wrongSubscription = new StravaWebhookEvent("activity", 777, "create", athlete.AthleteId, webhook.SubscriptionId + 1, 1_700_000_001);
        Assert.Equal(HttpStatusCode.BadRequest, await system.SendWebhookAsync(wrongSubscription));

        // 2. malformati: non JSON, JSON di altra forma, campi mancanti, tipo sconosciuto -> 400, nessun effetto.
        foreach (var body in new[] { "non e' json", "[]", """{"object_type":"activity"}""", validShape.Replace("\"create\"", "\"explode\"", StringComparison.Ordinal), validShape.Replace("\"object_id\":42", "\"object_id\":\"42\"", StringComparison.Ordinal) })
        {
            var response = await client.SendAsync(HttpMethod.Post, path, new StringContent(body, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, response.Status);
            AssertNoDetails(response);
        }

        // 3. percorso senza il segreto (o con un altro) -> 404.
        foreach (var wrong in new[] { "/webhooks/strava/", "/webhooks/strava", "/webhooks/strava/sbagliato-" + Guid.NewGuid().ToString("N"), "/webhooks/strava/" + new string('x', 40) })
        {
            var response = await client.SendAsync(HttpMethod.Post, wrong, new StringContent(validShape, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.NotFound, response.Status);
            AssertNoDetails(response);
        }

        // 4. corpo oltre il limite: 413 dal servizio (16 KiB) e dal gateway (64 KiB, prima ancora di arrivare al servizio).
        foreach (var size in new[] { 20 * 1024, 100 * 1024 })
        {
            var big = validShape[..^2] + ",\"pad\":\"" + new string('a', size) + "\"}";
            var response = await client.SendAsync(HttpMethod.Post, path, new StringContent(big, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.Status);
            AssertNoDetails(response);
        }

        // Fino a qui: nessun evento salvato e nessun lavoro creato.
        Assert.Equal(before, await SnapshotAsync());
        Assert.Equal(0, await system.Db.SyncJobCountAsync(state: "queued"));

        // Controllo positivo: la STESSA forma, con l'id giusto, e' accettata (200). Lo e' anche per un atleta non collegato (owner 1):
        // viene salvata e poi scartata dal lavoro di smistamento, che deve chiudersi (terminale, non `failed`).
        var accepted = await client.SendAsync(HttpMethod.Post, path, new StringContent(validShape, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, accepted.Status);

        // 5. atleta non collegato a nessun utente: accettato (200, risposta immediata), poi scartato senza attivita' e senza lavori di import.
        var stranger = system.NewStravaAthlete();
        Assert.Equal(HttpStatusCode.OK, await system.SendWebhookAsync(system.ActivityEvent(stranger, 888, "create")));
        await Eventually.AssertAsync(
            async () => await system.Db.UnprocessedWebhookEventCountAsync() == 0,
            Eventually.Normal,
            "l'evento dell'atleta non collegato e' stato elaborato (scartato)");
        Assert.Equal(0, await system.Db.SyncJobCountAsync(kind: "activity_fetch"));
        Assert.Equal(0, await system.Db.SyncJobCountAsync(kind: "activity_delete"));
        await Eventually.AssertAsync(
            async () => await system.Db.SyncJobCountAsync(kind: "webhook_event", state: "queued") == 0
                && await system.Db.SyncJobCountAsync(kind: "webhook_event", state: "running") == 0,
            Eventually.Normal,
            "i lavori webhook_event degli atleti non collegati sono terminati");
        Assert.Equal(0, await system.Db.SyncJobCountAsync(kind: "webhook_event", state: "failed"));
        Assert.Equal(2, await system.Db.SyncJobCountAsync(kind: "webhook_event", state: "succeeded"));
        Assert.Empty(strava.DetailRequestsOf());
        Assert.Equal(0, (await system.Api.ListPageAsync()).Total);

        // 6. lo stesso evento valido due volte (stesso event_time): una sola riga, un solo lavoro di smistamento e un solo import.
        var activity = StravaSyncSupport.Recent(0.2);
        system.ProtectActivities(activity);
        strava.UpsertActivity(activity);
        var jobsBeforeDuplicate = await system.Db.SyncJobCountAsync(kind: "webhook_event");
        var duplicate = system.ActivityEvent(athlete, activity.Id, "create");
        Assert.Equal(HttpStatusCode.OK, await system.SendWebhookAsync(duplicate));
        Assert.Equal(HttpStatusCode.OK, await system.SendWebhookAsync(duplicate));
        await system.Api.WaitForActivityAsync(activity.ExternalId());
        Assert.Equal(1, await system.Db.WebhookEventCountAsync(activity.Id, "create"));
        Assert.Equal(jobsBeforeDuplicate + 1, await system.Db.SyncJobCountAsync(kind: "webhook_event"));
        Assert.Equal(1, await system.Db.SyncJobCountAsync(kind: "activity_fetch"));
        Assert.Equal(1L, await system.Db.OutboxTypeCountAsync(EventNames.ActivityImported));
        Assert.Single(strava.DetailRequestsOf());
        Assert.Equal(1, (await system.Api.ListPageAsync()).Total);

        system.AssertLogsContainNoPersonalData();
    }

    private static Task<DetailDto> WaitForDetailAsync(EndToEndSystem system, string externalId, Func<DetailDto, bool> done) =>
        Eventually.ValueAsync(
            async () =>
            {
                var item = await system.Api.WaitForActivityAsync(externalId);
                return await system.Api.DetailOfAsync(item.Id);
            },
            done,
            Eventually.Long,
            "il dettaglio dell'attivita' riflette l'aggiornamento",
            d => $"{d.Sport}, {d.Stream.TimeOffsetSeconds.Count} punti, {d.Segments?.Count} segmenti");
}
