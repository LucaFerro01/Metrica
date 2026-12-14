using Microsoft.Extensions.DependencyInjection;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using System.Text.Json;
using Metrica.Contracts;
using Metrica.Messaging;
using Metrica.TestInfrastructure;

namespace Metrica.Activities.Tests;

/// <summary>
/// Pubblicazione degli eventi sulle attivita' (REQ-001, REQ-002, REQ-003; AC-001, AC-004; DEC-001, DEC-002, DEC-003, DEC-004):
/// <c>ActivityStored</c> / <c>ActivityUpdated</c> con la fotografia dei dati appena scritti e <c>ActivityRemoved</c> per ogni attivita'
/// cancellata, nella stessa transazione della modifica, con l'orologio di <c>activities</c> (strettamente crescente per utente e
/// fonte) e ids deterministici. Database reale; il relay su NATS e' provato con l'host.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Events")]
public sealed class ActivityEventsTests(TimescaleFixture db, NatsFixture nats)
{
    private static readonly DateTimeOffset Clock0 = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero).AddTicks(1_234_567);

    /// <summary>Clock0 troncato al microsecondo (gli ultimi 7 ticks, 700 ns, si perdono).</summary>
    private static readonly DateTimeOffset Clock0Micro = Clock0.AddTicks(-7);

    private static readonly TimeSpan Microsecond = TimeSpan.FromTicks(10);

    // Istanti di ingestion e versioni di Strava dei messaggi: tutti ANTERIORI a Clock0 (l'orologio di activities e' un altro).
    private static readonly DateTimeOffset T1 = SourceEvents.T0.AddHours(1);
    private static readonly DateTimeOffset T2 = SourceEvents.T0.AddHours(2);
    private static readonly DateTimeOffset T3 = SourceEvents.T0.AddHours(3);

    private Task<SourceEventsRig> NewRigAsync() => SourceEventsRig.CreateAsync(db, new ManualTimeProvider(Clock0));

    // ---- ActivityStored e ActivityUpdated ------------------------------------------------------------------------------

    [Fact]
    public async Task NewImport_PublishesOneActivityStored_WithEveryFieldOfTheSnapshot_StreamIncluded()
    {
        await using var rig = await NewRigAsync();
        var userId = Guid.NewGuid();
        var imported = ImportedEvents.Valid(userId, "file", "ext-1", Sport.Swim, points: 40, laps: 3, allColumns: true);
        var data = imported.Data;

        await rig.ImportAsync(imported);

        var activity = Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));
        var published = Assert.Single(await EventsData.OutboxAsync(db, userId));
        Assert.Equal(EventNames.ActivityStoredSubject, published.Subject);
        Assert.Equal("activities.activity.stored", published.Subject);
        Assert.Equal(EventNames.ActivityStored, published.Type);
        var envelope = published.Snapshot();
        Assert.Equal(EventNames.ActivityStored, envelope.Type);
        Assert.Equal(1, envelope.Version);
        Assert.Equal(userId, envelope.UserId);
        Assert.Equal(imported.CorrelationId, envelope.CorrelationId);
        Assert.Equal(published.Id, envelope.Id);

        var snapshot = envelope.Data;
        Assert.Equal(activity.Id, snapshot.ActivityId);
        Assert.Equal("file", snapshot.Source);
        Assert.Equal("ext-1", snapshot.ExternalId);
        Assert.Equal(Sport.Swim, snapshot.Sport);
        Assert.Equal(data.StartTime, snapshot.StartTime);
        Assert.Equal(TimeSpan.Zero, snapshot.StartTime.Offset);
        Assert.Equal(3725.5, snapshot.ElapsedSeconds);
        Assert.Equal(3600.25, snapshot.MovingSeconds);
        Assert.Equal(10234.75, snapshot.DistanceMeters);
        Assert.Equal(123.4, snapshot.ElevationGainMeters);
        Assert.Equal(new ActivitySummary(148.5, 181, 230.5, 87), snapshot.Summary);
        Assert.Null(snapshot.SourceUpdatedAt);
        Assert.Equal(
            data.Laps.Select(l => new LapData(l.StartTime.ToUniversalTime(), l.ElapsedSeconds, l.DistanceMeters)).OrderBy(l => l.StartTime),
            snapshot.Laps);

        // Stream letto dai punti appena scritti, colonna per colonna (null dentro le colonne compresi).
        var stream = snapshot.Stream;
        Assert.Equal(data.Stream.TimeOffsetSeconds, stream.TimeOffsetSeconds);
        Assert.Equal(data.Stream.Latitude, stream.Latitude);
        Assert.Equal(data.Stream.Longitude, stream.Longitude);
        Assert.Equal(data.Stream.AltitudeMeters, stream.AltitudeMeters);
        Assert.Equal(data.Stream.HeartRate, stream.HeartRate);
        Assert.Equal(data.Stream.PowerWatts, stream.PowerWatts);
        Assert.Equal(data.Stream.Cadence, stream.Cadence);
        Assert.Equal(data.Stream.SpeedMetersPerSecond, stream.SpeedMetersPerSecond);
        Assert.Contains(stream.HeartRate!, v => v is null);
    }

    [Fact]
    public async Task NewImport_WithoutOptionalColumns_PublishesThemAsNullAndEmptyLaps()
    {
        await using var rig = await NewRigAsync();
        var userId = Guid.NewGuid();
        var data = ImportedEvents.Data("file", "ext-2", Sport.Run, points: 12, laps: 0) with { ElevationGainMeters = null };

        await rig.ImportAsync(ImportedEvents.Envelope(data, userId));

        var snapshot = Assert.Single(await EventsData.OutboxAsync(db, userId)).Snapshot().Data;
        Assert.Null(snapshot.ElevationGainMeters);
        Assert.Empty(snapshot.Laps);
        Assert.Equal(12, snapshot.Stream.TimeOffsetSeconds.Count);
        Assert.Null(snapshot.Stream.AltitudeMeters);
        Assert.Null(snapshot.Stream.Cadence);
        Assert.NotNull(snapshot.Stream.HeartRate);
    }

    [Fact]
    public async Task NewImport_WithNoPoints_PublishesAnEmptyStream()
    {
        await using var rig = await NewRigAsync();
        var userId = Guid.NewGuid();

        await rig.ImportAsync(ImportedEvents.Envelope(ImportedEvents.Data("file", "ext-3", Sport.Other, points: 0, laps: 0), userId));

        var snapshot = Assert.Single(await EventsData.OutboxAsync(db, userId)).Snapshot().Data;
        Assert.Empty(snapshot.Stream.TimeOffsetSeconds);
        Assert.Null(snapshot.Stream.HeartRate);
    }

    [Fact]
    public async Task NewerVersion_PublishesActivityUpdated_WithTheDataJustWritten()
    {
        await using var rig = await NewRigAsync();
        var userId = Guid.NewGuid();
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T1, sport: Sport.Run, points: 20, laps: 2));
        rig.Clock.Advance(TimeSpan.FromMinutes(5));

        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T2, sport: Sport.Swim, points: 35, laps: 4));

        var activity = Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));
        var events = await EventsData.OutboxAsync(db, userId);
        Assert.Equal(2, events.Count);
        Assert.Equal(EventNames.ActivityStored, events[0].Type);
        var updated = events[1];
        Assert.Equal(EventNames.ActivityUpdatedSubject, updated.Subject);
        Assert.Equal("activities.activity.updated", updated.Subject);
        Assert.Equal(EventNames.ActivityUpdated, updated.Type);
        var envelope = updated.Snapshot();
        Assert.Equal(EventNames.ActivityUpdated, envelope.Type);
        Assert.Equal(activity.Id, envelope.Data.ActivityId);   // stessa attivita', stesso id
        Assert.Equal(events[0].Snapshot().Data.ActivityId, envelope.Data.ActivityId);
        Assert.Equal(Sport.Swim, envelope.Data.Sport);
        Assert.Equal(T2, envelope.Data.SourceUpdatedAt);
        Assert.Equal(4, envelope.Data.Laps.Count);
        Assert.Equal(35, envelope.Data.Stream.TimeOffsetSeconds.Count);   // lo stream NUOVO, non quello vecchio
        Assert.Equal(Clock0Micro + TimeSpan.FromMinutes(5), envelope.OccurredAt);
        Assert.Equal(EnvelopeIds.ForActivityUpdated(userId, "strava", "s-1", envelope.OccurredAt), updated.Id);
    }

    [Fact]
    public async Task OccurredAt_IsTheClockOfActivitiesTruncatedToTheMicrosecond_NeverTheInstantOfIngestion()
    {
        await using var rig = await NewRigAsync();
        var userId = Guid.NewGuid();
        var imported = SourceEvents.Imported(userId, "s-1", T1);
        Assert.NotEqual(Clock0Micro, imported.OccurredAt);

        await rig.ImportAsync(imported);

        var published = Assert.Single(await EventsData.OutboxAsync(db, userId));
        Assert.Equal(Clock0Micro, published.OccurredAt);
        Assert.Equal(0, published.OccurredAt.Ticks % 10);
        Assert.Equal(Clock0Micro, await EventsData.ClockAsync(db, userId, "strava"));
    }

    [Fact]
    public async Task EnvelopeIds_AreDeterministic_AndDifferentFromTheOnesOfIngestion()
    {
        await using var rig = await NewRigAsync();
        var userId = Guid.NewGuid();
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T1));
        await rig.DeleteAsync(SourceEvents.Deleted(userId, "s-1", T2));

        var events = await EventsData.OutboxAsync(db, userId);

        Assert.Equal(2, events.Count);
        Assert.Equal(EnvelopeIds.ForActivityStored(userId, "strava", "s-1", Clock0Micro), events[0].Id);
        Assert.Equal(EnvelopeIds.ForActivityRemoved(userId, "strava", "s-1", Clock0Micro + Microsecond), events[1].Id);
        Assert.NotEqual(EnvelopeIds.ForActivity(userId, "strava", "s-1", T1), events[0].Id);
        Assert.NotEqual(EnvelopeIds.ForDeletion(userId, "strava", "s-1", T2), events[1].Id);
    }

    // ---- Messaggi ignorati: nessun evento -------------------------------------------------------------------------------

    [Fact]
    public async Task VersionNotMoreRecent_PublishesNothingMore()
    {
        await using var rig = await NewRigAsync();
        var userId = Guid.NewGuid();
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T2));

        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T2));   // stessa versione
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T1));   // piu' vecchia

        var published = Assert.Single(await EventsData.OutboxAsync(db, userId));
        Assert.Equal(EventNames.ActivityStored, published.Type);
        Assert.Equal(Clock0Micro, await EventsData.ClockAsync(db, userId, "strava"));   // l'orologio non avanza per i messaggi ignorati
    }

    [Fact]
    public async Task FileDuplicate_PublishesNothingMore()
    {
        await using var rig = await NewRigAsync();
        var userId = Guid.NewGuid();
        await rig.ImportAsync(ImportedEvents.Valid(userId, "file", "same-hash"));

        await rig.ImportAsync(ImportedEvents.Valid(userId, "file", "same-hash", sport: Sport.Run));   // altro evento, stessa chiave

        Assert.Equal(EventNames.ActivityStored, Assert.Single(await EventsData.OutboxAsync(db, userId)).Type);
    }

    [Fact]
    public async Task MessageSupersededByATombstone_PublishesNothing()
    {
        await using var rig = await NewRigAsync();
        var userId = Guid.NewGuid();
        await rig.DeleteAsync(SourceEvents.Deleted(userId, "s-1", T2));   // lapide senza attivita': nessun evento

        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T1));
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T2));

        Assert.Empty(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Empty(await EventsData.OutboxAsync(db, userId));
        Assert.Null(await EventsData.ClockAsync(db, userId, "strava"));
    }

    [Fact]
    public async Task MessageSupersededByASourceRevocation_PublishesNothing()
    {
        await using var rig = await NewRigAsync();
        var userId = Guid.NewGuid();
        await rig.RevokeAsync(SourceEvents.Revoked(userId, T2));   // nessuna attivita' da purgare

        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T1));

        Assert.Empty(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Empty(await EventsData.OutboxAsync(db, userId));
    }

    // ---- ActivityRemoved ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Delete_PublishesActivityRemoved_AfterTheStored_EvenIfTheIngestionInstantIsEarlier_AndTheClockWentBack()
    {
        await using var rig = await NewRigAsync();
        var userId = Guid.NewGuid();
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T3));
        var activity = Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));
        rig.Clock.Advance(TimeSpan.FromHours(-3));   // l'orologio di activities torna indietro
        var deletion = SourceEvents.Deleted(userId, "s-1", SourceEvents.T0);   // istante di ingestion ANTERIORE a tutto

        await rig.DeleteAsync(deletion);

        var events = await EventsData.OutboxAsync(db, userId);
        Assert.Equal(2, events.Count);
        var removed = events[1];
        Assert.Equal(EventNames.ActivityRemovedSubject, removed.Subject);
        Assert.Equal("activities.activity.deleted", removed.Subject);
        Assert.Equal(EventNames.ActivityRemoved, removed.Type);
        var envelope = removed.Removed();
        Assert.Equal(1, envelope.Version);
        Assert.Equal(userId, envelope.UserId);
        Assert.Equal(deletion.CorrelationId, envelope.CorrelationId);
        Assert.Equal(new ActivityRemoved(activity.Id, "strava", "s-1"), envelope.Data);
        Assert.True(envelope.OccurredAt > events[0].OccurredAt);
        Assert.Equal(events[0].OccurredAt + Microsecond, envelope.OccurredAt);   // l'orologio e' indietro: ultimo + 1 us
        Assert.Equal(EnvelopeIds.ForActivityRemoved(userId, "strava", "s-1", envelope.OccurredAt), removed.Id);
        Assert.Equal(envelope.OccurredAt, await EventsData.ClockAsync(db, userId, "strava"));
        // La lapide continua a usare l'istante di ingestion (la regola di ordinamento di activities non cambia).
        Assert.Equal(SourceEvents.T0.UtcDateTime, await SourceEventsData.TombstoneAsync(db, userId, "strava", "s-1"));
    }

    [Fact]
    public async Task Delete_OfAMissingActivity_PublishesNothing_AndRepeatedDelete_PublishesOnce()
    {
        await using var rig = await NewRigAsync();
        var userId = Guid.NewGuid();
        await rig.DeleteAsync(SourceEvents.Deleted(userId, "missing", T2));
        Assert.Empty(await EventsData.OutboxAsync(db, userId));

        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T3));
        var deletion = SourceEvents.Deleted(userId, "s-1", T3.AddHours(1));
        await rig.DeleteAsync(deletion);
        await rig.DeleteAsync(deletion);   // la seconda non trova piu' l'attivita'

        var events = await EventsData.OutboxAsync(db, userId);
        Assert.Equal([EventNames.ActivityStored, EventNames.ActivityRemoved], events.Select(e => e.Type).ToArray());
    }

    [Fact]
    public async Task Purge_PublishesOneActivityRemovedPerDeletedActivity_AndLeavesTheOthersAlone()
    {
        await using var rig = await NewRigAsync();
        var userId = Guid.NewGuid();
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T1));
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-2", T1));
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-3", T1));
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-new", T3));                 // piu' recente della revoca: resta
        await rig.ImportAsync(SourceEvents.Imported(userId, "f-1", null, source: "file")); // altra fonte: resta
        var stored = (await EventsData.OutboxAsync(db, userId)).ToList();
        var ids = (await ActivitiesData.ActivitiesAsync(db, userId)).ToDictionary(a => a.ExternalId, a => a.Id);

        await rig.RevokeAsync(SourceEvents.Revoked(userId, T2));   // istante di ingestion anteriore agli Stored gia' pubblicati

        var removed = (await EventsData.OutboxAsync(db, userId)).Where(e => e.Type == EventNames.ActivityRemoved).ToList();
        Assert.Equal(3, removed.Count);
        Assert.All(removed, e => Assert.Equal("activities.activity.deleted", e.Subject));
        var payloads = removed.Select(e => e.Removed()).ToList();
        Assert.Equal(
            [("s-1", ids["s-1"]), ("s-2", ids["s-2"]), ("s-3", ids["s-3"])],
            payloads.Select(p => (p.Data.ExternalId, p.Data.ActivityId)).OrderBy(p => p.ExternalId, StringComparer.Ordinal).ToArray());
        Assert.All(payloads, p => Assert.Equal("strava", p.Data.Source));
        Assert.Equal(3, removed.Select(e => e.Id).Distinct().Count());
        foreach (var p in payloads)
        {
            Assert.Equal(EnvelopeIds.ForActivityRemoved(userId, "strava", p.Data.ExternalId, p.OccurredAt), p.Id);
        }

        // Strettamente crescenti per (utente, fonte), tutti dopo l'ultimo Stored della fonte (l'orologio del test e' fermo).
        var instants = removed.Select(e => e.OccurredAt).OrderBy(i => i).ToList();
        Assert.True(instants[0] > stored.Where(e => e.Snapshot().Data.Source == "strava").Max(e => e.OccurredAt));
        Assert.Equal(instants.Count, instants.Distinct().Count());
        Assert.True(instants[2] - instants[0] >= 2 * Microsecond);
        Assert.Equal(instants[2], await EventsData.ClockAsync(db, userId, "strava"));
        Assert.Equal(Clock0Micro, await EventsData.ClockAsync(db, userId, "file"));   // la fonte "file" non e' stata toccata

        var remaining = (await ActivitiesData.ActivitiesAsync(db, userId)).Select(a => a.ExternalId).Order().ToArray();
        Assert.Equal(["f-1", "s-new"], remaining);
    }

    [Fact]
    public async Task PurgeOfASourceWithoutActivities_PublishesNothing()
    {
        await using var rig = await NewRigAsync();
        var userId = Guid.NewGuid();

        await rig.RevokeAsync(SourceEvents.Revoked(userId, T2));

        Assert.Empty(await EventsData.OutboxAsync(db, userId));
        Assert.Null(await EventsData.ClockAsync(db, userId, "strava"));
    }

    // ---- Stessa transazione: rollback -----------------------------------------------------------------------------------

    [Fact]
    public async Task Import_RolledBack_PublishesNothing_AndLeavesNoClock()
    {
        await using var rig = await NewRigAsync();
        var userId = Guid.NewGuid();

        await using (var transaction = await rig.Db.Database.BeginTransactionAsync())
        {
            await rig.Imported.HandleAsync(SourceEvents.Imported(userId, "s-1", T1), CancellationToken.None);
            await transaction.RollbackAsync();
        }

        Assert.Empty(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Empty(await EventsData.OutboxAsync(db, userId));
        Assert.Null(await EventsData.ClockAsync(db, userId, "strava"));
    }

    [Fact]
    public async Task PurgeAndDelete_RolledBack_LeaveTheActivitiesAndPublishNoRemoval()
    {
        await using var rig = await NewRigAsync();
        var userId = Guid.NewGuid();
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T1));
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-2", T1));
        var before = await EventsData.OutboxAsync(db, userId);
        var clock = await EventsData.ClockAsync(db, userId, "strava");

        await using (var transaction = await rig.Db.Database.BeginTransactionAsync())
        {
            await rig.Revoked.HandleAsync(SourceEvents.Revoked(userId, T2), CancellationToken.None);
            await transaction.RollbackAsync();
        }

        await using (var transaction = await rig.Db.Database.BeginTransactionAsync())
        {
            await rig.Deleted.HandleAsync(SourceEvents.Deleted(userId, "s-1", T2), CancellationToken.None);
            await transaction.RollbackAsync();
        }

        Assert.Equal(2, (await ActivitiesData.ActivitiesAsync(db, userId)).Count);
        Assert.Equal(before.Select(e => e.Id), (await EventsData.OutboxAsync(db, userId)).Select(e => e.Id));
        Assert.Equal(clock, await EventsData.ClockAsync(db, userId, "strava"));
        Assert.Equal(0, await SourceEventsData.TombstoneCountAsync(db, userId));
    }

    [Fact]
    public async Task EventAndChange_AreCommittedTogether_InTheTransactionOfTheHandler()
    {
        await using var rig = await NewRigAsync();
        var userId = Guid.NewGuid();
        await using var transaction = await rig.Db.Database.BeginTransactionAsync();

        await rig.Imported.HandleAsync(SourceEvents.Imported(userId, "s-1", T1), CancellationToken.None);

        // Fuori dalla transazione (altra connessione) non si vede ne' l'attivita' ne' l'evento: nessun commit del gestore.
        Assert.Empty(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Empty(await EventsData.OutboxAsync(db, userId));
        await transaction.CommitAsync();
        Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Single(await EventsData.OutboxAsync(db, userId));
    }

    // ---- Orologio strettamente crescente per (utente, fonte) --------------------------------------------------------------

    [Fact]
    public async Task ClockGoingBackwards_StillGivesStrictlyIncreasingInstants_PerUserAndSource()
    {
        await using var rig = await NewRigAsync();
        var userId = Guid.NewGuid();

        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T1));                  // Clock0
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-2", T1));                  // stesso istante: +1 us
        rig.Clock.Advance(TimeSpan.FromDays(-1));
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T2));                  // aggiornamento con orologio indietro
        await rig.ImportAsync(SourceEvents.Imported(userId, "f-1", null, source: "file")); // altra fonte: segue il proprio orologio
        rig.Clock.Advance(TimeSpan.FromDays(2));                                          // l'orologio riparte avanti
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-3", T1));

        var strava = (await EventsData.OutboxAsync(db, userId)).Where(e => e.Snapshot().Data.Source == "strava").ToList();
        Assert.Equal(
            [Clock0Micro, Clock0Micro + Microsecond, Clock0Micro + (2 * Microsecond), Clock0Micro + TimeSpan.FromDays(1)],
            strava.Select(e => e.OccurredAt).ToArray());
        var file = Assert.Single(await EventsData.OutboxAsync(db, userId), e => e.Snapshot().Data.Source == "file");
        Assert.Equal(Clock0Micro - TimeSpan.FromDays(1), file.OccurredAt);   // nessuna interferenza tra fonti
        Assert.Equal(strava.Count, strava.Select(e => e.Id).Distinct().Count());
        Assert.Equal(Clock0Micro + TimeSpan.FromDays(1), await EventsData.ClockAsync(db, userId, "strava"));
    }

    [Fact]
    public async Task TwoUsers_SameSource_HaveIndependentClocks()
    {
        await using var rig = await NewRigAsync();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());

        await rig.ImportAsync(SourceEvents.Imported(a, "s-1", T1));
        await rig.ImportAsync(SourceEvents.Imported(b, "s-1", T1));

        Assert.Equal(Clock0Micro, Assert.Single(await EventsData.OutboxAsync(db, a)).OccurredAt);
        Assert.Equal(Clock0Micro, Assert.Single(await EventsData.OutboxAsync(db, b)).OccurredAt);
    }

    // ---- Host reale: consumatore, inbox e relay su NATS ---------------------------------------------------------------------

    [Fact]
    public async Task Host_InboxDuplicatePublishesOnce_AndTheRelayDeliversTheEventToNats()
    {
        await using var scenario = await ImportScenario.CreateAsync(nats, db);
        await using var host = scenario.StartHost(new Dictionary<string, string?>
        {
            ["Consumers:ActivityImported:BackoffMilliseconds:0"] = "100",
        });
        var counters = ImportScenario.CountersOf(host);
        var imported = ImportedEvents.Valid(points: 15, laps: 2);
        var payload = ImportedEvents.Serialize(imported);

        // Stessa busta consegnata due volte: la seconda e' un duplicato dell'inbox e non pubblica nulla.
        await scenario.PublishRawAsync(payload);
        await scenario.PublishRawAsync(payload);
        await Eventually.AssertAsync(() => counters.Processed >= 1 && counters.Duplicates >= 1, TimeSpan.FromSeconds(30), "duplicato riconosciuto");

        var published = Assert.Single(await EventsData.OutboxAsync(db, imported.UserId));
        Assert.Equal(EventNames.ActivityStoredSubject, published.Subject);

        // Il relay (AddOutboxRelay) lo pubblica sullo stream EVENTS con il Nats-Msg-Id uguale all'id della busta.
        await Eventually.AssertAsync(
            async () => await IsPublishedAsync(published.Id), TimeSpan.FromSeconds(30), "evento pubblicato dal relay");
        var onStream = await ReadStoredOnStreamAsync(scenario.Js, imported.UserId);
        Assert.Equal(published.Id, Assert.Single(onStream).Id);
        Assert.Equal(imported.Data.ExternalId, onStream[0].Data.ExternalId);
    }

    private async Task<bool> IsPublishedAsync(Guid id)
    {
        await using var connection = new Npgsql.NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand("SELECT published_at IS NOT NULL FROM activities.outbox WHERE id = @i", connection);
        command.Parameters.AddWithValue("i", id);
        return await command.ExecuteScalarAsync() is true;
    }

    private static async Task<List<EventEnvelope<ActivitySnapshot>>> ReadStoredOnStreamAsync(INatsJSContext js, Guid userId)
    {
        var consumer = await js.CreateOrUpdateConsumerAsync(
            EventNames.EventsStream,
            new ConsumerConfig
            {
                Name = $"probe-{Guid.NewGuid():N}",
                FilterSubject = EventNames.ActivityStoredSubject,
                DeliverPolicy = ConsumerConfigDeliverPolicy.All,
                AckPolicy = ConsumerConfigAckPolicy.None,
                InactiveThreshold = TimeSpan.FromSeconds(30),
            });
        var pending = (int)consumer.Info.NumPending;
        var found = new List<EventEnvelope<ActivitySnapshot>>();
        if (pending == 0)
        {
            return found;
        }

        var seen = 0;
        await foreach (var message in consumer.FetchAsync<byte[]>(
            new NatsJSFetchOpts { MaxMsgs = pending, Expires = TimeSpan.FromSeconds(10) }, NatsRawSerializer<byte[]>.Default))
        {
            var envelope = JsonSerializer.Deserialize<EventEnvelope<ActivitySnapshot>>(message.Data!, ContractJson.Options)!;
            if (envelope.UserId == userId)
            {
                found.Add(envelope);
            }

            if (++seen >= pending)
            {
                break;
            }
        }

        return found;
    }

    [Fact]
    public async Task Host_ResolvesTheHandlersWithTheOutboxClockAndReader()
    {
        await using var host = ActivitiesHost.Development(db, nats);
        host.Start();
        await using var scope = host.Services.CreateAsyncScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IOutbox>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<TimeProvider>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ActivityEventPublisher>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ActivityImportedHandler>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ActivityDeletedHandler>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ActivitySourceRevokedHandler>());
        Assert.Contains(
            host.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>(),
            s => s.GetType().Name.StartsWith("OutboxRelay", StringComparison.Ordinal));
    }
}
