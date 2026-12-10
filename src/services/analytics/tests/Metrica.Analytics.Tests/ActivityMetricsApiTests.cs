using System.Text.Json;
using Metrica.Analytics.Formulas;
using Metrica.Contracts;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.ReadJson;
using static Metrica.Analytics.Tests.SnapshotEvents;

namespace Metrica.Analytics.Tests;

/// <summary>
/// <c>GET /activities/{activityId}/metrics</c> (REQ-011..REQ-014, REQ-023; AC-001, AC-010, AC-011, AC-012, AC-020): le metriche salvate di
/// un'attivita', con metodo, tempo nelle zone, record, campioni di stima, motivi di omissione e anomalie come codici. L'id e' quello
/// dell'attivita' in <c>activities</c>; uno sconosciuto o di un altro utente da' lo stesso 404.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Api")]
public sealed class ActivityMetricsApiTests(TimescaleFixture db, NatsFixture nats)
{
    private static readonly DateTimeOffset RideStart = new(2026, 8, 20, 8, 0, 0, TimeSpan.Zero);

    private static string NewExternalId() => $"ext-{Guid.NewGuid():N}";

    private async Task<ActivitySnapshot> StoreAsync(Guid user, ActivitySnapshot data, DateTimeOffset? at = null)
    {
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(user, data, at ?? T0)));
        return data;
    }

    private static ActivitySnapshot Ride(Func<int, double?>? power, Func<int, double?>? heartRate = null, int points = 3601) =>
        Streams.Activity(NewExternalId(), Sport.Ride, Streams.Build(points, power: power, heartRate: heartRate), RideStart, distance: 30_000, moving: points - 1);

    private async Task<Guid> UserWithFullProfileAsync()
    {
        var user = Guid.NewGuid();
        await MetricsData.SetFullProfileAsync(db, user);
        return user;
    }

    [Fact]
    public async Task Ac001_RideWithPowerAndHeartRate_ExposesLoadNpIfZonesRecordsAndEstimateSamples()
    {
        var user = await UserWithFullProfileAsync();
        var data = await StoreAsync(user, Ride(_ => 200.0, _ => 150.0));
        await using var rig = await ApiRig.StartAsync(db, nats);

        var response = await rig.GetAsync(user, $"/activities/{data.ActivityId}/metrics");

        Assert.Equal(200, response.Code);
        var json = response.Json;
        Assert.Equal(data.ActivityId, json.Prop("activityId").GetGuid());
        Assert.Equal(("ride", "2026-08-20"), (json.Str("sport"), json.Str("day")));
        Assert.Equal(1, json.Prop("algorithmVersion").GetInt32());
        Assert.Equal(TestCalculator.Now.UtcDateTime, json.Prop("computedAt").GetDateTimeOffset().UtcDateTime);
        Assert.False(json.Prop("recomputing").GetBoolean());

        // Un'ora a 200 W con FTP 200 W: NP 200, IF 1, TSS = 3600 * 200 * 1 / (200 * 3600) * 100 = 100.
        Assert.Equal(100, json.Prop("load").Num("tss"), 6);
        Assert.Equal("power-np-coggan", json.Prop("load").Str("method"));
        Assert.Equal(200, json.Num("normalizedPower"), 6);
        Assert.Equal(1, json.Num("intensityFactor"), 6);
        Assert.True(json.IsNull("pacePer100m"));

        // Zone: potenza su FTP 200 (limiti 110, 150, 180, 210, 240, 300; 200 W nella quarta); FC Karvonen 190/50 (134, 148, 162, 176; 150 bpm nella terza).
        var zones = json.Items("zones");
        Assert.Equal(["hr", "power"], zones.Select(z => z.Str("metric")));
        var hr = zones[0];
        Assert.Equal(("bpm", "hr-karvonen-5"), (hr.Str("unit"), hr.Str("method")));
        Assert.Equal([134d, 148, 162, 176], hr.Items("limits").Select(v => v.GetDouble()));
        Assert.Equal([0d, 0, 3600, 0, 0], hr.Items("seconds").Select(v => v.GetDouble()));
        Assert.Equal(3600, hr.Num("totalSeconds"), 6);
        var power = zones[1];
        Assert.Equal(("W", "power-coggan-7"), (power.Str("unit"), power.Str("method")));
        Assert.Equal([110d, 150, 180, 210, 240, 300], power.Items("limits").Select(v => v.GetDouble()));
        Assert.Equal([0d, 0, 0, 3600, 0, 0, 0], power.Items("seconds").Select(v => v.GetDouble()));

        // Record a 5 s, 1, 5, 20 e 60 minuti: potenza costante, tutti 200 W (watt).
        var records = json.Items("records");
        Assert.Equal(["5s", "1min", "5min", "20min", "60min"], records.Select(r => r.Str("windowKey")));
        Assert.All(records, r => Assert.Equal(("power", "W", 200d), (r.Str("kind"), r.Str("unit"), r.Num("value"))));

        // Campioni per le stime: VO2max in bici 10,8 * 200 / 70 + 7 (metodo della formula); energia netta 200 W * 3600 s / 0,24 = 3000 kJ.
        Assert.Equal(10.8 * 200 / 70 + 7, json.Prop("vo2maxSample").Num("value"), 6);
        Assert.Equal(("ml/kg/min", "vo2max-acsm-cycling-5min"), (json.Prop("vo2maxSample").Str("unit"), json.Prop("vo2maxSample").Str("method")));
        Assert.Equal(3000, json.Prop("energySample").Num("value"), 6);
        Assert.Equal(("kJ", "energy-power-eff24"), (json.Prop("energySample").Str("unit"), json.Prop("energySample").Str("method")));
        Assert.Empty(json.Items("omitted"));
        Assert.Empty(json.Items("anomalies"));
    }

    [Fact]
    public async Task Ac011_ActivityWithoutStream_ExposesTheReasonCodes_AndNothingElse()
    {
        var user = await UserWithFullProfileAsync();
        var data = await StoreAsync(user, Streams.Activity(NewExternalId(), Sport.Ride, Streams.Empty(), RideStart));
        await using var rig = await ApiRig.StartAsync(db, nats);

        var json = (await rig.GetAsync(user, $"/activities/{data.ActivityId}/metrics")).Json;

        Assert.True(json.IsNull("load"));
        Assert.True(json.IsNull("normalizedPower"));
        Assert.True(json.IsNull("vo2maxSample"));
        Assert.True(json.IsNull("energySample"));
        Assert.Empty(json.Items("zones"));
        Assert.Empty(json.Items("records"));
        var omitted = json.Items("omitted").ToDictionary(o => o.Str("key")!, o => o.Str("reason")!);
        foreach (var key in new[] { "tss", "intensity_factor", "normalized_power", "vo2max", "energy", "zones.hr", "zones.power", "record.power.5s", "record.power.60min" })
        {
            Assert.Equal("missing-stream", omitted[key]);
        }

        Assert.Equal(omitted.Keys.Order(StringComparer.Ordinal), json.Items("omitted").Select(o => o.Str("key")!));   // in ordine di chiave
    }

    [Fact]
    public async Task Ac011_RideWithoutThresholds_OmitsWhatNeedsThemWithMissingThreshold_AndKeepsTheRest()
    {
        var user = Guid.NewGuid();   // nessun profilo
        var data = await StoreAsync(user, Ride(_ => 200.0));
        await using var rig = await ApiRig.StartAsync(db, nats);

        var json = (await rig.GetAsync(user, $"/activities/{data.ActivityId}/metrics")).Json;

        Assert.True(json.IsNull("load"));
        var omitted = json.Items("omitted").ToDictionary(o => o.Str("key")!, o => o.Str("reason")!);
        Assert.Equal("missing-threshold", omitted["tss"]);
        Assert.Equal("missing-threshold", omitted["zones.power"]);
        Assert.Equal("missing-threshold", omitted["vo2max"]);
        Assert.Equal(200, json.Num("normalizedPower"), 6);   // la NP non dipende dall'FTP
        Assert.Equal(3000, json.Prop("energySample").Num("value"), 6);
        Assert.Equal(5, json.Items("records").Count);
    }

    [Fact]
    public async Task Ac010_RideWithoutPower_FallsBackToHeartRate_AndDeclaresTheMethodAndTheMissingPrimary()
    {
        var user = await UserWithFullProfileAsync();
        var data = await StoreAsync(user, Ride(null, _ => 150.0));
        await using var rig = await ApiRig.StartAsync(db, nats);

        var json = (await rig.GetAsync(user, $"/activities/{data.ActivityId}/metrics")).Json;

        Assert.Equal("hr-banister-trimp-male", json.Prop("load").Str("method"));   // il metodo della formula, non il codice abbreviato salvato
        Assert.True(json.Prop("load").Num("tss") > 0);
        Assert.Contains(json.Items("omitted"), o => o.Str("key") == "tss.primary" && o.Str("reason") == "missing-stream");
    }

    [Fact]
    public async Task Ac012_PowerSpikes_AreReportedAsAnomalyCodesWithCountsOnly()
    {
        var user = await UserWithFullProfileAsync();
        var data = await StoreAsync(user, Ride(i => i is >= 100 and < 110 ? 3000.0 : 200.0));
        await using var rig = await ApiRig.StartAsync(db, nats);

        var json = (await rig.GetAsync(user, $"/activities/{data.ActivityId}/metrics")).Json;

        var anomaly = Assert.Single(json.Items("anomalies"));
        Assert.Equal(("power", "out-of-range", 10), (anomaly.Str("stream"), anomaly.Str("kind"), anomaly.Prop("count").GetInt32()));
        Assert.Equal(10, anomaly.Num("affectedSeconds"), 6);
        Assert.Equal(3590.0 / 3600 * 100, json.Prop("load").Num("tss"), 6);
        Assert.DoesNotContain("3000", json.GetProperty("anomalies").GetRawText(), StringComparison.Ordinal);   // nessun valore misurato, solo conteggi e intervalli
    }

    [Fact]
    public async Task ARunAndASwim_ExposePaceZonesAndThePaceOver100m()
    {
        var user = await UserWithFullProfileAsync();
        var swim = await StoreAsync(user, Streams.Activity(NewExternalId(), Sport.Swim, Streams.Build(1801, speed: _ => 1.0), RideStart, distance: 1800, moving: 1800));
        var run = await StoreAsync(user, Streams.Activity(NewExternalId(), Sport.Run, Streams.Build(1801, speed: _ => 4.0), RideStart, distance: 7200, moving: 1800));
        await using var rig = await ApiRig.StartAsync(db, nats);

        var swimJson = (await rig.GetAsync(user, $"/activities/{swim.ActivityId}/metrics")).Json;
        var runJson = (await rig.GetAsync(user, $"/activities/{run.ActivityId}/metrics")).Json;

        // Nuoto a 1 m/s (1800 m in 1800 s): 100 s per 100 m; CSS 1 m/s => TSS = 0,5 h * IF^3 * 100 con IF = 1: 50. Corsa a 4 m/s sulla soglia di 4 m/s: 50.
        Assert.Equal(100, swimJson.Num("pacePer100m"), 6);
        Assert.Equal(50, swimJson.Prop("load").Num("tss"), 6);
        Assert.Equal("pace-swim-stss", swimJson.Prop("load").Str("method"));
        Assert.Equal(50, runJson.Prop("load").Num("tss"), 6);
        Assert.Equal("pace-run-rtss", runJson.Prop("load").Str("method"));
        var runPace = runJson.Items("zones").Single(z => z.Str("metric") == "run_pace");
        Assert.Equal("m/s", runPace.Str("unit"));   // i limiti dei ritmi sono velocita' (la grandezza con cui sono state calcolate le zone)
        Assert.Equal(1800, runPace.Num("totalSeconds"), 6);
        Assert.True(swimJson.Items("records").All(r => r.Str("kind") == "time" && r.Str("unit") == "s"));
    }

    [Fact]
    public async Task AnUnknownIdOrAnotherUsersId_Give404WithTheSameBody_AndALaterUpdateChangesTheResponse()
    {
        var (alice, bob) = (await UserWithFullProfileAsync(), await UserWithFullProfileAsync());
        var bobRide = await StoreAsync(bob, Ride(_ => 200.0));
        await using var rig = await ApiRig.StartAsync(db, nats);

        var foreign = await rig.GetAsync(alice, $"/activities/{bobRide.ActivityId}/metrics");
        var unknown = await rig.GetAsync(alice, $"/activities/{Guid.NewGuid()}/metrics");

        Assert.Equal(404, foreign.Code);
        Assert.Equal("application/problem+json", foreign.ContentType);
        Assert.Equal("activity-not-found", foreign.ProblemCode);
        Assert.Equal(unknown.Stable, foreign.Stable);
        Assert.Equal(unknown.HeaderNames, foreign.HeaderNames);
        Assert.DoesNotContain(bobRide.ActivityId.ToString(), foreign.Body, StringComparison.Ordinal);
        Assert.Equal(200, (await rig.GetAsync(bob, $"/activities/{bobRide.ActivityId}/metrics")).Code);

        // Dopo la cancellazione dell'attivita' le metriche spariscono con lei.
        await Apply.InTransactionAsync(db, new AppliedEvent.Removed(Removed(bob, bobRide.Source, bobRide.ExternalId, T0.AddMinutes(5), bobRide.ActivityId)));
        Assert.Equal(404, (await rig.GetAsync(bob, $"/activities/{bobRide.ActivityId}/metrics")).Code);
    }

    [Fact]
    public async Task AnUpdatedActivity_ShowsTheNewResults_UnderTheSameId()
    {
        var user = await UserWithFullProfileAsync();
        var data = await StoreAsync(user, Ride(_ => 200.0));
        await using var rig = await ApiRig.StartAsync(db, nats);
        Assert.Equal(100, (await rig.GetAsync(user, $"/activities/{data.ActivityId}/metrics")).Json.Prop("load").Num("tss"), 6);

        var changed = data with { Stream = Streams.Build(3601, power: _ => 100.0) };
        await Apply.InTransactionAsync(db, new AppliedEvent.Updated(Updated(user, changed, T0.AddMinutes(5))));

        var json = (await rig.GetAsync(user, $"/activities/{data.ActivityId}/metrics")).Json;
        Assert.Equal(25, json.Prop("load").Num("tss"), 6);   // 100 W con FTP 200: IF 0,5, TSS = 100 * 0,25
        Assert.Equal(100, json.Num("normalizedPower"), 6);
    }

    [Fact]
    public async Task TheResponse_NeverCarriesTheStreamTheProfileOrInternalIds()
    {
        var user = await UserWithFullProfileAsync();
        var data = await StoreAsync(user, Ride(_ => 200.0, _ => 150.0));
        var internalId = await AnalyticsData.ScalarAsync<Guid>(db, "SELECT id FROM analytics.activities WHERE user_id = @u", ("u", user));
        await using var rig = await ApiRig.StartAsync(db, nats);

        var response = await rig.GetAsync(user, $"/activities/{data.ActivityId}/metrics");

        var names = new HashSet<string>(StringComparer.Ordinal);
        void Collect(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    names.Add(property.Name);
                    Collect(property.Value);
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                {
                    Collect(item);
                }
            }
        }

        Collect(response.Json);
        foreach (var forbidden in new[] { "heartRate", "powerWatts", "speedMps", "latitude", "longitude", "altitudeMeters", "timeOffsetSeconds", "weight", "height", "birthDate", "sex", "ftp", "userId", "id" })
        {
            Assert.DoesNotContain(forbidden, names);
        }

        Assert.DoesNotContain(internalId.ToString(), response.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(user.ToString(), response.Body, StringComparison.Ordinal);
    }
}
