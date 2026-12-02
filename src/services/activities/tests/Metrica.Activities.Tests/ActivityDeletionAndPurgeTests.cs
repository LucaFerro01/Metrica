using Metrica.Contracts;
using Metrica.Messaging;
using Metrica.TestInfrastructure;

namespace Metrica.Activities.Tests;

/// <summary>
/// Cancellazione di una attivita' con lapide (REQ-020, REQ-021; AC-004; DEC-005, DEC-017): <c>ActivityDeleted</c> toglie
/// attivita', giri, stream e segmenti, e registra una lapide con <c>deleted_at</c> = <c>OccurredAt</c> dell'evento; un import con
/// <c>SourceUpdatedAt</c> uguale o anteriore alla lapide e' ignorato, qualunque sia l'ordine di arrivo.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Tombstones")]
[Trait("Category", "Persistence")]
public sealed class ActivityDeletionTests(TimescaleFixture db)
{
    private static readonly DateTimeOffset T1 = SourceEvents.T0.AddHours(1);
    private static readonly DateTimeOffset T2 = SourceEvents.T0.AddHours(2);
    private static readonly DateTimeOffset T3 = SourceEvents.T0.AddHours(3);

    [Fact]
    public async Task Delete_RemovesActivityLapsStreamAndSegments_AndWritesTheTombstone()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T1, points: 25, laps: 3, segments: SourceEvents.Segments(4)));
        var activity = Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));

        await rig.DeleteAsync(SourceEvents.Deleted(userId, "s-1", T2));

        Assert.Empty(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Empty(await ActivitiesData.LapsAsync(db, activity.Id));
        Assert.Equal(0, await StreamTestData.CountAsync(db, activity.Id));
        Assert.Empty(await SourceEventsData.SegmentsAsync(db, activity.Id));
        Assert.Equal(T2.UtcDateTime, await SourceEventsData.TombstoneAsync(db, userId, "strava", "s-1"));   // = OccurredAt dell'envelope
    }

    [Fact]
    public async Task Delete_Twice_IsIdempotent()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T1));
        var envelope = SourceEvents.Deleted(userId, "s-1", T2);

        await rig.DeleteAsync(envelope);
        await rig.DeleteAsync(envelope);
        await rig.DeleteAsync(SourceEvents.Deleted(userId, "s-1", T2));   // altro evento con gli stessi dati

        Assert.Empty(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Equal(1, await SourceEventsData.TombstoneCountAsync(db, userId));
        Assert.Equal(T2.UtcDateTime, await SourceEventsData.TombstoneAsync(db, userId, "strava", "s-1"));
    }

    [Fact]
    public async Task DeleteOfAMissingActivity_IsNotAnError_AndWritesOnlyTheTombstone()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        var counts = await ActivitiesData.CountsAsync(db);

        await rig.DeleteAsync(SourceEvents.Deleted(userId, "missing", T2));

        Assert.Equal(counts, await ActivitiesData.CountsAsync(db));
        Assert.Equal(T2.UtcDateTime, await SourceEventsData.TombstoneAsync(db, userId, "strava", "missing"));
        Assert.Equal(1, await SourceEventsData.TombstoneCountAsync(db, userId));
    }

    [Fact]
    public async Task Delete_TouchesOnlyTheSameUserSourceAndExternalId()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var user = Guid.NewGuid();
        var other = Guid.NewGuid();
        await rig.ImportAsync(SourceEvents.Imported(user, "s-1", T1, segments: SourceEvents.Segments(1)));
        await rig.ImportAsync(SourceEvents.Imported(user, "s-2", T1, segments: SourceEvents.Segments(1)));
        await rig.ImportAsync(SourceEvents.Imported(user, "s-1", null, source: "file"));   // stesso id esterno, altra fonte
        await rig.ImportAsync(SourceEvents.Imported(other, "s-1", T1, segments: SourceEvents.Segments(1)));

        await rig.DeleteAsync(SourceEvents.Deleted(user, "s-1", T2));

        var rows = await ActivitiesData.ActivitiesAsync(db, user);
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r is { Source: "strava", ExternalId: "s-2" });
        Assert.Contains(rows, r => r is { Source: "file", ExternalId: "s-1" });
        Assert.Single(await ActivitiesData.ActivitiesAsync(db, other));
        Assert.Equal(1, await SourceEventsData.SegmentCountForUserAsync(db, user));
        Assert.Equal(1, await SourceEventsData.SegmentCountForUserAsync(db, other));
        Assert.Equal(0, await SourceEventsData.TombstoneCountAsync(db, other));   // lo user_id e' solo quello dell'envelope
    }

    [Fact]
    public async Task DeleteBeforeCreate_TheLaterImportWithAnOlderOrEqualSourceUpdatedAt_IsIgnored()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        await rig.DeleteAsync(SourceEvents.Deleted(userId, "s-1", T2));

        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T1));   // anteriore
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T2));   // uguale

        Assert.Empty(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Equal(0, await SourceEventsData.PointCountForUserAsync(db, userId));
    }

    [Fact]
    public async Task DeleteBeforeCreate_AnImportMoreRecentThanTheTombstone_IsAccepted()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        await rig.DeleteAsync(SourceEvents.Deleted(userId, "s-1", T2));

        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T3, points: 9, segments: SourceEvents.Segments(1)));

        var activity = Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Equal(9, await StreamTestData.CountAsync(db, activity.Id));
    }

    [Fact]
    public async Task TheTombstoneOnlyMovesForward_AnOlderDeletionDoesNotLowerIt()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();

        await rig.DeleteAsync(SourceEvents.Deleted(userId, "s-1", T3));
        await rig.DeleteAsync(SourceEvents.Deleted(userId, "s-1", T1));   // consegnata in ritardo

        Assert.Equal(T3.UtcDateTime, await SourceEventsData.TombstoneAsync(db, userId, "strava", "s-1"));
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T2));
        Assert.Empty(await ActivitiesData.ActivitiesAsync(db, userId));

        await rig.DeleteAsync(SourceEvents.Deleted(userId, "s-1", SourceEvents.T0.AddHours(5)));
        Assert.Equal(SourceEvents.T0.AddHours(5).UtcDateTime, await SourceEventsData.TombstoneAsync(db, userId, "strava", "s-1"));
    }

    [Fact]
    public async Task CreateThenDeleteThenSameCreateAgain_EndsDeleted_InAnyOrder()
    {
        // Commutativita': create(T1), delete(T2) e di nuovo create(T1) danno sempre "cancellata", comunque si ordinino.
        var userId = Guid.NewGuid();
        await using var rig = await SourceEventsRig.CreateAsync(db);
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-a", T1));
        await rig.DeleteAsync(SourceEvents.Deleted(userId, "s-a", T2));
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-a", T1));

        await rig.DeleteAsync(SourceEvents.Deleted(userId, "s-b", T2));
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-b", T1));
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-b", T1));

        Assert.Empty(await ActivitiesData.ActivitiesAsync(db, userId));
    }

    [Fact]
    public async Task ConcurrentDeleteAndOlderImport_TheImportWaitsAndThenSeesTheTombstone()
    {
        // Gli eventi arrivano da consumatori diversi, quindi possono girare insieme: senza serializzazione l'import leggerebbe
        // "nessuna lapide" prima del commit della cancellazione e salverebbe un'attivita' gia' cancellata.
        await using var deleting = await SourceEventsRig.CreateAsync(db);
        await using var importing = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        await using var deleteTransaction = await deleting.Db.Database.BeginTransactionAsync();
        await deleting.Deleted.HandleAsync(SourceEvents.Deleted(userId, "s-1", T2), CancellationToken.None);   // non ancora confermata

        await using var importTransaction = await importing.Db.Database.BeginTransactionAsync();
        var handling = Task.Run(() => importing.Imported.HandleAsync(SourceEvents.Imported(userId, "s-1", T1), CancellationToken.None));
        await Eventually.AssertAsync(
            async () => await LockWaitersAsync() >= 1,
            TimeSpan.FromSeconds(15),
            "l'import deve attendere la cancellazione della stessa fonte e dello stesso utente");
        Assert.False(handling.IsCompleted);

        await deleteTransaction.CommitAsync();
        await handling.WaitAsync(TimeSpan.FromSeconds(15));
        await importTransaction.CommitAsync();

        Assert.Empty(await ActivitiesData.ActivitiesAsync(db, userId));
    }

    [Fact]
    public async Task DeletedEventHandler_WithoutATransaction_ThrowsBeforeWriting()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => rig.Deleted.HandleAsync(SourceEvents.Deleted(userId, "s-1", T2), CancellationToken.None));

        Assert.Equal(0, await SourceEventsData.TombstoneCountAsync(db, userId));
        Assert.Empty(rig.Probe.Commands);
    }

    // ---- Validazione di ActivityDeleted ----------------------------------------------------------------------------------

    private static readonly Dictionary<string, Func<EventEnvelope<ActivityDeleted>?>> InvalidCases = new()
    {
        ["envelope-null"] = () => null,
        ["id-empty"] = () => SourceEvents.Deleted(Guid.NewGuid(), "s-1", T1) with { Id = Guid.Empty },
        ["userId-empty"] = () => SourceEvents.Deleted(Guid.Empty, "s-1", T1),
        ["version-2"] = () => SourceEvents.Deleted(Guid.NewGuid(), "s-1", T1) with { Version = 2 },
        ["type-other"] = () => SourceEvents.Deleted(Guid.NewGuid(), "s-1", T1) with { Type = EventNames.ActivityImported },
        ["data-null"] = () => SourceEvents.Deleted(Guid.NewGuid(), "s-1", T1) with { Data = null! },
        ["source-null"] = () => SourceEvents.Deleted(Guid.NewGuid(), "s-1", T1) with { Data = new ActivityDeleted(null!, "s-1") },
        ["source-blank"] = () => SourceEvents.Deleted(Guid.NewGuid(), "s-1", T1, source: "  "),
        ["source-too-long"] = () => SourceEvents.Deleted(Guid.NewGuid(), "s-1", T1, source: new string('s', ActivitySourceEventsValidation.MaxSourceLength + 1)),
        ["source-nul"] = () => SourceEvents.Deleted(Guid.NewGuid(), "s-1", T1, source: "st\0rava"),
        ["externalId-null"] = () => SourceEvents.Deleted(Guid.NewGuid(), "s-1", T1) with { Data = new ActivityDeleted("strava", null!) },
        ["externalId-empty"] = () => SourceEvents.Deleted(Guid.NewGuid(), string.Empty, T1),
        ["externalId-too-long"] = () => SourceEvents.Deleted(Guid.NewGuid(), new string('e', ActivityImportedValidation.MaxKeyLength + 1), T1),
        ["externalId-lone-surrogate"] = () => SourceEvents.Deleted(Guid.NewGuid(), "a\uD800b", T1),
        ["occurredAt-default"] = () => SourceEvents.Deleted(Guid.NewGuid(), "s-1", default),
        ["occurredAt-max"] = () => SourceEvents.Deleted(Guid.NewGuid(), "s-1", DateTimeOffset.MaxValue),
    };

    public static IEnumerable<object[]> InvalidCaseNames => InvalidCases.Keys.Select(k => new object[] { k });

    [Theory]
    [MemberData(nameof(InvalidCaseNames))]
    public async Task InvalidDeletedEvent_ThrowsEventValidationException_BeforeAnyDatabaseAccess(string caseName)
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        await using var transaction = await rig.Db.Database.BeginTransactionAsync();
        var commands = rig.Probe.Commands.Count;

        var error = await Assert.ThrowsAsync<EventValidationException>(() => rig.Deleted.HandleAsync(InvalidCases[caseName]()!, CancellationToken.None));

        Assert.Equal(commands, rig.Probe.Commands.Count);
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
    }

    [Fact]
    public async Task ValidDeletedEvent_AtTheKeyLimits_IsAccepted()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();

        await rig.DeleteAsync(SourceEvents.Deleted(
            userId, new string('e', ActivityImportedValidation.MaxKeyLength), T1, source: new string('s', ActivitySourceEventsValidation.MaxSourceLength)));

        Assert.Equal(1, await SourceEventsData.TombstoneCountAsync(db, userId));
    }

    private async Task<long> LockWaitersAsync()
    {
        await using var connection = new Npgsql.NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE usename = 'activities_svc' AND wait_event_type = 'Lock'", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}

/// <summary>
/// Purga per fonte (REQ-020; AC-011; DEC-014, DEC-017): <c>ActivitySourceRevoked</c> cancella le attivita' dell'utente con quella
/// fonte il cui <c>source_updated_at</c> e' nullo o non successivo alla revoca, e registra il marcatore di revoca; gli import
/// con <c>SourceUpdatedAt</c> non successivo al marcatore sono ignorati, un import piu' recente sopravvive in ogni ordine.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Purge")]
[Trait("Category", "Persistence")]
public sealed class ActivitySourcePurgeTests(TimescaleFixture db)
{
    private static readonly DateTimeOffset T1 = SourceEvents.T0.AddHours(1);
    private static readonly DateTimeOffset T2 = SourceEvents.T0.AddHours(2);
    private static readonly DateTimeOffset T3 = SourceEvents.T0.AddHours(3);
    private static readonly DateTimeOffset T4 = SourceEvents.T0.AddHours(4);

    [Fact]
    public async Task Revoke_RemovesOnlyTheSourceOfTheUser_WithLapsStreamAndSegments()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var user = Guid.NewGuid();
        var other = Guid.NewGuid();
        await rig.ImportAsync(SourceEvents.Imported(user, "s-1", T1, points: 10, laps: 2, segments: SourceEvents.Segments(2)));
        await rig.ImportAsync(SourceEvents.Imported(user, "s-2", T1, points: 10, laps: 2, segments: SourceEvents.Segments(2)));
        await rig.ImportAsync(SourceEvents.Imported(user, "f-1", null, source: "file", points: 7, laps: 1));
        await rig.ImportAsync(SourceEvents.Imported(other, "s-1", T1, points: 5, laps: 1, segments: SourceEvents.Segments(3)));

        await rig.RevokeAsync(SourceEvents.Revoked(user, T2));

        var rows = await ActivitiesData.ActivitiesAsync(db, user);
        var file = Assert.Single(rows);
        Assert.Equal("file", file.Source);
        Assert.Equal(1, await SourceEventsData.LapCountForUserAsync(db, user));
        Assert.Equal(7, await SourceEventsData.PointCountForUserAsync(db, user));
        Assert.Equal(0, await SourceEventsData.SegmentCountForUserAsync(db, user));
        // L'altro utente non e' toccato (nemmeno con la stessa fonte e lo stesso id esterno).
        Assert.Single(await ActivitiesData.ActivitiesAsync(db, other));
        Assert.Equal(5, await SourceEventsData.PointCountForUserAsync(db, other));
        Assert.Equal(3, await SourceEventsData.SegmentCountForUserAsync(db, other));
        Assert.Null(await SourceEventsData.RevocationAsync(db, other, "strava"));
        Assert.Equal(T2.UtcDateTime, await SourceEventsData.RevocationAsync(db, user, "strava"));   // = OccurredAt dell'envelope
    }

    [Fact]
    public async Task Revoke_KeepsAnActivityImportedAfterTheRevocation_EvenIfThePurgeArrivesLate()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        await rig.ImportAsync(SourceEvents.Imported(userId, "old", T1, points: 6));
        await rig.ImportAsync(SourceEvents.Imported(userId, "equal", T2, points: 6));
        await rig.ImportAsync(SourceEvents.Imported(userId, "newer", T3, points: 8, segments: SourceEvents.Segments(2)));   // dopo il ricollegamento

        await rig.RevokeAsync(SourceEvents.Revoked(userId, T2));   // purga in ritardo

        var rows = await ActivitiesData.ActivitiesAsync(db, userId);
        var survivor = Assert.Single(rows);
        Assert.Equal("newer", survivor.ExternalId);
        Assert.Equal(8, await StreamTestData.CountAsync(db, survivor.Id));
        Assert.Equal(2, (await SourceEventsData.SegmentsAsync(db, survivor.Id)).Count);
        Assert.Equal(T2.UtcDateTime, await SourceEventsData.RevocationAsync(db, userId, "strava"));
    }

    [Fact]
    public async Task Revoke_RemovesActivitiesWithoutSourceUpdatedAt_OfThatSource()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        await rig.ImportAsync(SourceEvents.Imported(userId, "legacy", null, source: "strava"));

        await rig.RevokeAsync(SourceEvents.Revoked(userId, T1));

        Assert.Empty(await ActivitiesData.ActivitiesAsync(db, userId));
    }

    [Fact]
    public async Task Revoke_Twice_IsIdempotent()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", T1));
        var envelope = SourceEvents.Revoked(userId, T2);

        await rig.RevokeAsync(envelope);
        await rig.RevokeAsync(envelope);
        await rig.RevokeAsync(SourceEvents.Revoked(userId, T2));

        Assert.Empty(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Equal(T2.UtcDateTime, await SourceEventsData.RevocationAsync(db, userId, "strava"));
    }

    [Fact]
    public async Task Revoke_WithNothingToPurge_JustWritesTheMarker()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();

        await rig.RevokeAsync(SourceEvents.Revoked(userId, T2));

        Assert.Equal(T2.UtcDateTime, await SourceEventsData.RevocationAsync(db, userId, "strava"));
    }

    [Fact]
    public async Task TheMarkerOnlyMovesForward()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();

        await rig.RevokeAsync(SourceEvents.Revoked(userId, T3));
        await rig.RevokeAsync(SourceEvents.Revoked(userId, T1));   // consegnata in ritardo

        Assert.Equal(T3.UtcDateTime, await SourceEventsData.RevocationAsync(db, userId, "strava"));
        await rig.RevokeAsync(SourceEvents.Revoked(userId, T4));
        Assert.Equal(T4.UtcDateTime, await SourceEventsData.RevocationAsync(db, userId, "strava"));
    }

    [Fact]
    public async Task BacklogOfImportsAfterThePurge_OlderOrEqualAreIgnored_ALaterOneIsAccepted()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        await rig.RevokeAsync(SourceEvents.Revoked(userId, T2));

        await rig.ImportAsync(SourceEvents.Imported(userId, "backlog-1", T1));   // ancora in coda al momento della revoca
        await rig.ImportAsync(SourceEvents.Imported(userId, "backlog-2", T2));   // uguale
        Assert.Empty(await ActivitiesData.ActivitiesAsync(db, userId));

        await rig.ImportAsync(SourceEvents.Imported(userId, "relinked", T3, points: 11));   // recupero dopo il ricollegamento

        var activity = Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Equal("relinked", activity.ExternalId);
        Assert.Equal(11, await StreamTestData.CountAsync(db, activity.Id));
    }

    [Fact]
    public async Task ReverseOrder_AMoreRecentImportConsumedBeforeALatePurge_Survives()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();

        await rig.ImportAsync(SourceEvents.Imported(userId, "after", T3));
        await rig.RevokeAsync(SourceEvents.Revoked(userId, T2));
        await rig.ImportAsync(SourceEvents.Imported(userId, "after", T4));   // e un aggiornamento successivo e' accettato

        var activity = Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Equal(T4.UtcDateTime, await SourceEventsData.SourceUpdatedAtAsync(db, activity.Id));
    }

    [Fact]
    public async Task TheMarkerOfOneSource_DoesNotBlockAnotherSourceOrAnotherUser()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var user = Guid.NewGuid();
        var other = Guid.NewGuid();
        await rig.RevokeAsync(SourceEvents.Revoked(user, T3));

        await rig.ImportAsync(SourceEvents.Imported(user, "g-1", T1, source: "garmin"));
        await rig.ImportAsync(SourceEvents.Imported(other, "s-1", T1));

        Assert.Single(await ActivitiesData.ActivitiesAsync(db, user));
        Assert.Single(await ActivitiesData.ActivitiesAsync(db, other));
    }

    [Fact]
    public async Task ConcurrentPurgeAndOlderImport_TheImportWaitsAndThenIsIgnored()
    {
        await using var purging = await SourceEventsRig.CreateAsync(db);
        await using var importing = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        await using var purgeTransaction = await purging.Db.Database.BeginTransactionAsync();
        await purging.Revoked.HandleAsync(SourceEvents.Revoked(userId, T2), CancellationToken.None);   // non ancora confermata

        await using var importTransaction = await importing.Db.Database.BeginTransactionAsync();
        var handling = Task.Run(() => importing.Imported.HandleAsync(SourceEvents.Imported(userId, "s-1", T1), CancellationToken.None));
        await Eventually.AssertAsync(
            async () => await LockWaitersAsync() >= 1,
            TimeSpan.FromSeconds(15),
            "l'import deve attendere la purga della stessa fonte e dello stesso utente");
        Assert.False(handling.IsCompleted);

        await purgeTransaction.CommitAsync();
        await handling.WaitAsync(TimeSpan.FromSeconds(15));
        await importTransaction.CommitAsync();

        Assert.Empty(await ActivitiesData.ActivitiesAsync(db, userId));
    }

    [Fact]
    public async Task RevokedEventHandler_WithoutATransaction_ThrowsBeforeWriting()
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => rig.Revoked.HandleAsync(SourceEvents.Revoked(userId, T2), CancellationToken.None));

        Assert.Null(await SourceEventsData.RevocationAsync(db, userId, "strava"));
        Assert.Empty(rig.Probe.Commands);
    }

    // ---- Validazione di ActivitySourceRevoked ------------------------------------------------------------------------------

    private static readonly Dictionary<string, Func<EventEnvelope<ActivitySourceRevoked>?>> InvalidCases = new()
    {
        ["envelope-null"] = () => null,
        ["id-empty"] = () => SourceEvents.Revoked(Guid.NewGuid(), T1) with { Id = Guid.Empty },
        ["userId-empty"] = () => SourceEvents.Revoked(Guid.Empty, T1),
        ["version-2"] = () => SourceEvents.Revoked(Guid.NewGuid(), T1) with { Version = 2 },
        ["type-other"] = () => SourceEvents.Revoked(Guid.NewGuid(), T1) with { Type = EventNames.ActivityDeleted },
        ["data-null"] = () => SourceEvents.Revoked(Guid.NewGuid(), T1) with { Data = null! },
        ["source-null"] = () => SourceEvents.Revoked(Guid.NewGuid(), T1) with { Data = new ActivitySourceRevoked(null!) },
        ["source-empty"] = () => SourceEvents.Revoked(Guid.NewGuid(), T1, source: string.Empty),
        ["source-too-long"] = () => SourceEvents.Revoked(Guid.NewGuid(), T1, source: new string('s', ActivitySourceEventsValidation.MaxSourceLength + 1)),
        ["source-nul"] = () => SourceEvents.Revoked(Guid.NewGuid(), T1, source: "st\0rava"),
        ["occurredAt-default"] = () => SourceEvents.Revoked(Guid.NewGuid(), default),
        ["occurredAt-max"] = () => SourceEvents.Revoked(Guid.NewGuid(), DateTimeOffset.MaxValue),
    };

    public static IEnumerable<object[]> InvalidCaseNames => InvalidCases.Keys.Select(k => new object[] { k });

    [Theory]
    [MemberData(nameof(InvalidCaseNames))]
    public async Task InvalidRevokedEvent_ThrowsEventValidationException_BeforeAnyDatabaseAccess(string caseName)
    {
        await using var rig = await SourceEventsRig.CreateAsync(db);
        await using var transaction = await rig.Db.Database.BeginTransactionAsync();
        var commands = rig.Probe.Commands.Count;

        await Assert.ThrowsAsync<EventValidationException>(() => rig.Revoked.HandleAsync(InvalidCases[caseName]()!, CancellationToken.None));

        Assert.Equal(commands, rig.Probe.Commands.Count);
    }

    private async Task<long> LockWaitersAsync()
    {
        await using var connection = new Npgsql.NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE usename = 'activities_svc' AND wait_event_type = 'Lock'", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
