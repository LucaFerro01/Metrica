using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Metrica.Contracts.Tests;

public sealed class StravaContractsTests
{
    private static readonly Guid User = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTimeOffset T0 = new(2026, 11, 12, 6, 30, 0, TimeSpan.Zero);

    private static StreamColumns Stream() => new(
        [0.0, 1.0, 2.0],
        [45.0, 45.1, 45.2],
        [9.0, 9.1, 9.2],
        [100.0, 101.0, 102.0],
        [140.0, 141.0, null],
        null,
        [80.0, 81.0, 82.0],
        [3.0, 3.1, 3.2]);

    private static SegmentEffortData Seg(string id = "seg-1") =>
        new(id, "Salita", 1200.5, 300.25, 10.0, 310.25, 2, null);

    private static ActivityImported Activity() => new(
        "strava", "42", Sport.Ride, T0, 3600, 3500, 10000, 120.5,
        new ActivitySummary(150, 180, 200, 85),
        [new LapData(T0, 1800, 5000), new LapData(T0.AddSeconds(1800), 1800, 5000)],
        Stream(),
        T0.AddHours(2),
        [Seg(), Seg("seg-2")]);

    private static string Json(ActivityImported a) => JsonSerializer.Serialize(a, ContractJson.Options);

    [Fact]
    public void RoundTrip_WithNewFields()
    {
        var a = Activity();
        var copy = JsonSerializer.Deserialize<ActivityImported>(Json(a), ContractJson.Options)!;

        Assert.Equal(a.SourceUpdatedAt, copy.SourceUpdatedAt);
        Assert.NotNull(copy.Segments);
        Assert.Equal(a.Segments!.ToArray(), copy.Segments.ToArray());
    }

    [Fact]
    public void RoundTrip_WithoutNewFields_KeepsThemNull()
    {
        var a = Activity() with { SourceUpdatedAt = null, Segments = null };
        var copy = JsonSerializer.Deserialize<ActivityImported>(Json(a), ContractJson.Options)!;

        Assert.Null(copy.SourceUpdatedAt);
        Assert.Null(copy.Segments);
    }

    [Fact]
    public void OldV1Json_WithoutNewProperties_Deserializes()
    {
        var node = JsonNode.Parse(Json(Activity()))!.AsObject();
        node.Remove("sourceUpdatedAt");
        node.Remove("segments");

        var copy = JsonSerializer.Deserialize<ActivityImported>(node.ToJsonString(), ContractJson.Options)!;

        Assert.Equal("42", copy.ExternalId);
        Assert.Null(copy.SourceUpdatedAt);
        Assert.Null(copy.Segments);
    }

    [Fact]
    public void UnknownProperties_AreIgnored()
    {
        var node = JsonNode.Parse(Json(Activity()))!.AsObject();
        node["futuro"] = 1;
        node["segments"]!.AsArray()[0]!.AsObject()["extra"] = "x";

        var copy = JsonSerializer.Deserialize<ActivityImported>(node.ToJsonString(), ContractJson.Options)!;

        Assert.Equal(2, copy.Segments!.Count);
    }

    [Fact]
    public void SegmentLimits_HaveDocumentedValues()
    {
        Assert.Equal(64, SegmentEffortData.MaxExternalSegmentIdLength);
        Assert.Equal(200, SegmentEffortData.MaxNameLength);
        Assert.Equal(1000, SegmentEffortData.MaxSegmentsPerActivity);
    }

    [Fact]
    public void NewEventNames_AreOutboxCompatible()
    {
        Assert.Equal("ActivityDeleted", EventNames.ActivityDeleted);
        Assert.Equal("ingestion.activity.deleted", EventNames.ActivityDeletedSubject);
        Assert.Equal("ActivitySourceRevoked", EventNames.ActivitySourceRevoked);
        Assert.Equal("ingestion.activity-source.revoked", EventNames.ActivitySourceRevokedSubject);
        Assert.StartsWith("ingestion.", EventNames.ActivityDeletedSubject);
        Assert.StartsWith("ingestion.", EventNames.ActivitySourceRevokedSubject);
    }

    [Fact]
    public void DeletedAndRevoked_RoundTrip()
    {
        var d = JsonSerializer.Deserialize<ActivityDeleted>(
            JsonSerializer.Serialize(new ActivityDeleted("strava", "42"), ContractJson.Options), ContractJson.Options);
        var r = JsonSerializer.Deserialize<ActivitySourceRevoked>(
            JsonSerializer.Serialize(new ActivitySourceRevoked("strava"), ContractJson.Options), ContractJson.Options);

        Assert.Equal(new ActivityDeleted("strava", "42"), d);
        Assert.Equal(new ActivitySourceRevoked("strava"), r);
    }

    [Fact]
    public void EnvelopeIds_AreStable_AndSensitiveToEveryArgument()
    {
        var u2 = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var all = new[]
        {
            EnvelopeIds.ForActivity(User, "strava", "42", T0),
            EnvelopeIds.ForActivity(u2, "strava", "42", T0),
            EnvelopeIds.ForActivity(User, "file", "42", T0),
            EnvelopeIds.ForActivity(User, "strava", "43", T0),
            EnvelopeIds.ForActivity(User, "strava", "42", T0.AddTicks(1)),
            EnvelopeIds.ForDeletion(User, "strava", "42", T0),
            EnvelopeIds.ForDeletion(u2, "strava", "42", T0),
            EnvelopeIds.ForDeletion(User, "file", "42", T0),
            EnvelopeIds.ForDeletion(User, "strava", "43", T0),
            EnvelopeIds.ForDeletion(User, "strava", "42", T0.AddTicks(1)),
            EnvelopeIds.ForRevocation(User, "strava", "t1"),
            EnvelopeIds.ForRevocation(u2, "strava", "t1"),
            EnvelopeIds.ForRevocation(User, "file", "t1"),
            EnvelopeIds.ForRevocation(User, "strava", "t2"),
        };

        Assert.Equal(all.Length, all.Distinct().Count());
        Assert.DoesNotContain(Guid.Empty, all);
        Assert.Equal(all[0], EnvelopeIds.ForActivity(User, "strava", "42", T0));
        Assert.Equal(all[5], EnvelopeIds.ForDeletion(User, "strava", "42", T0));
        Assert.Equal(all[10], EnvelopeIds.ForRevocation(User, "strava", "t1"));
    }

    [Fact]
    public void EnvelopeIds_SameInstantInDifferentOffsets_GivesSameId()
    {
        var local = T0.ToOffset(TimeSpan.FromHours(5));
        Assert.Equal(
            EnvelopeIds.ForActivity(User, "strava", "42", T0),
            EnvelopeIds.ForActivity(User, "strava", "42", local));
    }

    [Fact]
    public void EnvelopeIds_SeparatorsAreUnambiguous()
    {
        Assert.NotEqual(
            EnvelopeIds.ForRevocation(User, "ab", "c"),
            EnvelopeIds.ForRevocation(User, "a", "bc"));
        Assert.NotEqual(
            EnvelopeIds.ForActivity(User, "a:b", "c", T0),
            EnvelopeIds.ForActivity(User, "a", "b:c", T0));
    }

    [Fact]
    public void EnvelopeIds_AreVersion8Variant1Guids()
    {
        var s = EnvelopeIds.ForActivity(User, "strava", "42", T0).ToString("D");
        Assert.Equal('8', s[14]);
        Assert.Contains(s[19], "89ab");
    }

    [Fact]
    public void ContentHash_IsStableLowercaseHex()
    {
        var h = ActivityContentHash.Compute(Activity());
        Assert.Equal(h, ActivityContentHash.Compute(Activity()));
        Assert.Matches("^[0-9a-f]{64}$", h);
    }

    [Fact]
    public void ContentHash_IgnoresSourceUpdatedAt_SourceAndExternalId_AndJsonPropertyOrder()
    {
        var a = Activity();
        var h = ActivityContentHash.Compute(a);

        Assert.Equal(h, ActivityContentHash.Compute(a with { SourceUpdatedAt = null }));
        Assert.Equal(h, ActivityContentHash.Compute(a with { SourceUpdatedAt = T0.AddDays(9) }));
        Assert.Equal(h, ActivityContentHash.Compute(a with { Source = "x", ExternalId = "y" }));

        var obj = JsonNode.Parse(Json(a))!.AsObject();
        var reversed = new JsonObject();
        foreach (var p in obj.Reverse())
        {
            reversed[p.Key] = p.Value?.DeepClone();
        }

        var copy = JsonSerializer.Deserialize<ActivityImported>(reversed.ToJsonString(), ContractJson.Options)!;
        Assert.Equal(h, ActivityContentHash.Compute(copy));
    }

    [Fact]
    public void ContentHash_NullSegmentsEqualsEmpty_ButDiffersFromSomeSegments()
    {
        var a = Activity();
        Assert.Equal(
            ActivityContentHash.Compute(a with { Segments = null }),
            ActivityContentHash.Compute(a with { Segments = [] }));
        Assert.NotEqual(
            ActivityContentHash.Compute(a with { Segments = null }),
            ActivityContentHash.Compute(a));
    }

    public static TheoryData<string> Mutations() => new()
    {
        "sport", "start", "elapsed", "moving", "distance", "elevation", "elevationNull",
        "avgHr", "lap", "lapRemoved", "time", "lat", "hrZero", "powerAdded", "speedTiny",
        "segName", "segDistance", "segRank", "segKom", "segAdded", "segOrder", "segId",
        "maxHr", "avgPower", "avgCadence", "lapStart", "lapElapsed", "lon", "alt", "cadence",
        "segElapsed", "segStartOffset", "segEndOffset", "seg2Id",
    };

    [Theory]
    [MemberData(nameof(Mutations))]
    public void ContentHash_ChangesWhenAnyDataChanges(string mutation)
    {
        var a = Activity();
        var s = a.Stream;
        var segs = a.Segments!.ToArray();
        ActivityImported b = mutation switch
        {
            "sport" => a with { Sport = Sport.Run },
            "start" => a with { StartTime = T0.AddSeconds(1) },
            "elapsed" => a with { ElapsedSeconds = 3601 },
            "moving" => a with { MovingSeconds = 3501 },
            "distance" => a with { DistanceMeters = 10000.5 },
            "elevation" => a with { ElevationGainMeters = 121 },
            "elevationNull" => a with { ElevationGainMeters = null },
            "avgHr" => a with { Summary = a.Summary with { AvgHeartRate = 151 } },
            "lap" => a with { Laps = [a.Laps[0], a.Laps[1] with { DistanceMeters = 5001 }] },
            "lapRemoved" => a with { Laps = [a.Laps[0]] },
            "time" => a with { Stream = s with { TimeOffsetSeconds = [0.0, 1.0, 2.001] } },
            "lat" => a with { Stream = s with { Latitude = [45.0, 45.1, 45.2000001] } },
            "hrZero" => a with { Stream = s with { HeartRate = [140.0, 141.0, 0.0] } },
            "powerAdded" => a with { Stream = s with { PowerWatts = [1.0, 2.0, 3.0] } },
            "speedTiny" => a with { Stream = s with { SpeedMetersPerSecond = [3.0, 3.1, 3.2000000001] } },
            "segName" => a with { Segments = [segs[0] with { Name = "Altra" }, segs[1]] },
            "segDistance" => a with { Segments = [segs[0] with { DistanceMeters = 1200.6 }, segs[1]] },
            "segRank" => a with { Segments = [segs[0] with { PrRank = 3 }, segs[1]] },
            "segKom" => a with { Segments = [segs[0] with { KomRank = 1 }, segs[1]] },
            "segAdded" => a with { Segments = [.. segs, Seg("seg-3")] },
            "segOrder" => a with { Segments = [segs[1], segs[0]] },
            "segId" => a with { Segments = [segs[0] with { ExternalSegmentId = "zzz" }, segs[1]] },
            "maxHr" => a with { Summary = a.Summary with { MaxHeartRate = 181 } },
            "avgPower" => a with { Summary = a.Summary with { AvgPowerWatts = 201 } },
            "avgCadence" => a with { Summary = a.Summary with { AvgCadence = 86 } },
            "lapStart" => a with { Laps = [a.Laps[0] with { StartTime = T0.AddSeconds(1) }, a.Laps[1]] },
            "lapElapsed" => a with { Laps = [a.Laps[0] with { ElapsedSeconds = 1801 }, a.Laps[1]] },
            "lon" => a with { Stream = s with { Longitude = [9.0, 9.1, 9.2000001] } },
            "alt" => a with { Stream = s with { AltitudeMeters = [100.0, 101.0, 102.1] } },
            "cadence" => a with { Stream = s with { Cadence = [80.0, 81.0, 83.0] } },
            "segElapsed" => a with { Segments = [segs[0] with { ElapsedSeconds = 301 }, segs[1]] },
            "segStartOffset" => a with { Segments = [segs[0] with { StartOffsetSeconds = 11 }, segs[1]] },
            "segEndOffset" => a with { Segments = [segs[0] with { EndOffsetSeconds = 311 }, segs[1]] },
            "seg2Id" => a with { Segments = [segs[0], segs[1] with { ExternalSegmentId = "zzz" }] },
            _ => throw new ArgumentOutOfRangeException(nameof(mutation)),
        };

        Assert.NotEqual(ActivityContentHash.Compute(a), ActivityContentHash.Compute(b));
    }

    [Fact]
    public void ContentHash_NullColumnDiffersFromColumnOfNulls_AndZeroSignIsNormalized()
    {
        var a = Activity();
        var s = a.Stream;
        Assert.NotEqual(
            ActivityContentHash.Compute(a with { Stream = s with { PowerWatts = null } }),
            ActivityContentHash.Compute(a with { Stream = s with { PowerWatts = [null, null, null] } }));
        Assert.Equal(
            ActivityContentHash.Compute(a with { ElevationGainMeters = 0.0 }),
            ActivityContentHash.Compute(a with { ElevationGainMeters = -0.0 }));
    }

    [Fact]
    public void ContentHash_AllNaNBitPatternsAreEquivalent()
    {
        var otherNaN = BitConverter.Int64BitsToDouble(unchecked((long)0xFFF8000000000001UL));
        Assert.True(double.IsNaN(otherNaN));
        var a = Activity();
        Assert.Equal(
            ActivityContentHash.Compute(a with { DistanceMeters = double.NaN }),
            ActivityContentHash.Compute(a with { DistanceMeters = otherNaN }));
    }

    [Fact]
    public void MaxSegmentsWithWorstCaseEscapedNames_StaysFarUnderEightMegabytes()
    {
        // Ogni carattere del nome viene scritto come escape unicode (\uXXXX, 6 byte).
        var name = new string('\u0001', SegmentEffortData.MaxNameLength);
        var id = new string('\u0001', SegmentEffortData.MaxExternalSegmentIdLength);
        var segs = Enumerable.Range(0, SegmentEffortData.MaxSegmentsPerActivity)
            .Select(_ => new SegmentEffortData(id, name, -12345.678901234, -12345.678901234, -12345.678901234, -12345.678901234, 1000, 1000))
            .ToArray();
        var envelope = new EventEnvelope<ActivityImported>(
            Guid.NewGuid(), EventNames.ActivityImported, 1, T0, User, User, Activity() with { Segments = segs });

        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, ContractJson.Options);

        Assert.True(bytes.Length < 4 * 1024 * 1024, $"Dimensione {bytes.Length} byte");
    }

    [Fact]
    public void ContentHash_DoesNotDependOnCurrentCulture()
    {
        var old = CultureInfo.CurrentCulture;
        try
        {
            var h = ActivityContentHash.Compute(Activity());
            CultureInfo.CurrentCulture = new CultureInfo("it-IT");
            Assert.Equal(h, ActivityContentHash.Compute(Activity()));
        }
        finally
        {
            CultureInfo.CurrentCulture = old;
        }
    }
}
