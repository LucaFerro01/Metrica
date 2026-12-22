using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

namespace Metrica.Contracts.Tests;

public sealed class ActivityEventsTests(ITestOutputHelper output)
{
    private static readonly Guid User = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid ActivityId = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly DateTimeOffset T0 = new(2026, 11, 12, 6, 30, 0, TimeSpan.Zero);

    private static ActivitySnapshot Snapshot(StreamColumns? stream = null) => new(
        ActivityId, "strava", "42", Sport.Ride, T0, 3600, 3500, 10000, 120.5,
        new ActivitySummary(150, 180, 200, 85),
        [new LapData(T0, 1800, 5000), new LapData(T0.AddSeconds(1800), 1800, 5000)],
        stream ?? new StreamColumns(
            [0.0, 1.0, 2.0], [45.0, 45.1, 45.2], [9.0, 9.1, 9.2], [100.0, 101.0, 102.0],
            [140.0, 141.0, null], null, [80.0, 81.0, 82.0], [3.0, 3.1, 3.2]),
        T0.AddHours(2));

    private static EventEnvelope<T> Envelope<T>(string type, T data) => new(
        Guid.Parse("11111111-1111-1111-1111-111111111111"), type, 1, T0, User,
        Guid.Parse("33333333-3333-3333-3333-333333333333"), data);

    [Theory]
    [InlineData("ActivityStored")]
    [InlineData("ActivityUpdated")]
    public void Snapshot_RoundTrip_KeepsEveryField(string type)
    {
        var json = JsonSerializer.Serialize(Envelope(type, Snapshot()), ContractJson.Options);
        var copy = JsonSerializer.Deserialize<EventEnvelope<ActivitySnapshot>>(json, ContractJson.Options)!;
        var a = Snapshot();

        Assert.Equal(type, copy.Type);
        Assert.Equal(1, copy.Version);
        Assert.Equal(a.ActivityId, copy.Data.ActivityId);
        Assert.Equal(a.Source, copy.Data.Source);
        Assert.Equal(a.ExternalId, copy.Data.ExternalId);
        Assert.Equal(a.Sport, copy.Data.Sport);
        Assert.Equal(a.StartTime, copy.Data.StartTime);
        Assert.Equal(a.ElapsedSeconds, copy.Data.ElapsedSeconds);
        Assert.Equal(a.MovingSeconds, copy.Data.MovingSeconds);
        Assert.Equal(a.DistanceMeters, copy.Data.DistanceMeters);
        Assert.Equal(a.ElevationGainMeters, copy.Data.ElevationGainMeters);
        Assert.Equal(a.Summary, copy.Data.Summary);
        Assert.Equal(a.Laps.ToArray(), copy.Data.Laps.ToArray());
        Assert.Equal(a.SourceUpdatedAt, copy.Data.SourceUpdatedAt);
        Assert.Equal(a.Stream.TimeOffsetSeconds.ToArray(), copy.Data.Stream.TimeOffsetSeconds.ToArray());
        Assert.Equal(a.Stream.AltitudeMeters!.ToArray(), copy.Data.Stream.AltitudeMeters!.ToArray());
        Assert.Equal(new double?[] { 140, 141, null }, copy.Data.Stream.HeartRate!.ToArray());
        Assert.Null(copy.Data.Stream.PowerWatts);
    }

    [Fact]
    public void Snapshot_WithoutOptionalValues_WritesExplicitNulls()
    {
        var s = Snapshot() with { ElevationGainMeters = null, SourceUpdatedAt = null };
        var json = JsonSerializer.Serialize(s, ContractJson.Options);
        using var doc = JsonDocument.Parse(json);

        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("elevationGainMeters").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("sourceUpdatedAt").ValueKind);
        Assert.Equal("ride", doc.RootElement.GetProperty("sport").GetString());
        var copy = JsonSerializer.Deserialize<ActivitySnapshot>(json, ContractJson.Options)!;
        Assert.Null(copy.ElevationGainMeters);
        Assert.Null(copy.SourceUpdatedAt);
    }

    [Fact]
    public void Removed_RoundTrip()
    {
        var removed = new ActivityRemoved(ActivityId, "strava", "42");
        var json = JsonSerializer.Serialize(Envelope(EventNames.ActivityRemoved, removed), ContractJson.Options);
        var copy = JsonSerializer.Deserialize<EventEnvelope<ActivityRemoved>>(json, ContractJson.Options)!;

        Assert.Equal(removed, copy.Data);
        Assert.Equal(EventNames.ActivityRemoved, copy.Type);
    }

    [Fact]
    public void WorstCase_100000PointsAllColumns_StaysUnderEightMegabytes()
    {
        const int n = StreamLimits.MaxPoints;
        var stream = new StreamColumns(
            Enumerable.Repeat(99999.999, n).ToArray(),
            Enumerable.Repeat<double?>(-123.1234567, n).ToArray(),
            Enumerable.Repeat<double?>(-123.1234567, n).ToArray(),
            Enumerable.Repeat<double?>(-1234.5, n).ToArray(),
            Enumerable.Repeat<double?>(255.0, n).ToArray(),
            Enumerable.Repeat<double?>(2000.0, n).ToArray(),
            Enumerable.Repeat<double?>(255.0, n).ToArray(),
            Enumerable.Repeat<double?>(12.345, n).ToArray());

        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            Envelope(EventNames.ActivityStored, Snapshot(stream)), ContractJson.Options);

        output.WriteLine($"Dimensione caso peggiore: {bytes.Length} byte ({bytes.Length / 1024.0 / 1024.0:F3} MiB), limite {8 * 1024 * 1024}");
        Assert.True(bytes.Length < 8 * 1024 * 1024, $"Dimensione {bytes.Length} byte oltre il limite di 8 MiB");
    }

    [Fact]
    public void EnvelopeIds_AreDeterministic_AndSensitiveToEveryArgument()
    {
        var u2 = Guid.Parse("99999999-9999-9999-9999-999999999999");
        var factories = new Func<Guid, string, string, DateTimeOffset, Guid>[]
        {
            EnvelopeIds.ForActivityStored, EnvelopeIds.ForActivityUpdated, EnvelopeIds.ForActivityRemoved,
        };

        foreach (var f in factories)
        {
            Assert.Equal(f(User, "strava", "42", T0), f(User, "strava", "42", T0));
            Assert.NotEqual(f(User, "strava", "42", T0), f(u2, "strava", "42", T0));
            Assert.NotEqual(f(User, "strava", "42", T0), f(User, "file", "42", T0));
            Assert.NotEqual(f(User, "strava", "42", T0), f(User, "strava", "43", T0));
            Assert.NotEqual(f(User, "strava", "42", T0), f(User, "strava", "42", T0.AddMicroseconds(1)));
        }

        Assert.Equal(
            EnvelopeIds.ForActivityRepublished(User, "strava", "42", T0, 1),
            EnvelopeIds.ForActivityRepublished(User, "strava", "42", T0, 1));
        Assert.NotEqual(
            EnvelopeIds.ForActivityRepublished(User, "strava", "42", T0, 1),
            EnvelopeIds.ForActivityRepublished(User, "strava", "42", T0, 2));
        Assert.NotEqual(
            EnvelopeIds.ForActivityRepublished(User, "strava", "42", T0, 1),
            EnvelopeIds.ForActivityRepublished(User, "strava", "42", T0.AddMicroseconds(1), 1));
    }

    [Fact]
    public void EnvelopeIds_AreTruncatedToTheMicrosecond()
    {
        // Il database conserva i microsecondi: istanti che differiscono solo per ticks sotto 1 us danno lo stesso id.
        Assert.Equal(
            EnvelopeIds.ForActivityStored(User, "strava", "42", T0),
            EnvelopeIds.ForActivityStored(User, "strava", "42", T0.AddTicks(9)));
        Assert.Equal(
            EnvelopeIds.ForActivityRepublished(User, "strava", "42", T0, 3),
            EnvelopeIds.ForActivityRepublished(User, "strava", "42", T0.AddTicks(9), 3));
        Assert.NotEqual(
            EnvelopeIds.ForActivityRemoved(User, "strava", "42", T0),
            EnvelopeIds.ForActivityRemoved(User, "strava", "42", T0.AddTicks(10)));
    }

    [Fact]
    public void EnvelopeIds_OfActivities_NeverCollideWithTheOnesOfIngestion()
    {
        var ingestion = new[]
        {
            EnvelopeIds.ForActivity(User, "strava", "42", T0),
            EnvelopeIds.ForDeletion(User, "strava", "42", T0),
            EnvelopeIds.ForRevocation(User, "strava", "42"),
        };
        var activities = new[]
        {
            EnvelopeIds.ForActivityStored(User, "strava", "42", T0),
            EnvelopeIds.ForActivityUpdated(User, "strava", "42", T0),
            EnvelopeIds.ForActivityRemoved(User, "strava", "42", T0),
            EnvelopeIds.ForActivityRepublished(User, "strava", "42", T0, 1),
        };

        Assert.Equal(activities.Length, activities.Distinct().Count());
        Assert.Empty(ingestion.Intersect(activities));
    }

    [Fact]
    public void EnvelopeIds_AreVersion8Variant1Guids()
    {
        var s = EnvelopeIds.ForActivityStored(User, "strava", "42", T0).ToString("D");
        Assert.Equal('8', s[14]);
        Assert.Contains(s[19], "89ab");
    }

    [Fact]
    public void ApiAudiences_Analytics_IsDistinct()
    {
        Assert.Equal("metrica-analytics", ApiAudiences.Analytics);
        Assert.Equal(
            4,
            new[] { ApiAudiences.Ingestion, ApiAudiences.Activities, ApiAudiences.Identity, ApiAudiences.Analytics }
                .Distinct().Count());
    }

    [Fact]
    public void ApiAudiences_TrainingPlan_IsDistinct()
    {
        Assert.Equal("metrica-training-plan", ApiAudiences.TrainingPlan);
        Assert.Equal(
            5,
            new[] { ApiAudiences.Ingestion, ApiAudiences.Activities, ApiAudiences.Identity, ApiAudiences.Analytics, ApiAudiences.TrainingPlan }
                .Distinct().Count());
    }
}
