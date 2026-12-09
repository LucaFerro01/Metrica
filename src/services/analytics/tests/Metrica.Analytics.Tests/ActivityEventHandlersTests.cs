using System.Diagnostics;
using Metrica.Contracts;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.SnapshotEvents;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Gestori degli eventi di <c>activities</c> sul database reale (REQ-005; AC-002; DEC-002, DEC-007): salvataggio con la copia dello
/// stream, aggiornamento, cancellazione con lapide, duplicati, ordine inverso e istanti.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Consumers")]
public sealed class ActivityEventHandlersTests(TimescaleFixture db)
{
    private const string Source = "strava";

    private static string NewExternalId() => $"ext-{Guid.NewGuid():N}";

    [Fact]
    public async Task Stored_SavesEveryFieldAndTheStreamAsArrays()
    {
        var userId = Guid.NewGuid();
        var externalId = NewExternalId();
        var data = Snapshot(Source, externalId, points: 12, sourceUpdatedAt: T0.AddMinutes(-5));
        var at = T0.AddSeconds(1);

        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, data, at)));

        var row = Assert.IsType<ActivityRow>(await AnalyticsData.ActivityAsync(db, userId, Source, externalId));
        Assert.Equal(userId, row.UserId);   // sempre l'utente della busta
        Assert.Equal(data.ActivityId, row.ActivityId);
        Assert.Equal("ride", row.Sport);
        Assert.Equal(data.StartTime.UtcDateTime, row.StartTime);
        Assert.Equal(3725.5, row.ElapsedSeconds);
        Assert.Equal(3600.25, row.MovingSeconds);
        Assert.Equal(10234.75, row.DistanceMeters);
        Assert.Equal(123.4, row.ElevationGainMeters);
        Assert.Equal(148.5, row.AvgHeartRate);
        Assert.Equal(181, row.MaxHeartRate);
        Assert.Equal(230.5, row.AvgPowerWatts);
        Assert.Equal(87, row.AvgCadence);
        Assert.Equal(T0.AddMinutes(-5).UtcDateTime, row.SourceUpdatedAt);
        Assert.Equal(at.UtcDateTime, row.LastEventAt);

        using var laps = System.Text.Json.JsonDocument.Parse(row.Laps);
        Assert.Equal(2, laps.RootElement.GetArrayLength());

        // Le colonne dello stream sono array posizionali, null dentro le colonne compresi.
        Assert.Equal(data.Stream.TimeOffsetSeconds, row.TimeOffsetSeconds);
        Assert.Equal(data.Stream.HeartRate, row.HeartRate);
        Assert.Equal(data.Stream.PowerWatts, row.PowerWatts);
        Assert.Equal(data.Stream.SpeedMetersPerSecond, row.SpeedMps);
        Assert.Equal(data.Stream.Latitude, row.Latitude);
        Assert.Equal(data.Stream.Longitude, row.Longitude);
        Assert.Equal(data.Stream.AltitudeMeters, row.AltitudeMeters);
        Assert.Contains(row.HeartRate!, v => v is null);
    }

    [Fact]
    public async Task Stored_WithMissingColumnsAndNullValues_KeepsAbsentColumnsNullAndNullsInTheArrays()
    {
        var userId = Guid.NewGuid();
        var externalId = NewExternalId();
        var data = Snapshot(Source, externalId, points: 20, allColumns: false) with
        {
            ElevationGainMeters = null,
            Summary = new ActivitySummary(null, null, null, null),
            Laps = [],
            Stream = Stream(20, allColumns: false) with { PowerWatts = [.. Enumerable.Repeat<double?>(null, 20)] },
        };

        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, data, T0)));

        var row = Assert.IsType<ActivityRow>(await AnalyticsData.ActivityAsync(db, userId, Source, externalId));
        Assert.Null(row.ElevationGainMeters);
        Assert.Null(row.AvgHeartRate);
        Assert.Null(row.MaxHeartRate);
        Assert.Null(row.AvgPowerWatts);
        Assert.Null(row.AvgCadence);
        Assert.Null(row.SourceUpdatedAt);
        Assert.Equal("[]", row.Laps);
        Assert.Equal(20, row.TimeOffsetSeconds.Length);
        Assert.NotNull(row.HeartRate);                    // presente, con qualche null
        Assert.Null(row.Latitude);                        // colonna assente: NULL, non array vuoto
        Assert.Null(row.Longitude);
        Assert.Null(row.AltitudeMeters);
        Assert.Null(row.SpeedMps);
        Assert.Equal(20, row.PowerWatts!.Length);         // colonna presente ma tutta nulla: array di null, diverso da assente
        Assert.All(row.PowerWatts, v => Assert.Null(v));
    }

    [Fact]
    public async Task Stored_WithOneHundredThousandPoints_IsSavedWholeAndInReasonableTime()
    {
        var userId = Guid.NewGuid();
        var externalId = NewExternalId();
        var data = Snapshot(Source, externalId, points: StreamLimits.MaxPoints, laps: 0);

        var watch = Stopwatch.StartNew();
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, data, T0)));
        watch.Stop();

        var row = Assert.IsType<ActivityRow>(await AnalyticsData.ActivityAsync(db, userId, Source, externalId));
        Assert.Equal(StreamLimits.MaxPoints, row.TimeOffsetSeconds.Length);
        Assert.Equal(StreamLimits.MaxPoints, row.HeartRate!.Length);
        Assert.Equal(StreamLimits.MaxPoints, row.Longitude!.Length);
        Assert.Equal(data.Stream.TimeOffsetSeconds[^1], row.TimeOffsetSeconds[^1]);
        Assert.Equal(data.Stream.PowerWatts![StreamLimits.MaxPoints - 1], row.PowerWatts![^1]);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), $"salvataggio troppo lento: {watch.Elapsed}");
    }

    [Fact]
    public async Task SameEventTwice_LeavesTheSameState()
    {
        var userId = Guid.NewGuid();
        var externalId = NewExternalId();
        var envelope = Stored(userId, Snapshot(Source, externalId), T0);

        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(envelope));
        var first = await AnalyticsData.StateAsync(db, userId, Source, externalId);
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(envelope));   // stesso evento: non e' piu' recente di se stesso

        Assert.Equal(first, await AnalyticsData.StateAsync(db, userId, Source, externalId));
        Assert.Equal(1, await AnalyticsData.CountAsync(db, "activities", userId));
    }

    [Fact]
    public async Task NewerUpdate_ReplacesTheDataAndTheStream_AndKeepsTheSameRow()
    {
        var userId = Guid.NewGuid();
        var externalId = NewExternalId();
        var activityId = Guid.NewGuid();
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, Snapshot(Source, externalId, activityId, points: 10, distance: 1000), T0)));
        var before = Assert.IsType<ActivityRow>(await AnalyticsData.ActivityAsync(db, userId, Source, externalId));

        var update = Snapshot(Source, externalId, activityId, points: 25, distance: 2000, laps: 4, sport: Sport.Run);
        await Apply.InTransactionAsync(db, new AppliedEvent.Updated(Updated(userId, update, T0.AddSeconds(5))));

        var after = Assert.IsType<ActivityRow>(await AnalyticsData.ActivityAsync(db, userId, Source, externalId));
        Assert.Equal(before.Id, after.Id);   // la riga e' la stessa: le metriche future puntano a lei
        Assert.Equal(2000, after.DistanceMeters);
        Assert.Equal("run", after.Sport);
        Assert.Equal(25, after.TimeOffsetSeconds.Length);
        Assert.Equal(25, after.HeartRate!.Length);
        Assert.Equal(T0.AddSeconds(5).UtcDateTime, after.LastEventAt);
        Assert.Equal(1, await AnalyticsData.CountAsync(db, "activities", userId));
    }

    [Fact]
    public async Task UpdateWithANewActivitiesId_UpdatesTheLinkAndNotTheRowId()
    {
        var userId = Guid.NewGuid();
        var externalId = NewExternalId();
        var oldId = Guid.NewGuid();
        var newId = Guid.NewGuid();
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, Snapshot(Source, externalId, oldId), T0)));
        var before = Assert.IsType<ActivityRow>(await AnalyticsData.ActivityAsync(db, userId, Source, externalId));

        await Apply.InTransactionAsync(db, new AppliedEvent.Updated(Updated(userId, Snapshot(Source, externalId, newId), T0.AddSeconds(1))));

        var after = Assert.IsType<ActivityRow>(await AnalyticsData.ActivityAsync(db, userId, Source, externalId));
        Assert.Equal(newId, after.ActivityId);
        Assert.Equal(before.Id, after.Id);
    }

    [Fact]
    public async Task OlderUpdate_AfterANewerOne_IsIgnored()
    {
        var userId = Guid.NewGuid();
        var externalId = NewExternalId();
        var activityId = Guid.NewGuid();
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, Snapshot(Source, externalId, activityId, distance: 1000), T0)));
        await Apply.InTransactionAsync(db, new AppliedEvent.Updated(Updated(userId, Snapshot(Source, externalId, activityId, distance: 3000), T0.AddSeconds(10))));

        await Apply.InTransactionAsync(db, new AppliedEvent.Updated(Updated(userId, Snapshot(Source, externalId, activityId, distance: 2000), T0.AddSeconds(5))));

        var row = Assert.IsType<ActivityRow>(await AnalyticsData.ActivityAsync(db, userId, Source, externalId));
        Assert.Equal(3000, row.DistanceMeters);
        Assert.Equal(T0.AddSeconds(10).UtcDateTime, row.LastEventAt);
    }

    [Fact]
    public async Task Update_ArrivingBeforeTheStored_IsAnInsert_AndTheOlderStoredDoesNotOverwriteIt()
    {
        var userId = Guid.NewGuid();
        var externalId = NewExternalId();
        var activityId = Guid.NewGuid();

        // ActivityUpdated per una chiave sconosciuta: inserimento.
        await Apply.InTransactionAsync(db, new AppliedEvent.Updated(Updated(userId, Snapshot(Source, externalId, activityId, distance: 2000), T0.AddSeconds(5))));
        Assert.Equal(2000, (await AnalyticsData.ActivityAsync(db, userId, Source, externalId))!.DistanceMeters);

        // Il salvataggio originale, piu' vecchio, arriva dopo: ignorato (ordine inverso).
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, Snapshot(Source, externalId, activityId, distance: 1000), T0)));

        var row = Assert.IsType<ActivityRow>(await AnalyticsData.ActivityAsync(db, userId, Source, externalId));
        Assert.Equal(2000, row.DistanceMeters);
        Assert.Equal(T0.AddSeconds(5).UtcDateTime, row.LastEventAt);
    }

    [Fact]
    public async Task Removed_DeletesTheActivityWithItsMetricsAndRecords_AndWritesTheTombstoneAtItsInstant()
    {
        var userId = Guid.NewGuid();
        var externalId = NewExternalId();
        // Le metriche e i record li scrive il calcolo che segue il salvataggio: una pedalata con potenza continua ne ha cinque.
        var data = Streams.Activity(externalId, Sport.Ride, Streams.Build(3601, power: _ => 200.0), source: Source);
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, data, T0)));
        Assert.NotNull(await AnalyticsData.ActivityAsync(db, userId, Source, externalId));
        Assert.Equal(1, await AnalyticsData.CountAsync(db, "activity_metrics", userId));
        Assert.Equal(5, await AnalyticsData.CountAsync(db, "best_efforts", userId));

        await Apply.InTransactionAsync(db, new AppliedEvent.Removed(Removed(userId, Source, externalId, T0.AddSeconds(3))));

        Assert.Null(await AnalyticsData.ActivityAsync(db, userId, Source, externalId));
        Assert.Equal(0, await AnalyticsData.CountAsync(db, "activity_metrics", userId));   // ON DELETE CASCADE
        Assert.Equal(0, await AnalyticsData.CountAsync(db, "best_efforts", userId));
        Assert.Equal(T0.AddSeconds(3).UtcDateTime, await AnalyticsData.TombstoneAsync(db, userId, Source, externalId));
    }

    [Fact]
    public async Task Removed_ForAnUnknownKey_WritesOnlyTheTombstone()
    {
        var userId = Guid.NewGuid();
        var externalId = NewExternalId();

        await Apply.InTransactionAsync(db, new AppliedEvent.Removed(Removed(userId, Source, externalId, T0)));

        Assert.Null(await AnalyticsData.ActivityAsync(db, userId, Source, externalId));
        Assert.Equal(T0.UtcDateTime, await AnalyticsData.TombstoneAsync(db, userId, Source, externalId));
    }

    [Fact]
    public async Task OlderStored_AfterARemoval_IsIgnored_AndTheActivityDoesNotComeBack()
    {
        var userId = Guid.NewGuid();
        var externalId = NewExternalId();
        await Apply.InTransactionAsync(db, new AppliedEvent.Removed(Removed(userId, Source, externalId, T0.AddSeconds(10))));

        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, Snapshot(Source, externalId), T0.AddSeconds(2))));
        await Apply.InTransactionAsync(db, new AppliedEvent.Updated(Updated(userId, Snapshot(Source, externalId), T0.AddSeconds(9))));

        Assert.Null(await AnalyticsData.ActivityAsync(db, userId, Source, externalId));
        Assert.Equal(T0.AddSeconds(10).UtcDateTime, await AnalyticsData.TombstoneAsync(db, userId, Source, externalId));
    }

    [Fact]
    public async Task RemovedAfterANewerStored_IsIgnored_AndNoTombstoneIsWritten()
    {
        var userId = Guid.NewGuid();
        var externalId = NewExternalId();
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, Snapshot(Source, externalId), T0.AddSeconds(10))));

        await Apply.InTransactionAsync(db, new AppliedEvent.Removed(Removed(userId, Source, externalId, T0.AddSeconds(4))));

        Assert.NotNull(await AnalyticsData.ActivityAsync(db, userId, Source, externalId));
        Assert.Null(await AnalyticsData.TombstoneAsync(db, userId, Source, externalId));
    }

    [Fact]
    public async Task NewerStored_AfterTheTombstone_BringsTheActivityBack_AndTheTombstoneGoes()
    {
        // Una nuova versione con istante piu' recente della cancellazione e' un nuovo salvataggio reale di activities (la stessa
        // chiave importata di nuovo): l'attivita' rinasce con i dati nuovi e la lapide, ormai superata, non resta.
        var userId = Guid.NewGuid();
        var externalId = NewExternalId();
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, Snapshot(Source, externalId, distance: 1000), T0)));
        await Apply.InTransactionAsync(db, new AppliedEvent.Removed(Removed(userId, Source, externalId, T0.AddSeconds(5))));
        var newId = Guid.NewGuid();

        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, Snapshot(Source, externalId, newId, distance: 7000), T0.AddSeconds(9))));

        var row = Assert.IsType<ActivityRow>(await AnalyticsData.ActivityAsync(db, userId, Source, externalId));
        Assert.Equal(7000, row.DistanceMeters);
        Assert.Equal(newId, row.ActivityId);
        Assert.Equal(T0.AddSeconds(9).UtcDateTime, row.LastEventAt);
        Assert.Null(await AnalyticsData.TombstoneAsync(db, userId, Source, externalId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SameInstant_TheRemovalWins_InAnyOrder(bool removalFirst)
    {
        var userId = Guid.NewGuid();
        var externalId = NewExternalId();
        var stored = new AppliedEvent.Stored(Stored(userId, Snapshot(Source, externalId), T0));
        var removed = new AppliedEvent.Removed(Removed(userId, Source, externalId, T0));

        await Apply.AllAsync(db, removalFirst ? [removed, stored] : [stored, removed]);

        Assert.Null(await AnalyticsData.ActivityAsync(db, userId, Source, externalId));
        Assert.Equal(T0.UtcDateTime, await AnalyticsData.TombstoneAsync(db, userId, Source, externalId));
    }

    [Fact]
    public async Task Instants_AreComparedAtTheStoredMicrosecondResolution()
    {
        var userId = Guid.NewGuid();
        var externalId = NewExternalId();
        var firstAt = T0.AddTicks(1234567);   // .1234567 s: 100 ns oltre il microsecondo
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, Snapshot(Source, externalId, distance: 1000), firstAt)));

        // Stesso microsecondo dopo il troncamento (.1234569): non e' strettamente piu' recente, quindi e' ignorato.
        await Apply.InTransactionAsync(db, new AppliedEvent.Updated(Updated(userId, Snapshot(Source, externalId, distance: 2000), T0.AddTicks(1234569))));
        var row = Assert.IsType<ActivityRow>(await AnalyticsData.ActivityAsync(db, userId, Source, externalId));
        Assert.Equal(1000, row.DistanceMeters);
        Assert.Equal(T0.AddTicks(1234560).UtcDateTime, row.LastEventAt);   // troncato, non arrotondato

        // Un microsecondo dopo: applicato.
        await Apply.InTransactionAsync(db, new AppliedEvent.Updated(Updated(userId, Snapshot(Source, externalId, distance: 3000), T0.AddTicks(1234570))));
        Assert.Equal(3000, (await AnalyticsData.ActivityAsync(db, userId, Source, externalId))!.DistanceMeters);
    }

    [Fact]
    public async Task EventsOfAnotherUserSourceOrExternalId_DoNotTouchTheActivity()
    {
        var userId = Guid.NewGuid();
        var externalId = NewExternalId();
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, Snapshot(Source, externalId), T0)));

        await Apply.InTransactionAsync(db, new AppliedEvent.Removed(Removed(Guid.NewGuid(), Source, externalId, T0.AddSeconds(5))));
        await Apply.InTransactionAsync(db, new AppliedEvent.Removed(Removed(userId, "file", externalId, T0.AddSeconds(5))));
        await Apply.InTransactionAsync(db, new AppliedEvent.Removed(Removed(userId, Source, NewExternalId(), T0.AddSeconds(5))));

        Assert.NotNull(await AnalyticsData.ActivityAsync(db, userId, Source, externalId));
        Assert.Null(await AnalyticsData.TombstoneAsync(db, userId, Source, externalId));
    }

    [Fact]
    public async Task Handler_WithoutATransaction_Throws_BeforeWriting()
    {
        await MigratedDatabase.EnsureAsync(db);
        await using var context = MigratedDatabase.NewContext(db);
        var userId = Guid.NewGuid();
        var externalId = NewExternalId();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ActivityStoredHandler(context, TestCalculator.For(context)).HandleAsync(Stored(userId, Snapshot(Source, externalId), T0), CancellationToken.None));

        Assert.Null(await AnalyticsData.ActivityAsync(db, userId, Source, externalId));
    }

    [Fact]
    public async Task Handler_DoesNotCommitByItself_AndRollbackLeavesNothing()
    {
        await MigratedDatabase.EnsureAsync(db);
        await using var context = MigratedDatabase.NewContext(db);
        var userId = Guid.NewGuid();
        var externalId = NewExternalId();
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            await new ActivityStoredHandler(context, TestCalculator.For(context)).HandleAsync(Stored(userId, Snapshot(Source, externalId), T0), CancellationToken.None);
            Assert.Null(await AnalyticsData.ActivityAsync(db, userId, Source, externalId));   // fuori dalla transazione non si vede
            await transaction.RollbackAsync();
        }

        Assert.Null(await AnalyticsData.ActivityAsync(db, userId, Source, externalId));
    }
}
