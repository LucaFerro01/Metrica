using System.Text.Json;
using Metrica.Contracts;
using Metrica.Ingestion.Strava;

namespace Metrica.Ingestion.Tests;

/// <summary>
/// Traduzione di un'attivita' di Strava nel modello comune (T09; REQ-015, REQ-017, DEC-010, DEC-017): mappatura completa, casi anomali,
/// riduzione degli stream oltre il tetto, limiti del contratto e valori non finiti. Nessun database.
/// </summary>
[Trait("Category", "Sync")]
public sealed class ActivityMapperTests
{
    private static readonly DateTimeOffset FetchedAt = new(2026, 3, 10, 10, 7, 30, TimeSpan.Zero);

    private static ActivityImported Map(JsonDocument detail, JsonDocument? streams = null, long id = 4242)
    {
        using (detail)
        using (streams)
        {
            return ActivityMapper.Map(id, detail, streams, FetchedAt);
        }
    }

    [Fact]
    public void FullActivity_IsTranslatedWithTheFileRoundings()
    {
        var a = Map(StravaJson.Detail(), StravaJson.Streams());

        Assert.Equal("strava", a.Source);
        Assert.Equal("4242", a.ExternalId);
        Assert.Equal(Sport.Run, a.Sport);
        Assert.Equal(StravaJson.Start, a.StartTime);
        Assert.Equal(FetchedAt, a.SourceUpdatedAt);
        Assert.Equal(3100, a.ElapsedSeconds);
        Assert.Equal(3000, a.MovingSeconds);
        Assert.Equal(10000.123, a.DistanceMeters);
        Assert.Equal(123.5, a.ElevationGainMeters);
        Assert.Equal(150.123, a.Summary.AvgHeartRate);
        Assert.Equal(180, a.Summary.MaxHeartRate);
        Assert.Equal(210.5, a.Summary.AvgPowerWatts);
        Assert.Equal(85.5, a.Summary.AvgCadence);

        Assert.Equal(2, a.Laps.Count);
        Assert.Equal(new LapData(StravaJson.Start, 1500, 5000.556), a.Laps[0]);
        Assert.Equal(StravaJson.Start.AddMinutes(25), a.Laps[1].StartTime);

        Assert.Equal([0.0, 10, 20, 30, 40], a.Stream.TimeOffsetSeconds);
        Assert.Equal([45.1234568, 45.2, 45.3, 45.4, 45.5], a.Stream.Latitude);
        Assert.Equal([9.1234567, 9.2, 9.3, 9.4, 9.5], a.Stream.Longitude);
        Assert.Equal([100.0, 100.3, 101.0, 102.0, 103.0], a.Stream.AltitudeMeters);
        Assert.Equal([120.0, 121, 122, 123, 124], a.Stream.HeartRate);
        Assert.Equal([200.0, 201, 202, 203, 204], a.Stream.PowerWatts);
        Assert.Equal([80.0, 81, 82, 83, 84], a.Stream.Cadence);
        Assert.Equal([3.0, 3.1, 3.2, 3.3, 3.4], a.Stream.SpeedMetersPerSecond);

        var segment = Assert.Single(a.Segments!);
        Assert.Equal(new SegmentEffortData("777", "Salita-del-test", 400.444, 60, 10, 30, 1, null), segment);
    }

    [Fact]
    public void Result_SerializesWithTheContractOptions_AndTheHashIgnoresTheFetchInstant()
    {
        using var detail = StravaJson.Detail();
        using var streams = StravaJson.Streams();

        var first = ActivityMapper.Map(4242, detail, streams, FetchedAt);
        var second = ActivityMapper.Map(4242, detail, streams, FetchedAt.AddHours(3));

        JsonSerializer.SerializeToUtf8Bytes(first, ContractJson.Options);   // non lancia: tutto e' finito
        Assert.Equal(ActivityContentHash.Compute(first), ActivityContentHash.Compute(second));
        Assert.NotEqual(first.SourceUpdatedAt, second.SourceUpdatedAt);
    }

    [Theory]
    [InlineData("Run", Sport.Run)]
    [InlineData("TrailRun", Sport.Run)]
    [InlineData("VirtualRun", Sport.Run)]
    [InlineData("Ride", Sport.Ride)]
    [InlineData("MountainBikeRide", Sport.Ride)]
    [InlineData("GravelRide", Sport.Ride)]
    [InlineData("EBikeRide", Sport.Ride)]
    [InlineData("VirtualRide", Sport.Ride)]
    [InlineData("Handcycle", Sport.Ride)]
    [InlineData("Velomobile", Sport.Ride)]
    [InlineData("Swim", Sport.Swim)]
    [InlineData("Walk", Sport.Other)]
    [InlineData("Yoga", Sport.Other)]
    [InlineData("QualcosaDiNuovo", Sport.Other)]
    [InlineData("", Sport.Other)]
    public void Sport_IsMappedToTheCommonModel_AndUnknownBecomesOther(string sportType, Sport expected)
    {
        var a = Map(StravaJson.Detail(edit: d => { d["sport_type"] = sportType; d["type"] = null; }));

        Assert.Equal(expected, a.Sport);
    }

    [Fact]
    public void Sport_FallsBackToTheLegacyTypeField_AndMissingFieldsBecomeOther()
    {
        Assert.Equal(Sport.Swim, Map(StravaJson.Detail(edit: d => { d["sport_type"] = null; d["type"] = "Swim"; })).Sport);
        Assert.Equal(Sport.Other, Map(StravaJson.Detail(edit: d => { d["sport_type"] = null; d["type"] = null; })).Sport);
    }

    [Fact]
    public void ActivityWithoutStreams_KeepsTheSummaryLapsAndEffortsWithTheirOwnStartDate()
    {
        var detail = StravaJson.Detail(edit: d =>
        {
            var effort = StravaJson.Effort(5, "Con-data", elapsed: 90);
            effort["start_date"] = "2026-03-01T08:10:00Z";
            var withoutDate = StravaJson.Effort(6, "Senza-data", elapsed: 90);
            d["segment_efforts"] = new object[] { effort, withoutDate };
        });

        var a = Map(detail, streams: null);

        Assert.Empty(a.Stream.TimeOffsetSeconds);
        Assert.Null(a.Stream.Latitude);
        Assert.Null(a.Stream.HeartRate);
        Assert.Equal(150.123, a.Summary.AvgHeartRate);
        Assert.Equal(2, a.Laps.Count);
        var segment = Assert.Single(a.Segments!);   // lo sforzo senza data e senza stream non ha un istante: scartato
        Assert.Equal("5", segment.ExternalSegmentId);
        Assert.Equal(600, segment.StartOffsetSeconds);
        Assert.Equal(690, segment.EndOffsetSeconds);
    }

    [Fact]
    public void StreamsWithoutTime_AreTreatedAsAbsent()
    {
        var a = Map(StravaJson.Detail(), StravaJson.Streams(s => s["time"] = null));

        Assert.Empty(a.Stream.TimeOffsetSeconds);
        Assert.Null(a.Stream.HeartRate);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    public void ManualActivityStreamsResponse_GivesAnActivityWithoutStream(string json)
    {
        var a = Map(StravaJson.Detail(), StravaJson.Parse(json));

        Assert.Empty(a.Stream.TimeOffsetSeconds);
        Assert.Null(a.Stream.HeartRate);
        Assert.Equal(150.123, a.Summary.AvgHeartRate);
    }

    [Fact]
    public void ColumnsWithADifferentLength_AreDropped_AndTheOthersKept()
    {
        var a = Map(StravaJson.Detail(), StravaJson.Streams(s => s["watts"] = StravaJson.Entry(new object[] { 1, 2 })));

        Assert.Equal(5, a.Stream.TimeOffsetSeconds.Count);
        Assert.Null(a.Stream.PowerWatts);
        Assert.NotNull(a.Stream.HeartRate);
    }

    [Fact]
    public void Segments_AbsentOrEmpty_GiveAnEmptyList()
    {
        Assert.Empty(Map(StravaJson.Detail(edit: d => d["segment_efforts"] = null), StravaJson.Streams()).Segments!);
        Assert.Empty(Map(StravaJson.Detail(edit: d => d["segment_efforts"] = Array.Empty<object>()), StravaJson.Streams()).Segments!);
    }

    [Fact]
    public void Segments_NamesAndIdsAreTruncatedToTheContractLimits_WithoutSplittingAPairOrKeepingControlCharacters()
    {
        var emoji = "\U0001F6B4";
        var detail = StravaJson.Detail(edit: d => d["segment_efforts"] = new object[]
        {
            StravaJson.Effort(new string('9', 100), new string('n', 500)),
            StravaJson.Effort(2, new string('a', SegmentEffortData.MaxNameLength - 1) + emoji),
            StravaJson.Effort(3, "Sa\tlita\u0000\n"),
        });

        var segments = Map(detail, StravaJson.Streams()).Segments!;

        Assert.Equal(SegmentEffortData.MaxExternalSegmentIdLength, segments[0].ExternalSegmentId.Length);
        Assert.Equal(SegmentEffortData.MaxNameLength, segments[0].Name.Length);
        Assert.Equal(SegmentEffortData.MaxNameLength - 1, segments[1].Name.Length);   // la coppia surrogata non si spezza
        Assert.DoesNotContain(segments[1].Name, c => char.IsSurrogate(c));
        Assert.Equal("Salita", segments[2].Name);
    }

    [Fact]
    public void Text_WithAnIsolatedSurrogateEscape_DoesNotFailTheActivity()
    {
        var detail = StravaJson.Parse("""
            {"id":4242,"name":"a\ud83d","sport_type":"Run","start_date":"2026-03-01T08:00:00Z","distance":10,"moving_time":5,"elapsed_time":6,
             "segment_efforts":[
               {"name":"sforzo-ok","elapsed_time":5,"start_date":"2026-03-01T08:00:10Z","distance":1,"segment":{"id":1,"name":"a\ud83d"}},
               {"name":"b\ude00","elapsed_time":5,"start_date":"2026-03-01T08:00:20Z","distance":1,"segment":{"id":2,"name":"a\ud83d"}},
               {"elapsed_time":5,"start_date":"2026-03-01T08:00:30Z","distance":1,"segment":{"id":"7\ud83d","name":"x"}}]}
            """);

        var a = Map(detail);

        Assert.Equal(Sport.Run, a.Sport);
        Assert.Equal(2, a.Segments!.Count);               // il terzo ha un id illeggibile: scartato
        Assert.Equal("sforzo-ok", a.Segments[0].Name);    // nome del segmento illeggibile: ripiego sul nome dello sforzo
        Assert.Equal(string.Empty, a.Segments[1].Name);   // entrambi illeggibili: nome vuoto
        JsonSerializer.SerializeToUtf8Bytes(a, ContractJson.Options);
    }

    [Fact]
    public void Segments_RanksOutsideTheContractAreDropped_AndMoreThanTheLimitAreCut()
    {
        var detail = StravaJson.Detail(edit: d => d["segment_efforts"] = Enumerable.Range(0, SegmentEffortData.MaxSegmentsPerActivity + 50)
            .Select(i => (object)StravaJson.Effort(i, "s" + i, prRank: i == 0 ? 0 : i == 1 ? 40000 : 2, komRank: i == 0 ? 3 : null))
            .ToArray());

        var segments = Map(detail, StravaJson.Streams()).Segments!;

        Assert.Equal(SegmentEffortData.MaxSegmentsPerActivity, segments.Count);
        Assert.Null(segments[0].PrRank);
        Assert.Equal(3, segments[0].KomRank);
        Assert.Null(segments[1].PrRank);
        Assert.Equal(2, segments[2].PrRank);
        Assert.Equal("0", segments[0].ExternalSegmentId);   // si tengono i primi, nell'ordine della sorgente
    }

    [Fact]
    public void Segments_PreferTheStreamIndices_AndUseStartDateOnlyAsAFallback()
    {
        var both = StravaJson.Effort(1, "Entrambi", elapsed: 7, startIndex: 1, endIndex: 3);
        both["start_date"] = "2026-03-01T08:05:00Z";          // 300 s: ignorato, c'e' lo stream
        var badIndex = StravaJson.Effort(2, "Indice-fuori", elapsed: 7, startIndex: 99, endIndex: 100);
        badIndex["start_date"] = "2026-03-01T08:00:20Z";      // indice oltre lo stream: ripiego su start_date
        var detail = StravaJson.Detail(edit: d => d["segment_efforts"] = new object[] { both, badIndex });

        var segments = Map(detail, StravaJson.Streams()).Segments!;

        Assert.Equal(2, segments.Count);
        Assert.Equal((10.0, 30.0), (segments[0].StartOffsetSeconds, segments[0].EndOffsetSeconds));
        Assert.Equal((20.0, 27.0), (segments[1].StartOffsetSeconds, segments[1].EndOffsetSeconds));
    }

    [Fact]
    public void Segments_IndicesReferToTheFullStream_EvenWhenItIsReduced()
    {
        const int count = StreamLimits.MaxPoints + 1_234;
        var effort = StravaJson.Effort(1, "Dopo-il-tetto", elapsed: 5, startIndex: 100_500, endIndex: 101_000);
        var detail = StravaJson.Detail(edit: d => d["segment_efforts"] = new object[] { effort });

        var segment = Assert.Single(Map(detail, StravaJson.BigStreams(count)).Segments!);

        Assert.Equal(100_500, segment.StartOffsetSeconds);   // tempo = indice nello stream completo
        Assert.Equal(101_000, segment.EndOffsetSeconds);
    }

    [Fact]
    public void Segments_StartingBeforeTheActivity_AreDiscarded()
    {
        var early = StravaJson.Effort(1, "Prima", elapsed: 60);
        early["start_date"] = "2026-03-01T07:59:55Z";
        var ok = StravaJson.Effort(2, "Dopo", elapsed: 60);
        ok["start_date"] = "2026-03-01T08:00:05Z";
        var detail = StravaJson.Detail(edit: d => d["segment_efforts"] = new object[] { early, ok });

        var segment = Assert.Single(Map(detail).Segments!);

        Assert.Equal("2", segment.ExternalSegmentId);
        Assert.Equal((5.0, 65.0), (segment.StartOffsetSeconds, segment.EndOffsetSeconds));
    }

    [Fact]
    public void Laps_MoreThanTheLimitAreCut_AndAMissingStartDateUsesTheStreamIndex()
    {
        var laps = Enumerable.Range(0, 1200).Select(i => (object)new Dictionary<string, object?>
        {
            ["start_date"] = StravaJson.Start.AddSeconds(i).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
            ["elapsed_time"] = 1,
            ["distance"] = 1.0,
        }).ToArray();
        Assert.Equal(1000, Map(StravaJson.Detail(edit: d => d["laps"] = laps), StravaJson.Streams()).Laps.Count);

        var noDate = new object[] { new Dictionary<string, object?> { ["elapsed_time"] = 5, ["distance"] = 2.0, ["start_index"] = 3 } };
        var lap = Assert.Single(Map(StravaJson.Detail(edit: d => d["laps"] = noDate), StravaJson.Streams()).Laps);
        Assert.Equal(StravaJson.Start.AddSeconds(30), lap.StartTime);   // time[3]
    }

    [Fact]
    public void StreamAboveTheCeiling_IsReducedUniformly_KeepingFirstAndLastPoint()
    {
        const int count = StreamLimits.MaxPoints + 1_234;

        var a = Map(StravaJson.Detail(), StravaJson.BigStreams(count));

        var time = a.Stream.TimeOffsetSeconds;
        Assert.Equal(StreamLimits.MaxPoints, time.Count);
        Assert.Equal(0, time[0]);
        Assert.Equal(count - 1, time[^1]);
        Assert.Equal(StreamLimits.MaxPoints, a.Stream.HeartRate!.Count);
        for (var k = 0; k < time.Count; k++)
        {
            // Indice di campionamento: floor(k * (n - 1) / (max - 1)); le colonne restano allineate al tempo.
            var index = (long)k * (count - 1) / (StreamLimits.MaxPoints - 1);
            Assert.Equal(index, time[k]);
            Assert.Equal(index % 200 + 1, a.Stream.HeartRate[k]);
        }

        Assert.True(Enumerable.Range(1, time.Count - 1).All(k => time[k] > time[k - 1]));
    }

    [Fact]
    public void StreamAboveTheCeiling_AlignsEveryColumnWithTheChosenPoints()
    {
        const int count = StreamLimits.MaxPoints + 777;

        var a = Map(StravaJson.Detail(), StravaJson.BigStreams(count, allColumns: true));

        var s = a.Stream;
        Assert.Equal(StreamLimits.MaxPoints, s.TimeOffsetSeconds.Count);
        foreach (var column in new[] { s.Latitude, s.Longitude, s.AltitudeMeters, s.HeartRate, s.PowerWatts, s.Cadence, s.SpeedMetersPerSecond })
        {
            Assert.Equal(StreamLimits.MaxPoints, column!.Count);
        }

        for (var k = 0; k < StreamLimits.MaxPoints; k += 97)
        {
            var i = (int)((long)k * (count - 1) / (StreamLimits.MaxPoints - 1));
            Assert.Equal(i, s.TimeOffsetSeconds[k]);
            Assert.Equal(i % 90, s.Latitude![k]);
            Assert.Equal(-(i % 180) + 0.0, s.Longitude![k]);
            Assert.Equal(i % 1000, s.AltitudeMeters![k]);
            Assert.Equal(i % 500, s.PowerWatts![k]);
            Assert.Equal(i % 250, s.Cadence![k]);
            Assert.Equal(i % 90, s.SpeedMetersPerSecond![k]);
        }

        var last = StreamLimits.MaxPoints - 1;
        Assert.Equal(count - 1, s.TimeOffsetSeconds[last]);
        Assert.Equal((count - 1) % 90, s.Latitude![last]);
    }

    [Fact]
    public void StreamExactlyAtTheCeiling_IsNotReduced()
    {
        var a = Map(StravaJson.Detail(), StravaJson.BigStreams(StreamLimits.MaxPoints));

        Assert.Equal(StreamLimits.MaxPoints, a.Stream.TimeOffsetSeconds.Count);
        Assert.Equal(StreamLimits.MaxPoints - 1, a.Stream.TimeOffsetSeconds[^1]);
        Assert.Equal(1, a.Stream.TimeOffsetSeconds[1]);
    }

    [Fact]
    public void Reduction_IsDeterministic()
    {
        var first = Map(StravaJson.Detail(), StravaJson.BigStreams(StreamLimits.MaxPoints + 777));
        var second = Map(StravaJson.Detail(), StravaJson.BigStreams(StreamLimits.MaxPoints + 777));

        Assert.Equal(ActivityContentHash.Compute(first), ActivityContentHash.Compute(second));
    }

    [Fact]
    public void NonFiniteValues_AreDiscarded_AndTheResultStaysSerializable()
    {
        var detail = StravaJson.Parse("""
            {"id":4242,"sport_type":"Run","start_date":"2026-03-01T08:00:00Z","distance":1e999,"moving_time":3000,"elapsed_time":1e999,
             "total_elevation_gain":1e999,"average_heartrate":1e999,"max_heartrate":1e999,"average_watts":1e999,"average_cadence":1e999,
             "laps":[{"start_date":"2026-03-01T08:00:00Z","elapsed_time":1e999,"distance":1e999}],
             "segment_efforts":[{"elapsed_time":60,"start_index":0,"end_index":1,"distance":1e999,"segment":{"id":9,"name":"x","distance":1e999}}]}
            """);
        var streams = StravaJson.Parse("""
            {"time":{"data":[0,10,1e999,30]},"altitude":{"data":[1e999,100,100,100]},"heartrate":{"data":[120,1e999,122,123]},
             "latlng":{"data":[[1e999,9],[45,9],[45,9],[45,9]]}}
            """);

        var a = Map(detail, streams);

        JsonSerializer.SerializeToUtf8Bytes(a, ContractJson.Options);
        Assert.Equal(0, a.DistanceMeters);
        Assert.Equal(3000, a.ElapsedSeconds);                // senza il valore proprio si ripiega sul tempo in movimento
        Assert.Null(a.ElevationGainMeters);
        Assert.Null(a.Summary.AvgHeartRate);
        Assert.Null(a.Summary.MaxHeartRate);
        Assert.Null(a.Summary.AvgPowerWatts);
        Assert.Null(a.Summary.AvgCadence);
        Assert.Equal([0.0, 10, 30], a.Stream.TimeOffsetSeconds);   // il punto con il tempo non finito e' scartato
        Assert.Equal([null, 100.0, 100.0], a.Stream.AltitudeMeters);
        Assert.Equal([120.0, null, 123.0], a.Stream.HeartRate);
        Assert.Equal([null, 45.0, 45.0], a.Stream.Latitude);
        Assert.Equal([null, 9.0, 9.0], a.Stream.Longitude);
    }

    [Fact]
    public void ValuesOutsideThePlausibleRange_BecomeAbsent_LikeForFiles()
    {
        var streams = StravaJson.Streams(s =>
        {
            s["altitude"] = StravaJson.Entry(new object[] { 25000.0, 100.0, 100.0, 100.0, 100.0 });
            s["heartrate"] = StravaJson.Entry(new object[] { 0, 400, 150, 150, 150 });
            s["latlng"] = StravaJson.Entry(new object[] { new[] { 95.0, 9.0 }, new[] { 45.0, 200.0 }, new[] { 45.0, 9.0 }, new[] { 45.0, 9.0 }, new[] { 45.0, 9.0 } });
        });

        var a = Map(StravaJson.Detail(), streams);

        Assert.Equal([null, 100.0, 100.0, 100.0, 100.0], a.Stream.AltitudeMeters);
        Assert.Equal([null, null, 150.0, 150.0, 150.0], a.Stream.HeartRate);
        Assert.Equal([null, null, 45.0, 45.0, 45.0], a.Stream.Latitude);
        Assert.Equal([null, null, 9.0, 9.0, 9.0], a.Stream.Longitude);
    }

    [Fact]
    public void Time_IsNonDecreasing_AndNeverNegative()
    {
        var streams = StravaJson.Streams(s => s["time"] = StravaJson.Entry(new object[] { -5, 5, 3, 7, 7 }));

        var a = Map(StravaJson.Detail(), streams);

        Assert.Equal([0.0, 5, 5, 7, 7], a.Stream.TimeOffsetSeconds);
    }

    [Fact]
    public void MissingStartDate_IsAnUnmappableActivity_WithAFixedMessage()
    {
        var detail = StravaJson.Detail(edit: d => d["start_date"] = null);

        var ex = Assert.Throws<StravaMappingException>(() => Map(detail));

        Assert.DoesNotContain("Giro-segreto", ex.Message);
    }
}
