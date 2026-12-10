using System.Text.Json;
using Metrica.Analytics.Formulas;
using Metrica.Contracts;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.ApiData;
using static Metrica.Analytics.Tests.SnapshotEvents;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Zone configurabili e costanti di carico (REQ-010, REQ-021; AC-009): zone predefinite dalle soglie in vigore alla data o limiti sostituiti
/// dall'atleta (validati), ripristino dei predefiniti, e <c>PUT /load/settings</c> con interi tra 1 e 365 (0 non diventa il predefinito).
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Api")]
public sealed class ZoneAndLoadApiTests(TimescaleFixture db, NatsFixture nats)
{
    private static JsonElement Metric(JsonElement zones, string metric) =>
        zones.GetProperty("metrics").EnumerateArray().Single(m => m.GetProperty("metric").GetString() == metric);

    /// <summary>Limiti (inferiore, superiore) di ogni zona; <c>null</c> = aperto. Arrotondati per non dipendere dall'ultimo decimale.</summary>
    private static (double?, double?)[] Bands(JsonElement metric) =>
        [.. metric.GetProperty("zones").EnumerateArray().Select(z => (Bound(z, "lowerBound"), Bound(z, "upperBound")))];

    private static double? Bound(JsonElement zone, string name) =>
        zone.GetProperty(name).ValueKind == JsonValueKind.Null ? null : Math.Round(zone.GetProperty(name).GetDouble(), 3);

    [Fact]
    public async Task DefaultZones_AreDerivedFromTheThresholdsInForce_ForEveryMetric_WithPaceInSecondsPerDistance()
    {
        var user = Guid.NewGuid();
        await MetricsData.SetFullProfileAsync(db, user);   // FC 190/50, FTP 200 W, soglia di corsa 4 m/s (250 s/km), CSS 1 m/s (100 s/100 m)
        await using var rig = await ApiRig.StartAsync(db, nats);

        var response = await rig.GetAsync(user, "/zones");

        Assert.Equal(200, response.Code);
        var zones = response.Json;
        Assert.Equal("2026-09-15", zones.GetProperty("on").GetString());
        Assert.Equal(["hr", "power", "run_pace", "swim_pace"], zones.GetProperty("metrics").EnumerateArray().Select(m => m.GetProperty("metric").GetString()));
        foreach (var metric in zones.GetProperty("metrics").EnumerateArray())
        {
            Assert.Equal("default", metric.GetProperty("source").GetString());
            Assert.Equal(JsonValueKind.Null, metric.GetProperty("omittedReason").ValueKind);
        }

        var hr = Metric(zones, "hr");
        Assert.Equal(("bpm", "hr-karvonen-5"), (hr.GetProperty("unit").GetString(), hr.GetProperty("method").GetString()));
        Assert.Equal(["run", "ride", "swim", "other"], hr.GetProperty("sports").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal([(0d, 134d), (134d, 148d), (148d, 162d), (162d, 176d), (176d, (double?)null)], Bands(hr).Select(b => ((double)b.Item1!, b.Item2)));
        Assert.Equal(["Molto leggera", "Leggera", "Moderata", "Intensa", "Massimale"], hr.GetProperty("zones").EnumerateArray().Select(z => z.GetProperty("name").GetString()));
        Assert.Equal([1, 2, 3, 4, 5], hr.GetProperty("zones").EnumerateArray().Select(z => z.GetProperty("number").GetInt32()));

        var power = Metric(zones, "power");
        Assert.Equal(("W", "power-coggan-7"), (power.GetProperty("unit").GetString(), power.GetProperty("method").GetString()));
        Assert.Equal(["ride"], power.GetProperty("sports").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal([110d, 150d, 180d, 210d, 240d, 300d], Bands(power).Select(b => b.Item2).Where(u => u is not null).Select(u => u!.Value));
        Assert.Equal(7, power.GetProperty("zones").GetArrayLength());

        // Ritmi: secondi per km (corsa) e per 100 m (nuoto); la zona piu' lenta e la piu' veloce restano aperte.
        var run = Metric(zones, "run_pace");
        Assert.Equal(("s/km", "run-pace-friel-5"), (run.GetProperty("unit").GetString(), run.GetProperty("method").GetString()));
        Assert.Equal(
            [((double?)null, (double?)322.5), (322.5, 285), (285, 265), (265, 247.5), (247.5, null)],
            Bands(run));
        var swim = Metric(zones, "swim_pace");
        Assert.Equal(("s/100m", "swim-pace-css-5"), (swim.GetProperty("unit").GetString(), swim.GetProperty("method").GetString()));
        Assert.Equal(
            [((double?)null, (double?)129), (129, 114), (114, 106), (106, 99), (99, null)],
            Bands(swim));
        Assert.Equal(["swim"], swim.GetProperty("sports").EnumerateArray().Select(s => s.GetString()));
    }

    [Fact]
    public async Task ZonesWithoutTheThreshold_AreOmittedWithTheReasonCode_NeverEstimated()
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats);
        await rig.SeedValueAsync(user, "hr_max", "2026-01-01", 190);   // manca la FC a riposo

        var zones = (await rig.GetAsync(user, "/zones")).Json;

        foreach (var name in new[] { "hr", "power", "run_pace", "swim_pace" })
        {
            var metric = Metric(zones, name);
            Assert.Equal("missing-threshold", metric.GetProperty("omittedReason").GetString());
            Assert.Equal(JsonValueKind.Null, metric.GetProperty("zones").ValueKind);
            Assert.Equal("default", metric.GetProperty("source").GetString());
        }
    }

    [Fact]
    public async Task CustomLimits_ReplaceTheDefaults_AtEveryDate_AndKeepTheZoneNames()
    {
        var user = Guid.NewGuid();
        await MetricsData.SetFullProfileAsync(db, user);
        await using var rig = await ApiRig.StartAsync(db, nats);

        var put = await rig.SendAsync(user, HttpMethod.Put, "/zones/hr", new { limits = new[] { 120, 140, 160, 175.5 } });

        Assert.Equal(200, put.Code);
        Assert.Equal("custom", put.Json.GetProperty("source").GetString());
        Assert.Equal("hr", put.Json.GetProperty("metric").GetString());
        foreach (var path in new[] { "/zones", "/zones?on=2020-01-01", "/zones?on=2026-03-15" })
        {
            var hr = Metric((await rig.GetAsync(user, path)).Json, "hr");
            Assert.Equal(("custom", "custom"), (hr.GetProperty("source").GetString(), hr.GetProperty("method").GetString()));
            Assert.Equal([(0d, 120d), (120d, 140d), (140d, 160d), (160d, 175.5), (175.5, (double?)null)], Bands(hr).Select(b => ((double)b.Item1!, b.Item2)));
            Assert.Equal("Molto leggera", hr.GetProperty("zones")[0].GetProperty("name").GetString());
        }

        // Le altre metriche restano predefinite.
        Assert.Equal("default", Metric((await rig.GetAsync(user, "/zones")).Json, "power").GetProperty("source").GetString());
    }

    [Fact]
    public async Task CustomLimits_WorkWithoutAnyThreshold_AndPaceLimitsAreInSecondsPerDistance()
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats);

        Assert.Equal(200, (await rig.SendAsync(user, HttpMethod.Put, "/zones/run_pace", new { limits = new[] { 330, 290, 270, 250 } })).Code);

        var run = Metric((await rig.GetAsync(user, "/zones")).Json, "run_pace");
        Assert.Equal(JsonValueKind.Null, run.GetProperty("omittedReason").ValueKind);
        Assert.Equal(
            [((double?)null, (double?)330), (330, 290), (290, 270), (270, 250), (250, null)],
            Bands(run));
        Assert.Equal(new[] { 330d, 290d, 270d, 250d }.AsEnumerable(), (await ZoneOverrideAsync(db, user, "run_pace"))!);
    }

    [Fact]
    public async Task CustomLimitsOfOneUser_AreNotSeenByAnother()
    {
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        await using var rig = await ApiRig.StartAsync(db, nats);
        await rig.SendAsync(alice, HttpMethod.Put, "/zones/power", new { limits = new[] { 100, 150, 180, 210, 240, 300 } });

        var bobPower = Metric((await rig.GetAsync(bob, "/zones")).Json, "power");

        Assert.Equal("default", bobPower.GetProperty("source").GetString());
        Assert.Null(await ZoneOverrideAsync(db, bob, "power"));
    }

    [Fact]
    public async Task ResetToDefaults_RemovesTheCustomLimits()
    {
        var user = Guid.NewGuid();
        await MetricsData.SetFullProfileAsync(db, user);
        await using var rig = await ApiRig.StartAsync(db, nats);
        await rig.SendAsync(user, HttpMethod.Put, "/zones/hr", new { limits = new[] { 120, 140, 160, 175 } });

        var reset = await rig.DeleteAsync(user, "/zones/hr");

        Assert.Equal(204, reset.Code);
        var hr = Metric((await rig.GetAsync(user, "/zones")).Json, "hr");
        Assert.Equal("default", hr.GetProperty("source").GetString());
        Assert.Equal(134d, Bands(hr)[1].Item1);
    }

    public static TheoryData<string, string, string> RejectedLimits => new()
    {
        // metrica, corpo, errore atteso
        { "hr", """{"limits":[150,140,160,170]}""", "limits=not-monotonic" },
        { "hr", """{"limits":[140,140,160,170]}""", "limits=not-monotonic" },
        { "hr", """{"limits":[130,150,160]}""", "limits=invalid-count" },
        { "hr", """{"limits":[130,150,160,170,180]}""", "limits=invalid-count" },
        { "hr", """{"limits":[]}""", "limits=invalid-count" },
        { "hr", """{"limits":[20,150,160,170]}""", "limits=out-of-range" },
        { "hr", """{"limits":[130,150,160,251]}""", "limits=out-of-range" },
        { "hr", """{"limits":[130,150,160,1e999]}""", "limits=not-finite" },
        { "hr", """{"limits":[130,150,"160",170]}""", "limits=invalid-type" },
        { "hr", """{"limits":[130,150,null,170]}""", "limits=invalid-type" },
        { "hr", """{"limits":"130,150,160,170"}""", "limits=invalid-type" },
        { "hr", """{"limits":null}""", "limits=required" },
        { "hr", "{}", "limits=required" },
        { "hr", """{"limits":[130,150,160,170],"extra":1}""", "body=unknown-field" },
        { "power", """{"limits":[100,150,180,210,240]}""", "limits=invalid-count" },
        { "power", """{"limits":[0,150,180,210,240,300]}""", "limits=out-of-range" },
        { "power", """{"limits":[100,150,180,210,240,2501]}""", "limits=out-of-range" },
        // Il ritmo e' in secondi per distanza: la zona piu' lenta (valore piu' alto) viene prima, quindi i limiti DEVONO decrescere.
        { "run_pace", """{"limits":[250,270,290,330]}""", "limits=not-monotonic" },
        { "run_pace", """{"limits":[330,290,270,50]}""", "limits=out-of-range" },
        { "run_pace", """{"limits":[2000,290,270,250]}""", "limits=out-of-range" },
        { "swim_pace", """{"limits":[100,110,120,140]}""", "limits=not-monotonic" },
        { "swim_pace", """{"limits":[140,120,110,20]}""", "limits=out-of-range" },
        { "pace", """{"limits":[1,2,3,4]}""", "metric=unknown-metric" },
        { "HR", """{"limits":[130,150,160,170]}""", "metric=unknown-metric" },
    };

    [Theory]
    [MemberData(nameof(RejectedLimits))]
    public async Task Ac009_InvalidLimits_AreRejectedWithAFieldCode_AndNothingChanges(string metric, string body, string expected)
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats);

        var response = await rig.SendAsync(user, HttpMethod.Put, $"/zones/{metric}", raw: body);

        Assert.Equal(400, response.Code);
        Assert.Equal("application/problem+json", response.ContentType);
        Assert.Equal("validation-failed", response.ProblemCode);
        Assert.Contains(expected, response.FieldErrors);
        Assert.Equal(0, await CountAsync(db, "zone_overrides", user));
        Assert.Equal(0, await CountAsync(db, "recompute_jobs", user));
    }

    [Fact]
    public async Task Ac009_TheMetricUsedByTheCalculation_FollowsTheStoredLimits_InTheUnitsOfTheCalculator()
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats);
        await rig.SendAsync(user, HttpMethod.Put, "/zones/hr", new { limits = new[] { 120, 140, 160, 175 } });
        await rig.SendAsync(user, HttpMethod.Put, "/zones/run_pace", new { limits = new[] { 330, 290, 270, 250 } });
        var externalId = $"ext-{Guid.NewGuid():N}";
        var run = Streams.Activity(
            externalId, Sport.Run, Streams.Build(600, heartRate: _ => 150, speed: _ => 3.5), new DateTimeOffset(2026, 3, 1, 8, 0, 0, TimeSpan.Zero), distance: 2100, moving: 600);

        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(user, run, T0.AddSeconds(1))));

        var metrics = Assert.IsType<MetricsRow>(await MetricsData.MetricsAsync(db, user, "file", externalId));
        Assert.Equal("custom", metrics.ZoneMethodOf("hr"));
        Assert.Equal(new[] { 120d, 140d, 160d, 175d }.AsEnumerable(), metrics.ZoneLimitsOf("hr")!);
        Assert.Equal("custom", metrics.ZoneMethodOf("run_pace"));
        // Il calcolo converte i secondi al km in velocita' (m/s) in ordine crescente.
        Assert.Equal([1000d / 330, 1000d / 290, 1000d / 270, 1000d / 250], metrics.ZoneLimitsOf("run_pace")!.Select(v => v), new ApproximateComparer());
    }

    private sealed class ApproximateComparer : IEqualityComparer<double>
    {
        public bool Equals(double x, double y) => Math.Abs(x - y) < 1e-9;

        public int GetHashCode(double obj) => 0;
    }

    [Fact]
    public async Task LoadSettings_DefaultToFortyTwoAndSeven_AndAreStoredPerUser()
    {
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        await using var rig = await ApiRig.StartAsync(db, nats);

        var initial = (await rig.GetAsync(alice, "/load/settings")).Json;
        var put = await rig.SendAsync(alice, HttpMethod.Put, "/load/settings", new { ctlDays = 50, atlDays = 10 });
        var aliceAfter = (await rig.GetAsync(alice, "/load/settings")).Json;
        var bobAfter = (await rig.GetAsync(bob, "/load/settings")).Json;
        var idempotent = await rig.SendAsync(alice, HttpMethod.Put, "/load/settings", new { ctlDays = 50, atlDays = 10 });

        Assert.Equal((Fitness.DefaultCtlDays, Fitness.DefaultAtlDays), (initial.GetProperty("ctlDays").GetInt32(), initial.GetProperty("atlDays").GetInt32()));
        Assert.Equal(200, put.Code);
        Assert.Equal((50, 10), (put.Json.GetProperty("ctlDays").GetInt32(), put.Json.GetProperty("atlDays").GetInt32()));
        Assert.Equal((50, 10), (aliceAfter.GetProperty("ctlDays").GetInt32(), aliceAfter.GetProperty("atlDays").GetInt32()));
        Assert.Equal((42, 7), (bobAfter.GetProperty("ctlDays").GetInt32(), bobAfter.GetProperty("atlDays").GetInt32()));
        Assert.Equal(200, idempotent.Code);
        Assert.Equal(1, await CountAsync(db, "load_settings", alice));
        Assert.Equal(0, await CountAsync(db, "load_settings", bob));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(365, 365)]
    [InlineData(42, 7)]
    public async Task LoadSettings_AcceptTheDocumentedBounds(int ctl, int atl)
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats);

        var put = await rig.SendAsync(user, HttpMethod.Put, "/load/settings", new { ctlDays = ctl, atlDays = atl });

        Assert.Equal(200, put.Code);
        var row = (await rig.GetAsync(user, "/load/settings")).Json;
        Assert.Equal((ctl, atl), (row.GetProperty("ctlDays").GetInt32(), row.GetProperty("atlDays").GetInt32()));
    }

    [Theory]
    [InlineData("""{"ctlDays":0,"atlDays":7}""", "ctlDays=out-of-range")]
    [InlineData("""{"ctlDays":42,"atlDays":0}""", "atlDays=out-of-range")]
    [InlineData("""{"ctlDays":366,"atlDays":7}""", "ctlDays=out-of-range")]
    [InlineData("""{"ctlDays":42,"atlDays":366}""", "atlDays=out-of-range")]
    [InlineData("""{"ctlDays":-1,"atlDays":7}""", "ctlDays=out-of-range")]
    [InlineData("""{"ctlDays":42.5,"atlDays":7}""", "ctlDays=invalid-type")]
    [InlineData("""{"ctlDays":"42","atlDays":7}""", "ctlDays=invalid-type")]
    [InlineData("""{"ctlDays":42,"atlDays":null}""", "atlDays=required")]
    [InlineData("""{"ctlDays":42}""", "atlDays=required")]
    [InlineData("""{"ctlDays":1e999,"atlDays":7}""", "ctlDays=not-finite")]
    [InlineData("""{"ctlDays":42,"atlDays":7,"userId":"x"}""", "body=unknown-field")]
    public async Task LoadSettings_OutOfBoundsOrMalformed_AreRejected_AndZeroIsNeverStoredAsTheDefault(string body, string expected)
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats);

        var response = await rig.SendAsync(user, HttpMethod.Put, "/load/settings", raw: body);

        Assert.Equal(400, response.Code);
        Assert.Equal("validation-failed", response.ProblemCode);
        Assert.Contains(expected, response.FieldErrors);
        Assert.Equal(0, await CountAsync(db, "load_settings", user));
        Assert.Equal(0, await CountAsync(db, "recompute_jobs", user));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    public async Task LoadSettingsAndZones_WithABodyThatIsNotJson_AreRejected(string raw)
    {
        await using var rig = await ApiRig.StartAsync(db, nats);

        foreach (var path in new[] { "/load/settings", "/zones/hr" })
        {
            var response = await rig.SendAsync(Guid.NewGuid(), HttpMethod.Put, path, raw: raw);
            Assert.Equal(400, response.Code);
            Assert.Equal("invalid-body", response.ProblemCode);
        }
    }
}
