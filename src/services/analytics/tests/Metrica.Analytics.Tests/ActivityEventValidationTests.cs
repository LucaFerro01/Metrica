using Metrica.Contracts;
using Metrica.Messaging;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.SnapshotEvents;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Validazione degli eventi prima di toccare il database (REQ-005, REQ-009): un evento non valido lancia
/// <see cref="EventValidationException"/> (DLQ al primo tentativo) e il messaggio riporta nomi di campo, mai valori.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Consumers")]
public sealed class ActivityEventValidationTests(TimescaleFixture db)
{
    private static readonly Guid UserId = Guid.NewGuid();

    private static EventEnvelope<ActivitySnapshot> Base() =>
        Stored(UserId, Snapshot($"{Marker}src", $"{Marker}ext{Guid.NewGuid():N}", points: 20) with
        {
            Stream = Stream(20) with
            {
                Latitude = [.. Enumerable.Repeat<double?>(47.3769123, 20)],
                Longitude = [.. Enumerable.Repeat<double?>(8.5417456, 20)],
            },
        }, T0);

    private static EventEnvelope<ActivitySnapshot> WithData(Func<ActivitySnapshot, ActivitySnapshot> change)
    {
        var envelope = Base();
        return envelope with { Data = change(envelope.Data) };
    }

    private static EventEnvelope<ActivitySnapshot> WithStream(Func<StreamColumns, StreamColumns> change) => WithData(d => d with { Stream = change(d.Stream) });

    private static IReadOnlyList<double?> Shorter(IReadOnlyList<double?>? column) => [.. column!.Take(column!.Count - 1)];

    private static IReadOnlyList<double?> With(IReadOnlyList<double?>? column, int index, double value)
    {
        var copy = column!.ToArray();
        copy[index] = value;
        return copy;
    }

    private static IReadOnlyList<double> WithOffset(IReadOnlyList<double> offsets, int index, double value)
    {
        var copy = offsets.ToArray();
        copy[index] = value;
        return copy;
    }

    private static readonly Dictionary<string, Func<EventEnvelope<ActivitySnapshot>?>> InvalidSnapshots = new()
    {
        ["envelope-null"] = () => null,
        ["envelope-id-empty"] = () => Base() with { Id = Guid.Empty },
        ["userId-empty"] = () => Base() with { UserId = Guid.Empty },
        ["version-2"] = () => Base() with { Version = 2 },
        ["version-0"] = () => Base() with { Version = 0 },
        ["type-other"] = () => Base() with { Type = "SomethingElse" },
        ["type-of-the-other-consumer"] = () => Base() with { Type = EventNames.ActivityUpdated },
        ["type-null"] = () => Base() with { Type = null! },
        ["occurredAt-default"] = () => Base() with { OccurredAt = default },
        ["occurredAt-max"] = () => Base() with { OccurredAt = DateTimeOffset.MaxValue },
        ["data-null"] = () => Base() with { Data = null! },
        ["activityId-empty"] = () => WithData(d => d with { ActivityId = Guid.Empty }),
        ["source-null"] = () => WithData(d => d with { Source = null! }),
        ["source-empty"] = () => WithData(d => d with { Source = string.Empty }),
        ["source-blank"] = () => WithData(d => d with { Source = " \t " }),
        ["source-33-characters"] = () => WithData(d => d with { Source = new string('s', 33) }),
        ["source-nul"] = () => WithData(d => d with { Source = "fi\0le" }),
        ["externalId-null"] = () => WithData(d => d with { ExternalId = null! }),
        ["externalId-empty"] = () => WithData(d => d with { ExternalId = string.Empty }),
        ["externalId-257-characters"] = () => WithData(d => d with { ExternalId = new string('e', 257) }),
        ["externalId-lone-surrogate"] = () => WithData(d => d with { ExternalId = "abc\uD800def" }),
        ["sport-undefined"] = () => WithData(d => d with { Sport = (Sport)9 }),
        ["startTime-default"] = () => WithData(d => d with { StartTime = default }),
        ["startTime-max"] = () => WithData(d => d with { StartTime = DateTimeOffset.MaxValue }),
        ["sourceUpdatedAt-min"] = () => WithData(d => d with { SourceUpdatedAt = DateTimeOffset.MinValue }),
        ["elapsed-NaN"] = () => WithData(d => d with { ElapsedSeconds = double.NaN }),
        ["moving-infinity"] = () => WithData(d => d with { MovingSeconds = double.PositiveInfinity }),
        ["distance-negative-infinity"] = () => WithData(d => d with { DistanceMeters = double.NegativeInfinity }),
        ["elevation-NaN"] = () => WithData(d => d with { ElevationGainMeters = double.NaN }),
        ["summary-null"] = () => WithData(d => d with { Summary = null! }),
        ["summary-avgHeartRate-NaN"] = () => WithData(d => d with { Summary = d.Summary with { AvgHeartRate = double.NaN } }),
        ["summary-avgPower-infinity"] = () => WithData(d => d with { Summary = d.Summary with { AvgPowerWatts = double.PositiveInfinity } }),
        ["laps-null"] = () => WithData(d => d with { Laps = null! }),
        ["laps-null-element"] = () => WithData(d => d with { Laps = [d.Laps[0], null!] }),
        ["lap-startTime-default"] = () => WithData(d => d with { Laps = [d.Laps[0] with { StartTime = default }] }),
        ["lap-elapsed-NaN"] = () => WithData(d => d with { Laps = [d.Laps[0], d.Laps[1] with { ElapsedSeconds = double.NaN }] }),
        ["stream-null"] = () => WithData(d => d with { Stream = null! }),
        ["timeOffsetSeconds-null"] = () => WithStream(s => s with { TimeOffsetSeconds = null! }),
        ["timeOffsetSeconds-longer"] = () => WithStream(s => s with { TimeOffsetSeconds = [.. s.TimeOffsetSeconds, 99999.0] }),
        ["points-100001"] = () => WithStream(_ => new StreamColumns(
            [.. Enumerable.Range(0, StreamLimits.MaxPoints + 1).Select(i => (double)i)], null, null, null, null, null, null, null)),
        ["offset-NaN"] = () => WithStream(s => s with { TimeOffsetSeconds = WithOffset(s.TimeOffsetSeconds, 4, double.NaN) }),
        ["offset-negative"] = () => WithStream(s => s with { TimeOffsetSeconds = WithOffset(s.TimeOffsetSeconds, 0, -1) }),
        ["offset-decreasing"] = () => WithStream(s => s with { TimeOffsetSeconds = WithOffset(s.TimeOffsetSeconds, 5, 1) }),
        ["latitude-shorter"] = () => WithStream(s => s with { Latitude = Shorter(s.Latitude) }),
        ["longitude-shorter"] = () => WithStream(s => s with { Longitude = Shorter(s.Longitude) }),
        ["altitude-shorter"] = () => WithStream(s => s with { AltitudeMeters = Shorter(s.AltitudeMeters) }),
        ["heartRate-shorter"] = () => WithStream(s => s with { HeartRate = Shorter(s.HeartRate) }),
        ["power-shorter"] = () => WithStream(s => s with { PowerWatts = Shorter(s.PowerWatts) }),
        ["speed-shorter"] = () => WithStream(s => s with { SpeedMetersPerSecond = Shorter(s.SpeedMetersPerSecond) }),
        ["latitude-NaN"] = () => WithStream(s => s with { Latitude = With(s.Latitude, 7, double.NaN) }),
        ["longitude-infinity"] = () => WithStream(s => s with { Longitude = With(s.Longitude, 7, double.PositiveInfinity) }),
        ["altitude-NaN"] = () => WithStream(s => s with { AltitudeMeters = With(s.AltitudeMeters, 7, double.NaN) }),
        ["heartRate-infinity"] = () => WithStream(s => s with { HeartRate = With(s.HeartRate, 7, double.NegativeInfinity) }),
        ["power-NaN"] = () => WithStream(s => s with { PowerWatts = With(s.PowerWatts, 7, double.NaN) }),
        ["speed-NaN"] = () => WithStream(s => s with { SpeedMetersPerSecond = With(s.SpeedMetersPerSecond, 7, double.NaN) }),
    };

    public static IEnumerable<object[]> InvalidSnapshotNames => InvalidSnapshots.Keys.Select(k => new object[] { k });

    private static readonly Dictionary<string, Func<EventEnvelope<ActivityRemoved>?>> InvalidRemovals = new()
    {
        ["envelope-null"] = () => null,
        ["envelope-id-empty"] = () => Removal() with { Id = Guid.Empty },
        ["userId-empty"] = () => Removal() with { UserId = Guid.Empty },
        ["version-2"] = () => Removal() with { Version = 2 },
        ["type-other"] = () => Removal() with { Type = EventNames.ActivityDeleted },   // l'evento di ingestion non e' questo
        ["occurredAt-default"] = () => Removal() with { OccurredAt = default },
        ["data-null"] = () => Removal() with { Data = null! },
        ["activityId-empty"] = () => Removal() with { Data = Removal().Data with { ActivityId = Guid.Empty } },
        ["source-null"] = () => Removal() with { Data = Removal().Data with { Source = null! } },
        ["source-blank"] = () => Removal() with { Data = Removal().Data with { Source = "  " } },
        ["source-33-characters"] = () => Removal() with { Data = Removal().Data with { Source = new string('s', 33) } },
        ["externalId-empty"] = () => Removal() with { Data = Removal().Data with { ExternalId = string.Empty } },
        ["externalId-257-characters"] = () => Removal() with { Data = Removal().Data with { ExternalId = new string('e', 257) } },
        ["externalId-nul"] = () => Removal() with { Data = Removal().Data with { ExternalId = "a\0b" } },
    };

    public static IEnumerable<object[]> InvalidRemovalNames => InvalidRemovals.Keys.Select(k => new object[] { k });

    private static EventEnvelope<ActivityRemoved> Removal() => Removed(UserId, $"{Marker}src", $"{Marker}ext", T0);

    private static void AssertSafe(EventValidationException error)
    {
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
        Assert.DoesNotContain(Marker, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("47.3769123", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("8.5417456", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(UserId.ToString(), error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [MemberData(nameof(InvalidSnapshotNames))]
    public void InvalidSnapshot_IsRejected_WithAMessageWithoutValues(string caseName)
    {
        var envelope = InvalidSnapshots[caseName]();

        AssertSafe(Assert.Throws<EventValidationException>(() => ActivityEventValidation.Validate(envelope, EventNames.ActivityStored)));
    }

    [Theory]
    [MemberData(nameof(InvalidRemovalNames))]
    public void InvalidRemoval_IsRejected_WithAMessageWithoutValues(string caseName)
    {
        var envelope = InvalidRemovals[caseName]();

        AssertSafe(Assert.Throws<EventValidationException>(() => ActivityEventValidation.Validate(envelope)));
    }

    [Fact]
    public void ValidEvents_AtTheBoundaries_AreAccepted()
    {
        // 32 caratteri esatti nella fonte (la colonna delle lapidi e' varchar(32)), 256 nell'id esterno, nessun punto e nessun giro.
        var snapshot = Snapshot(new string('s', 32), new string('e', 256), points: 0, laps: 0, allColumns: false);
        ActivityEventValidation.Validate(Stored(UserId, snapshot, T0), EventNames.ActivityStored);
        ActivityEventValidation.Validate(Updated(UserId, snapshot, T0), EventNames.ActivityUpdated);
        ActivityEventValidation.Validate(Removed(UserId, new string('s', 32), new string('e', 256), T0));

        // 100.000 punti: il massimo del contratto.
        ActivityEventValidation.Validate(
            Stored(UserId, Snapshot("file", "big", points: StreamLimits.MaxPoints, laps: 0), T0), EventNames.ActivityStored);
    }

    [Theory]
    [InlineData("stored")]
    [InlineData("updated")]
    [InlineData("removed")]
    public async Task Handlers_RejectAnInvalidEvent_BeforeAnyWrite(string handler)
    {
        await MigratedDatabase.EnsureAsync(db);
        var activities = await AnalyticsData.CountAsync(db, "activities");
        var tombstones = await AnalyticsData.CountAsync(db, "activity_tombstones");
        var tooLong = new string('s', 33);
        await using var context = MigratedDatabase.NewContext(db);
        await using var transaction = await context.Database.BeginTransactionAsync();

        var error = await Assert.ThrowsAsync<EventValidationException>(() => handler switch
        {
            "stored" => new ActivityStoredHandler(context, TestCalculator.For(context)).HandleAsync(Stored(UserId, Snapshot(tooLong, "x"), T0), CancellationToken.None),
            "updated" => new ActivityUpdatedHandler(context, TestCalculator.For(context)).HandleAsync(Updated(UserId, Snapshot(tooLong, "x"), T0), CancellationToken.None),
            _ => new ActivityRemovedHandler(context, TestCalculator.For(context)).HandleAsync(Removed(UserId, tooLong, "x", T0), CancellationToken.None),
        });

        AssertSafe(error);
        Assert.Empty(context.ChangeTracker.Entries());
        Assert.Equal(activities, await AnalyticsData.CountAsync(db, "activities"));
        Assert.Equal(tombstones, await AnalyticsData.CountAsync(db, "activity_tombstones"));
    }

    [Fact]
    public async Task StoredHandler_RejectsAnUpdatedEnvelope_AndViceVersa()
    {
        await MigratedDatabase.EnsureAsync(db);
        await using var context = MigratedDatabase.NewContext(db);
        await using var transaction = await context.Database.BeginTransactionAsync();

        await Assert.ThrowsAsync<EventValidationException>(() =>
            new ActivityStoredHandler(context, TestCalculator.For(context)).HandleAsync(Updated(UserId, Snapshot("file", "x"), T0), CancellationToken.None));
        await Assert.ThrowsAsync<EventValidationException>(() =>
            new ActivityUpdatedHandler(context, TestCalculator.For(context)).HandleAsync(Stored(UserId, Snapshot("file", "x"), T0), CancellationToken.None));
    }
}
