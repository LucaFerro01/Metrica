using System.Net;
using Metrica.Contracts;
using Metrica.IntegrationTests.Support;
using Metrica.TestInfrastructure;

namespace Metrica.IntegrationTests.Scenarios;

/// <summary>
/// strava-sync T14, recupero storico con i quattro servizi veri e il finto Strava (REQ-011, REQ-012, REQ-015, REQ-017):
/// AC-001 (12 mesi, stream e segmenti, stato completato), AC-009 (429 a meta' e ripresa), AC-010 (riavvio di ingestion a meta'),
/// AC-018 (casi anomali di importazione). Il collegamento e' quello vero: il browser collega Strava dal profilo, identity pubblica
/// <c>ConnectionLinked</c>, ingestion lo consuma e avvia il recupero.
/// </summary>
[Collection(E2eCollection.Name)]
[Trait("Category", StravaSyncSupport.Category)]
public sealed class StravaSyncBackfillTests(TimescaleFixture db, NatsFixture nats)
{
    [Fact]
    public async Task Ac001_TheLinkStartsA12MonthHistory_25RecentActivitiesWithStreamsAndSegments_NotTheOld5_AndTheStateIsCompleted()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, StravaSyncSupport.Options);
        var strava = system.Strava!;

        var recent = Enumerable.Range(0, 25).Select(i => StravaSyncSupport.Recent(1 + (i * 13), points: 6, segments: 2)).ToList();
        var old = Enumerable.Range(0, 5).Select(i => StravaSyncSupport.Recent(400 + (i * 20))).ToList();
        strava.SetActivities(recent.Concat(old).OrderBy(_ => Guid.NewGuid()));
        system.ProtectActivities([.. recent, .. old]);

        var athlete = system.NewStravaAthlete();
        await system.LinkStravaAsync(athlete);

        var status = await system.WaitForSyncAsync("completed");
        Assert.Equal(25, status.FoundCount);
        Assert.Equal(25, status.ImportedCount);
        Assert.Equal(0, status.FailedCount);
        Assert.Null(status.ErrorCode);
        Assert.NotNull(status.LastSyncedAt);

        // Le 25 attivita' degli ultimi 12 mesi, dalla piu' recente, tutte con fonte strava; nessuna delle 5 vecchie.
        var items = await system.WaitForStravaActivitiesAsync(25);
        Assert.Equal(recent.OrderByDescending(a => a.StartDate).Select(a => a.ExternalId()), items.Select(i => i.ExternalId));
        Assert.All(items, i => Assert.Equal("strava", i.Source));
        Assert.Equal(25, (await system.Api.ListPageAsync("?pageSize=100")).Total);
        Assert.Empty(items.Select(i => i.ExternalId).Intersect(old.Select(a => a.ExternalId())));
        Assert.Empty(strava.DetailRequestsOf().Intersect(old.Select(a => a.Id)));

        // "Dalla piu' recente": e' l'ordine in cui ingestion ha chiesto i dettagli a Strava.
        Assert.Equal(recent.OrderByDescending(a => a.StartDate).Select(a => a.Id), strava.DetailRequestsOf());

        // Stream e segmenti arrivati davvero in activities, fino al database.
        var scripted = recent.OrderByDescending(a => a.StartDate).First();
        var detail = await system.Api.DetailOfAsync(items[0].Id);
        Assert.Equal("strava", detail.Source);
        Assert.Equal(6, detail.Stream.TimeOffsetSeconds.Count);
        Assert.NotNull(detail.Stream.Latitude);
        Assert.NotNull(detail.Stream.HeartRate);
        Assert.Equal(scripted.Segments.Select(s => s.SegmentName), detail.Segments!.Select(s => s.Name));
        Assert.Equal(scripted.Segments.Select(s => s.SegmentId.ToString()), detail.Segments!.Select(s => s.ExternalSegmentId));
        Assert.Equal(2, await system.Db.SegmentCountAsync(detail.Id));
        Assert.Equal(6, await system.Db.StreamPointCountAsync(detail.Id));
        var rows = await system.Db.ActivitiesOfAsync(system.UserId);
        Assert.Equal(25, rows.Count);
        Assert.All(rows, r => Assert.Equal("strava", r.Source));
        Assert.Equal(25 * 2, await system.Db.SegmentTotalAsync());
        Assert.Equal(25 * 6, await system.Db.StreamPointTotalAsync());   // 25 attivita' x 6 punti
        Assert.Equal(25L, await system.Db.OutboxTypeCountAsync(EventNames.ActivityImported));

        // Nessun errore e nessuna perdita nei log (token di Strava, nomi, coordinate, segreti del webhook e del client di servizio).
        Assert.Equal(0, await system.NatsProbe.DlqCountAsync());
        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac009_A429MidWay_PausesWithoutLosingOrDuplicating_AndAWebhookEventDuringThePauseGoesFirstWhenItResumes()
    {
        await StravaSyncSupport.WaitPastQuarterHourBoundaryAsync();   // la pausa vale fino al prossimo quarto d'ora: non deve scadere da sola
        await using var system = await EndToEndSystem.StartAsync(db, nats, StravaSyncSupport.Options);
        var strava = system.Strava!;
        var activities = Enumerable.Range(0, 12).Select(i => StravaSyncSupport.Recent(1 + (i * 3))).ToList();
        var fresh = StravaSyncSupport.Recent(0.05);
        system.ProtectActivities([.. activities, fresh]);
        strava.SetActivities(activities);
        strava.ApiDelay = TimeSpan.FromMilliseconds(150);   // il recupero dura abbastanza da fermarlo a meta'

        var athlete = system.NewStravaAthlete();
        await system.LinkStravaAsync(athlete);
        await Eventually.AssertAsync(
            () => Task.FromResult(strava.ApiRequestsEndingWith("/streams").Count >= 3),
            Eventually.Normal,
            "almeno tre attivita' sono gia' state scaricate");

        // Da qui Strava risponde 429: il limitatore registra la pausa nel database.
        strava.ApiFaultAlways = StravaApiFault.TooManyRequests;
        var pausedUntil = await Eventually.ValueAsync(
            () => system.Db.RatePausedUntilAsync(),
            p => p is not null,
            Eventually.Normal,
            "ingestion ha registrato la pausa per il 429");
        Assert.True(pausedUntil > DateTimeOffset.UtcNow, "la pausa deve arrivare al prossimo reset, nel futuro");
        strava.ApiFaultAlways = null;

        // Sospeso, non perso: nessuna richiesta a Strava, nessun lavoro fallito, lo stato resta in corso e dichiara la pausa.
        var requestsAtPause = strava.ApiRequestCount;
        // 1,5 s > Sync:BackoffBaseSeconds (1): un lavoro che ritentasse da solo con il backoff avrebbe gia' fatto una richiesta.
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        Assert.Equal(requestsAtPause, strava.ApiRequestCount);
        Assert.Equal(0, await system.Db.SyncJobCountAsync(state: "failed"));
        var paused = await system.SyncStatusAsync();
        Assert.Equal("running", paused.Status);
        Assert.NotNull(paused.PausedUntil);
        var importedBeforeReset = (await system.Api.ListPageAsync("?source=strava&pageSize=100")).Total;
        Assert.InRange(importedBeforeReset, 1, 11);

        // Un evento del webhook durante la pausa: accettato subito, il lavoro e' in coda con priorita' alta.
        strava.UpsertActivity(fresh);
        await system.SendAcceptedWebhookAsync(system.ActivityEvent(athlete, fresh.Id, "create"));
        Assert.Equal(1, await system.Db.SyncJobCountAsync(kind: "activity_fetch", state: "queued", dedupKey: $"activity:{fresh.Id}"));
        Assert.Equal(requestsAtPause, strava.ApiRequestCount);

        // Il reset della finestra (simulato nel database: quello vero e' fra minuti): riprende senza perdere ne' duplicare.
        await system.Db.ResetRateWindowAsync();
        var final = await system.WaitForSyncAsync("completed");
        Assert.Equal(12, final.FoundCount);
        Assert.Equal(12, final.ImportedCount);
        Assert.Equal(0, final.FailedCount);
        Assert.Null(final.PausedUntil);
        var items = await system.WaitForStravaActivitiesAsync(13);
        Assert.Equal(13, items.Select(i => i.ExternalId).Distinct().Count());
        Assert.Equal(
            activities.Append(fresh).Select(a => a.ExternalId()).Order(),
            items.Select(i => i.ExternalId).Order());
        Assert.Equal(13L, await system.Db.OutboxTypeCountAsync(EventNames.ActivityImported));

        // Priorita': dopo il reset la prima attivita' richiesta a Strava e' quella del webhook, davanti a quelle del recupero rimaste.
        var afterReset = strava.DetailRequestsOf(skip: requestsAtPause);
        Assert.Equal(fresh.Id, afterReset[0]);
        Assert.Equal(0, await system.NatsProbe.DlqCountAsync());
        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac010_RestartingIngestionMidHistory_ResumesFromWhereItWas_WithoutDuplicates()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, StravaSyncSupport.Options);
        var strava = system.Strava!;
        var activities = Enumerable.Range(0, 12).Select(i => StravaSyncSupport.Recent(1 + (i * 3))).ToList();
        system.ProtectActivities([.. activities]);
        strava.SetActivities(activities);
        strava.ApiDelay = TimeSpan.FromMilliseconds(200);

        await system.LinkStravaAsync(system.NewStravaAthlete());
        await Eventually.AssertAsync(
            () => Task.FromResult(strava.ApiRequestsEndingWith("/streams").Count >= 3),
            Eventually.Normal,
            "il recupero e' a meta'");
        Assert.Equal("running", (await system.SyncStatusAsync()).Status);

        var requestsBeforeRestart = strava.ApiRequestCount;
        await system.RestartIngestionAsync();

        var final = await system.WaitForSyncAsync("completed");
        Assert.Equal(12, final.FoundCount);
        Assert.Equal(12, final.ImportedCount);
        Assert.Equal(0, final.FailedCount);
        var items = await system.WaitForStravaActivitiesAsync(12);
        Assert.Equal(activities.Select(a => a.ExternalId()).Order(), items.Select(i => i.ExternalId).Order());

        // Nessun duplicato: una pubblicazione per attivita' e una riga per attivita'; l'elenco non e' stato richiesto da capo.
        Assert.Equal(12L, await system.Db.OutboxTypeCountAsync(EventNames.ActivityImported));
        Assert.Equal(12, (await system.Db.ActivitiesOfAsync(system.UserId)).Select(r => r.ExternalId).Distinct().Count());
        // L'elenco non e' stato richiesto da capo: ogni pagina una sola volta (la prima, e la seconda vuota che chiude la paginazione).
        Assert.Equal(["1", "2"], strava.ApiRequestsEndingWith("/athlete/activities").Select(r => r.Query["page"]));
        Assert.True(strava.ApiRequestCount > requestsBeforeRestart, "dopo il riavvio il recupero deve riprendere");
        Assert.Equal(0, await system.NatsProbe.DlqCountAsync());
        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac018_UnusualActivities_AreImportedWithoutErrors_NoStreamOtherSportReducedStreamNoSegments()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, StravaSyncSupport.Options);
        var strava = system.Strava!;

        var withoutStream = StravaSyncSupport.Recent(1, withStreams: false, segments: 1);
        var unknownSport = StravaSyncSupport.Recent(2, sport: "Yoga");
        var overTheCap = StravaSyncSupport.Recent(3, segments: 1) with { Streams = StravaSyncSupport.SecondBySecond(StreamLimits.MaxPoints + 50) };
        var withoutSegments = StravaSyncSupport.Recent(4, segments: 0);
        strava.SetActivities([withoutStream, unknownSport, overTheCap, withoutSegments]);
        system.ProtectActivities(withoutStream, unknownSport, overTheCap, withoutSegments);

        await system.LinkStravaAsync(system.NewStravaAthlete());
        var status = await system.WaitForSyncAsync("completed");
        Assert.Equal(4, status.ImportedCount);
        Assert.Equal(0, status.FailedCount);
        Assert.Null(status.ErrorCode);
        var items = await system.WaitForStravaActivitiesAsync(4);

        // Senza stream: solo il riepilogo (nessun punto), e il giro resta quello dell'attivita'.
        var noStream = await system.Api.DetailOfAsync(items.Single(i => i.ExternalId == withoutStream.ExternalId()).Id);
        Assert.Empty(noStream.Stream.TimeOffsetSeconds);
        Assert.Equal(0, await system.Db.StreamPointCountAsync(noStream.Id));
        Expect.Close(withoutStream.Distance, noStream.DistanceMeters, 0.01, "distanza senza stream");

        // Sport non previsto: other (con il suo stream).
        var other = items.Single(i => i.ExternalId == unknownSport.ExternalId());
        Assert.Equal("other", other.Sport);
        Assert.Equal(6, (await system.Api.DetailOfAsync(other.Id)).Stream.TimeOffsetSeconds.Count);

        // Oltre il tetto: ridotto al tetto, primo e ultimo punto compresi (regola documentata), segmenti ancora presenti.
        var capped = await system.Api.DetailOfAsync(items.Single(i => i.ExternalId == overTheCap.ExternalId()).Id);
        Assert.Equal(StreamLimits.MaxPoints, await system.Db.StreamPointCountAsync(capped.Id));   // nel database: il tetto
        Assert.Equal(1000, capped.Stream.TimeOffsetSeconds.Count);   // l'API ne restituisce al piu' 1000 (maxPoints predefinito), primo e ultimo compresi
        Expect.Close(0, capped.Stream.TimeOffsetSeconds[0], 0.0005, "primo punto");
        Expect.Close(StreamLimits.MaxPoints + 49, capped.Stream.TimeOffsetSeconds[^1], 0.0005, "ultimo punto");
        Assert.Equal(1, await system.Db.SegmentCountAsync(capped.Id));

        // Nessun segmento: nessuna riga e un elenco vuoto nell'API.
        var noSegments = await system.Api.DetailOfAsync(items.Single(i => i.ExternalId == withoutSegments.ExternalId()).Id);
        Assert.Empty(noSegments.Segments!);
        Assert.Equal(0, await system.Db.SegmentCountAsync(noSegments.Id));

        Assert.Equal(0, await system.NatsProbe.DlqCountAsync());
        Assert.Equal(0, await system.Db.SyncJobCountAsync(state: "failed"));
        system.AssertLogsContainNoPersonalData();
    }
}
