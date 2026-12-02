using System.Text.Json;
using Metrica.Contracts;
using Metrica.Messaging;
using Metrica.TestInfrastructure;

namespace Metrica.Activities.Tests;

/// <summary>
/// Aggiornamento di un'attivita' esistente e segmenti (REQ-017, REQ-018, REQ-019; AC-003, AC-012, AC-014; DEC-005, DEC-017):
/// un messaggio con <c>SourceUpdatedAt</c> piu' recente sostituisce in modo atomico riepilogo, giri, stream e segmenti; uno
/// uguale o piu' vecchio non fa nulla. Gestori chiamati direttamente su un database reale.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Upsert")]
[Trait("Category", "Persistence")]
public sealed class ActivityUpsertTests(TimescaleFixture db)
{
    private static readonly DateTimeOffset T1 = SourceEvents.T0.AddHours(1);
    private static readonly DateTimeOffset T2 = SourceEvents.T0.AddHours(2);
    private static readonly DateTimeOffset T3 = SourceEvents.T0.AddHours(3);

    [Fact]
    public async Task NewActivity_WithSourceUpdatedAtAndSegments_StoresThemAll()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        var segments = SourceEvents.Segments(3);

        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T1, points: 25, laps: 2, segments: segments));

        var activity = Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Equal(T1.UtcDateTime, await SourceEventsData.SourceUpdatedAtAsync(db, activity.Id));
        Assert.Equal(25, await StreamTestData.CountAsync(db, activity.Id));
        Assert.Equal(2, (await ActivitiesData.LapsAsync(db, activity.Id)).Count);
        var stored = await SourceEventsData.SegmentsAsync(db, activity.Id);
        Assert.Equal(3, stored.Count);
        Assert.Equal(("seg-0", "Salita seg 0", 500.5, 100.25, 60.5, 160.75, (short?)1, (short?)null),
            (stored[0].ExternalSegmentId, stored[0].Name, stored[0].DistanceMeters, stored[0].ElapsedSeconds, stored[0].StartOffsetSeconds, stored[0].EndOffsetSeconds, stored[0].PrRank, stored[0].KomRank));
        Assert.Equal((short?)3, stored[1].KomRank);
        Assert.All(stored, s => Assert.Equal(activity.Id, s.ActivityId));
    }

    [Fact]
    public async Task NewActivity_WithoutOptionalFields_HasNoSourceUpdatedAtAndNoSegments()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();

        await rig.ImportAsync(SourceEvents.Imported(userId, "f-1", null, source: "file"));

        var activity = Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Null(await SourceEventsData.SourceUpdatedAtAsync(db, activity.Id));
        Assert.Empty(await SourceEventsData.SegmentsAsync(db, activity.Id));
    }

    [Fact]
    public async Task NewerMessage_ReplacesSummaryLapsStreamAndSegments_WithoutDuplicates()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T1, sport: Sport.Run, points: 30, laps: 4, segments: SourceEvents.Segments(5, "old")));
        var before = Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));

        var updated = SourceEvents.Imported(userId, "s-1", T2, sport: Sport.Ride, points: 12, laps: 1, segments: SourceEvents.Segments(2, "new"));
        updated = updated with { Data = updated.Data with { ElapsedSeconds = 999.5, DistanceMeters = 4321.25, Summary = new ActivitySummary(100, 150, null, null) } };
        await rig.ImportAsync(updated);

        var after = Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Equal(before.Id, after.Id);                 // stessa riga: non si ricrea
        Assert.Equal(before.CreatedAt, after.CreatedAt);   // la data di creazione resta
        Assert.Equal("ride", after.Sport);
        Assert.Equal(999.5, after.ElapsedSeconds);
        Assert.Equal(4321.25, after.DistanceMeters);
        Assert.Equal(100, after.AvgHeartRate);
        Assert.Null(after.AvgPowerWatts);
        Assert.Equal(T2.UtcDateTime, await SourceEventsData.SourceUpdatedAtAsync(db, after.Id));
        Assert.Single(await ActivitiesData.LapsAsync(db, after.Id));
        Assert.Equal(12, await StreamTestData.CountAsync(db, after.Id));
        var segments = await SourceEventsData.SegmentsAsync(db, after.Id);
        Assert.Equal(["new-0", "new-1"], segments.Select(s => s.ExternalSegmentId).ToArray());
    }

    [Fact]
    public async Task NewerMessage_WithoutSegments_RemovesTheOldOnes()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T1, segments: SourceEvents.Segments(3)));

        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T2, segments: null));

        var activity = Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Empty(await SourceEventsData.SegmentsAsync(db, activity.Id));
    }

    [Fact]
    public async Task OlderMessage_DoesNotRegressTheStoredState()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T2, sport: Sport.Ride, points: 15, laps: 3, segments: SourceEvents.Segments(2, "keep")));

        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T1, sport: Sport.Swim, points: 40, laps: 6, segments: SourceEvents.Segments(4, "drop")));

        var activity = Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Equal("ride", activity.Sport);
        Assert.Equal(T2.UtcDateTime, await SourceEventsData.SourceUpdatedAtAsync(db, activity.Id));
        Assert.Equal(15, await StreamTestData.CountAsync(db, activity.Id));
        Assert.Equal(3, (await ActivitiesData.LapsAsync(db, activity.Id)).Count);
        Assert.Equal(["keep-0", "keep-1"], (await SourceEventsData.SegmentsAsync(db, activity.Id)).Select(s => s.ExternalSegmentId).ToArray());
    }

    [Fact]
    public async Task SameSourceUpdatedAt_IsIgnored_AndTheSameMessageTwiceChangesNothing()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        var first = SourceEvents.Imported(userId, "s-1", T1, sport: Sport.Run, points: 15, laps: 3, segments: SourceEvents.Segments(2));
        await rig.ImportAsync(first);

        await rig.ImportAsync(first);   // stesso contenuto e stesso istante
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T1, sport: Sport.Swim, points: 40, laps: 1));   // stesso istante, altro contenuto

        var activity = Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Equal("run", activity.Sport);
        Assert.Equal(15, await StreamTestData.CountAsync(db, activity.Id));
        Assert.Equal(3, (await ActivitiesData.LapsAsync(db, activity.Id)).Count);
        Assert.Equal(2, (await SourceEventsData.SegmentsAsync(db, activity.Id)).Count);
    }

    [Fact]
    public async Task SourceUpdatedAtFinerThanTheDatabasePrecision_IsNotSeenAsNewerThanItself()
    {
        // timestamptz ha la risoluzione del microsecondo, un istante .NET i 100 ns: senza ridurre il messaggio alla stessa
        // risoluzione, la riconsegna dello stesso stato risulterebbe "piu' recente" di quanto salvato e rifarebbe l'aggiornamento.
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        var fine = T1.AddTicks(7);   // 700 ns oltre il microsecondo
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", fine, sport: Sport.Run, points: 10));

        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", fine, sport: Sport.Swim, points: 30));

        var activity = Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Equal("run", activity.Sport);
        Assert.Equal(10, await StreamTestData.CountAsync(db, activity.Id));
    }

    [Fact]
    public async Task ExistingActivityWithoutSourceUpdatedAt_IsUpdatedByAMessageThatHasIt()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", null, sport: Sport.Run, points: 10, laps: 1));

        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T1, sport: Sport.Swim, points: 22, laps: 2, segments: SourceEvents.Segments(1)));

        var activity = Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Equal("swim", activity.Sport);
        Assert.Equal(22, await StreamTestData.CountAsync(db, activity.Id));
        Assert.Equal(T1.UtcDateTime, await SourceEventsData.SourceUpdatedAtAsync(db, activity.Id));
    }

    [Fact]
    public async Task MessageWithoutSourceUpdatedAt_NeverUpdatesAnExistingActivity()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T1, sport: Sport.Run, points: 10, laps: 1));
        await rig.ImportAsync(SourceEvents.Imported(userId, "f-1", null, source: "file", sport: Sport.Run, points: 10, laps: 1));

        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", null, sport: Sport.Swim, points: 30, laps: 5));   // comportamento di sempre: ignora
        await rig.ImportAsync(SourceEvents.Imported(userId, "f-1", null, source: "file", sport: Sport.Swim, points: 30, laps: 5));

        var rows = await ActivitiesData.ActivitiesAsync(db, userId);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal("run", r.Sport));
        Assert.Equal(20, await SourceEventsData.PointCountForUserAsync(db, userId));
    }

    [Fact]
    public async Task Update_TouchesOnlyTheSameUserSourceAndExternalId()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var user = Guid.NewGuid();
        var other = Guid.NewGuid();
        await rig.ImportAsync(SourceEvents.Imported(user, "s-1", T1, sport: Sport.Run, points: 10, laps: 1));
        await rig.ImportAsync(SourceEvents.Imported(user, "s-2", T1, sport: Sport.Run, points: 10, laps: 1));
        await rig.ImportAsync(SourceEvents.Imported(user, "s-1", T1, source: "file", sport: Sport.Run, points: 10, laps: 1));
        await rig.ImportAsync(SourceEvents.Imported(other, "s-1", T1, sport: Sport.Run, points: 10, laps: 1));

        await rig.ImportAsync(SourceEvents.Imported(user, "s-1", T2, sport: Sport.Ride, points: 5, laps: 1));

        var rows = await ActivitiesData.ActivitiesAsync(db, user);
        Assert.Equal(3, rows.Count);
        Assert.Equal("ride", rows.Single(r => r is { Source: "strava", ExternalId: "s-1" }).Sport);
        Assert.Equal("run", rows.Single(r => r is { Source: "strava", ExternalId: "s-2" }).Sport);
        Assert.Equal("run", rows.Single(r => r.Source == "file").Sport);
        Assert.Equal("run", Assert.Single(await ActivitiesData.ActivitiesAsync(db, other)).Sport);
    }

    [Fact]
    public async Task Update_FailingMidway_IsAtomic_TheOldStateSurvivesTheRollback()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T1, sport: Sport.Run, points: 18, laps: 3, segments: SourceEvents.Segments(2, "old")));
        var activity = Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));

        rig.Probe.FailLapInserts(1);   // il guasto arriva dopo l'aggiornamento del riepilogo e la cancellazione dei figli
        await using (var transaction = await rig.Db.Database.BeginTransactionAsync())
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => rig.Imported.HandleAsync(
                SourceEvents.Imported(userId, "s-1", T2, sport: Sport.Swim, points: 7, laps: 2, segments: SourceEvents.Segments(1, "new")),
                CancellationToken.None));
            Assert.IsNotType<EventValidationException>(error);
        }

        rig.Db.ChangeTracker.Clear();
        var after = Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Equal("run", after.Sport);
        Assert.Equal(T1.UtcDateTime, await SourceEventsData.SourceUpdatedAtAsync(db, activity.Id));
        Assert.Equal(18, await StreamTestData.CountAsync(db, activity.Id));
        Assert.Equal(3, (await ActivitiesData.LapsAsync(db, activity.Id)).Count);
        Assert.Equal(["old-0", "old-1"], (await SourceEventsData.SegmentsAsync(db, activity.Id)).Select(s => s.ExternalSegmentId).ToArray());
    }

    [Fact]
    public async Task UpdateIgnoredByATombstone_LeavesTheActivityAsItIs()
    {
        // La regola della lapide vale anche per un aggiornamento (DEC-005), non solo per l'inserimento.
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T1, sport: Sport.Run));
        await SourceEventsData.ExecuteAsync(
            db,
            "INSERT INTO activities.activity_tombstones (user_id, source, external_id, deleted_at) VALUES (@u, 'strava', 's-1', @d)",
            ("u", userId), ("d", T3.UtcDateTime));

        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T2, sport: Sport.Swim));

        Assert.Equal("run", Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId)).Sport);
    }

    // ---- Compatibilita' (REQ-018, AC-014) -----------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Compatibility")]
    public async Task V1MessageProducedByFiles_WithoutTheNewFields_StillWorks()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        var envelope = ImportedEvents.Valid(userId, source: "file", points: 12, laps: 2);
        var json = ImportedEvents.Mutate(envelope, root =>
        {
            var data = ImportedEvents.DataOf(root);
            data.Remove("sourceUpdatedAt");   // un produttore v1 non li scrive proprio
            data.Remove("segments");
        });

        var parsed = JsonSerializer.Deserialize<EventEnvelope<ActivityImported>>(json, ContractJson.Options)!;
        await rig.ImportAsync(parsed);

        Assert.Null(parsed.Data.SourceUpdatedAt);
        Assert.Null(parsed.Data.Segments);
        var activity = Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Null(await SourceEventsData.SourceUpdatedAtAsync(db, activity.Id));
        Assert.Equal(12, await StreamTestData.CountAsync(db, activity.Id));
        Assert.Empty(await SourceEventsData.SegmentsAsync(db, activity.Id));
    }

    [Fact]
    [Trait("Category", "Compatibility")]
    public async Task UnknownFields_AreIgnored()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        var envelope = SourceEvents.Imported(userId, "s-1", T1, segments: SourceEvents.Segments(1));
        var json = ImportedEvents.Mutate(envelope, root =>
        {
            root["futureEnvelopeField"] = 42;
            var data = ImportedEvents.DataOf(root);
            data["futureField"] = "x";
            data["segments"]!.AsArray()[0]!["futureSegmentField"] = true;
        });

        var parsed = JsonSerializer.Deserialize<EventEnvelope<ActivityImported>>(json, ContractJson.Options)!;
        await rig.ImportAsync(parsed);

        var activity = Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Single(await SourceEventsData.SegmentsAsync(db, activity.Id));
    }

    [Fact]
    [Trait("Category", "Compatibility")]
    public async Task ADeletionTombstone_DoesNotBlockAnImportWithoutSourceUpdatedAt()
    {
        // Senza versione non c'e' un ordine da confrontare: la lapide governa solo i messaggi con SourceUpdatedAt (file e Strava
        // non si incrociano: la fonte fa parte della chiave).
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        await rig.DeleteAsync(SourceEvents.Deleted(userId, "f-1", T3, source: "file"));

        await rig.ImportAsync(SourceEvents.Imported(userId, "f-1", null, source: "file"));

        Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));
    }

    // ---- Validazione di SourceUpdatedAt e dei segmenti (REQ-017) -------------------------------------------------------

    private static EventEnvelope<ActivityImported> WithSegments(Func<List<SegmentEffortData>, IReadOnlyList<SegmentEffortData>?> change)
    {
        var envelope = SourceEvents.Imported(Guid.NewGuid(), "s-1", T1, segments: SourceEvents.Segments(2));
        return envelope with { Data = envelope.Data with { Segments = change([.. envelope.Data.Segments!]) } };
    }

    private static EventEnvelope<ActivityImported> WithSegment(Func<SegmentEffortData, SegmentEffortData> change) =>
        WithSegments(list => [list[0], change(list[1])]);

    private static readonly Dictionary<string, Func<EventEnvelope<ActivityImported>>> InvalidSegmentCases = new()
    {
        ["sourceUpdatedAt-default"] = () => SourceEvents.Imported(Guid.NewGuid(), "s-1", default(DateTimeOffset)),
        ["sourceUpdatedAt-max"] = () => SourceEvents.Imported(Guid.NewGuid(), "s-1", DateTimeOffset.MaxValue),
        ["segments-too-many"] = () => WithSegments(_ => SourceEvents.Segments(SegmentEffortData.MaxSegmentsPerActivity + 1)),
        ["segment-null"] = () => WithSegments(l => [l[0], null!]),
        ["segment-id-null"] = () => WithSegment(s => s with { ExternalSegmentId = null! }),
        ["segment-id-empty"] = () => WithSegment(s => s with { ExternalSegmentId = string.Empty }),
        ["segment-id-blank"] = () => WithSegment(s => s with { ExternalSegmentId = "  " }),
        ["segment-id-too-long"] = () => WithSegment(s => s with { ExternalSegmentId = new string('i', SegmentEffortData.MaxExternalSegmentIdLength + 1) }),
        ["segment-id-control"] = () => WithSegment(s => s with { ExternalSegmentId = "a\u0007b" }),
        ["segment-id-nul"] = () => WithSegment(s => s with { ExternalSegmentId = "a\0b" }),
        ["segment-name-null"] = () => WithSegment(s => s with { Name = null! }),
        ["segment-name-too-long"] = () => WithSegment(s => s with { Name = new string('n', SegmentEffortData.MaxNameLength + 1) }),
        ["segment-name-newline"] = () => WithSegment(s => s with { Name = "riga1\nriga2" }),
        ["segment-name-nul"] = () => WithSegment(s => s with { Name = "no\0me" }),
        ["segment-name-lone-surrogate"] = () => WithSegment(s => s with { Name = "no\uD800me" }),
        ["segment-distance-NaN"] = () => WithSegment(s => s with { DistanceMeters = double.NaN }),
        ["segment-elapsed-infinity"] = () => WithSegment(s => s with { ElapsedSeconds = double.PositiveInfinity }),
        ["segment-start-NaN"] = () => WithSegment(s => s with { StartOffsetSeconds = double.NaN }),
        ["segment-end-infinity"] = () => WithSegment(s => s with { EndOffsetSeconds = double.NegativeInfinity }),
        ["segment-prRank-zero"] = () => WithSegment(s => s with { PrRank = 0 }),
        ["segment-prRank-too-big"] = () => WithSegment(s => s with { PrRank = 40_000 }),
        ["segment-komRank-negative"] = () => WithSegment(s => s with { KomRank = -1 }),
    };

    public static IEnumerable<object[]> InvalidSegmentCaseNames => InvalidSegmentCases.Keys.Select(k => new object[] { k });

    [Theory]
    [MemberData(nameof(InvalidSegmentCaseNames))]
    [Trait("Category", "Segments")]
    public void InvalidSourceUpdatedAtOrSegments_AreRejected_WithoutLeakingValues(string caseName)
    {
        var error = Assert.Throws<EventValidationException>(() => ActivityImportedValidation.Validate(InvalidSegmentCases[caseName]()));

        Assert.False(string.IsNullOrWhiteSpace(error.Message));
        Assert.DoesNotContain("Salita", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("riga1", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Segments")]
    public async Task SegmentsAtTheLimits_AreAccepted_AndStored()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        var segments = new List<SegmentEffortData>
        {
            new(new string('i', SegmentEffortData.MaxExternalSegmentIdLength), new string('n', SegmentEffortData.MaxNameLength), 0, 0, 0, 0, null, null),
            new("s", string.Empty, 1, 1, -1.5, 2, short.MaxValue, 1),
        };

        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T1, segments: segments));

        var activity = Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Equal(2, (await SourceEventsData.SegmentsAsync(db, activity.Id)).Count);
    }

    [Fact]
    [Trait("Category", "Segments")]
    public async Task TheMaximumNumberOfSegments_IsAcceptedAndStored()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();

        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T1, points: 5, laps: 0, segments: SourceEvents.Segments(SegmentEffortData.MaxSegmentsPerActivity)));

        var activity = Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Equal(SegmentEffortData.MaxSegmentsPerActivity, (await SourceEventsData.SegmentsAsync(db, activity.Id)).Count);
    }

    [Fact]
    [Trait("Category", "Segments")]
    public async Task InvalidSegments_AreRejectedBeforeAnyDatabaseAccess()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var commands = rig.Probe.Commands.Count;
        await using var transaction = await rig.Db.Database.BeginTransactionAsync();

        await Assert.ThrowsAsync<EventValidationException>(
            () => rig.Imported.HandleAsync(InvalidSegmentCases["segment-name-newline"](), CancellationToken.None));

        Assert.Equal(commands, rig.Probe.Commands.Count);
    }
}
