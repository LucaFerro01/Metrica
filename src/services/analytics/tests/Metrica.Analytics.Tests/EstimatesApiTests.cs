using System.Text.Json;
using Metrica.Analytics.Formulas;
using Metrica.Contracts;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.ReadJson;
using static Metrica.Analytics.Tests.SnapshotEvents;

namespace Metrica.Analytics.Tests;

/// <summary>
/// <c>GET /estimates</c> (REQ-018; AC-017; DEC-011, DEC-016): stima di VO2max (andamento), di FTP e TDEE giornaliero, ciascuna con valore,
/// metodo, dati usati, confidenza, limiti, versione e indicativita', oppure assente con il motivo. Il profilo non compare mai nella
/// risposta (solo le stime). Valori attesi calcolati a mano (nei commenti il passaggio).
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Api")]
public sealed class EstimatesApiTests(TimescaleFixture db, NatsFixture nats)
{
    private static string NewExternalId() => $"ext-{Guid.NewGuid():N}";

    private static ActivitySnapshot Ride(double watts, DateTimeOffset start) =>
        Streams.Activity(NewExternalId(), Sport.Ride, Streams.Build(1301, power: _ => watts), start, distance: 20_000, moving: 1300);

    private async Task StoreAsync(Guid user, ActivitySnapshot data, int second = 1) =>
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(user, data, T0.AddSeconds(second))));

    /// <summary>Profilo completo (70 kg, 175 cm, nato il 1 gennaio 1990, maschio, FTP 200 W) e tre uscite con 1300 s a potenza costante: 250 W il 20 agosto, 240 W il 1 settembre, 235 W il 10.</summary>
    private async Task<(Guid User, ActivitySnapshot[] Rides)> UserWithThreeRidesAsync()
    {
        var user = Guid.NewGuid();
        await MetricsData.SetFullProfileAsync(db, user);
        var rides = new[]
        {
            Ride(250, new DateTimeOffset(2026, 8, 20, 8, 0, 0, TimeSpan.Zero)),
            Ride(240, new DateTimeOffset(2026, 9, 1, 8, 0, 0, TimeSpan.Zero)),
            Ride(235, new DateTimeOffset(2026, 9, 10, 8, 0, 0, TimeSpan.Zero)),
        };
        for (var i = 0; i < rides.Length; i++)
        {
            await StoreAsync(user, rides[i], i + 1);
        }

        return (user, rides);
    }

    private static double Vo2(double watts) => 10.8 * watts / 70 + 7;

    [Fact]
    public async Task Ac017_FullProfileAndEnoughData_EveryEstimateHasValueMethodDataConfidenceLimitsAndTheIndicativeFlag()
    {
        var (user, rides) = await UserWithThreeRidesAsync();
        await using var rig = await ApiRig.StartAsync(db, nats);

        var response = await rig.GetAsync(user, "/estimates");

        Assert.Equal(200, response.Code);
        var json = response.Json;
        Assert.Equal(("2026-08-17", "2026-09-15"), (json.Str("from"), json.Str("to")));   // predefinito: gli ultimi 30 giorni, oggi compreso
        Assert.Equal(AlgorithmInfo.Version, json.Prop("algorithmVersion").GetInt32());
        Assert.False(json.Prop("recomputing").GetBoolean());

        // FTP = 95% del migliore a 20 minuti (250 W) = 237,5 W; 3 sforzi, tutti entro il 90% del migliore, il migliore di 26 giorni prima: confidenza alta.
        var ftp = json.Prop("ftp");
        Assert.Equal(("ftp-95pct-20min", "W", true), (ftp.Str("method"), ftp.Str("unit"), ftp.Prop("indicative").GetBoolean()));
        Assert.True(ftp.IsNull("omittedReason"));
        Assert.Equal(237.5, ftp.Num("watts"), 6);
        Assert.Equal(250, ftp.Num("best20MinWatts"), 6);
        Assert.Equal(rides[0].ActivityId, ftp.Prop("sourceActivityId").GetGuid());
        Assert.Equal("2026-08-20", ftp.Str("sourceDay"));
        Assert.Equal((3, 3, "high"), (ftp.Prop("effortCount").GetInt32(), ftp.Prop("nearBestCount").GetInt32(), ftp.Str("confidence")));
        Assert.Equal(["window=20min", "window-days=90", "efforts=3", "near-best=3", "best-age-days=26"], ftp.Items("dataUsed").Select(v => v.GetString()));
        Assert.Equal(["indicative", "20min-may-not-be-maximal", "no-lab-test"], ftp.Items("limits").Select(v => v.GetString()));
        Assert.Equal(AlgorithmInfo.Version, ftp.Prop("algorithmVersion").GetInt32());

        // VO2max in bici: 10,8 * W / 70 + 7 per ogni uscita; media mobile a 28 giorni dei campioni dello stesso metodo: 1, 2 e 3 campioni.
        var vo2 = json.Prop("vo2max");
        Assert.Equal(("vo2max-trend-sma-28d", "ml/kg/min", true), (vo2.Str("method"), vo2.Str("unit"), vo2.Prop("indicative").GetBoolean()));
        Assert.True(vo2.IsNull("omittedReason"));
        var points = vo2.Items("points");
        Assert.Equal(["2026-08-20", "2026-09-01", "2026-09-10"], points.Select(p => p.Str("day")));
        Assert.Equal([Vo2(250), Vo2(240), Vo2(235)], points.Select(p => p.Num("value")).ToArray(), new ToleranceComparer());
        Assert.Equal([Vo2(250), (Vo2(250) + Vo2(240)) / 2, (Vo2(250) + Vo2(240) + Vo2(235)) / 3], points.Select(p => p.Num("smoothed")).ToArray(), new ToleranceComparer());
        Assert.Equal([1, 2, 3], points.Select(p => p.Prop("windowCount").GetInt32()));
        Assert.All(points, p => Assert.Equal("vo2max-acsm-cycling-5min", p.Str("method")));
        Assert.Equal((Vo2(250) + Vo2(240) + Vo2(235)) / 3, vo2.Num("latest"), 6);
        Assert.Equal("medium", vo2.Str("confidence"));
        Assert.Contains("samples=3", vo2.Items("dataUsed").Select(v => v.GetString()));
        Assert.Contains("indicative", vo2.Items("limits").Select(v => v.GetString()));
        Assert.Contains("no-lab-test", vo2.Items("limits").Select(v => v.GetString()));

        // TDEE = metabolismo basale (Mifflin-St Jeor: 10 * 70 + 6,25 * 175 - 5 * 36 + 5 = 1618,75 kcal = 6772,925 kJ) + energia netta (250... 235 W * 1300 s / 0,24).
        var tdee = json.Prop("tdee");
        Assert.Equal(("tdee-mifflin-plus-activities", "kJ", true), (tdee.Str("method"), tdee.Str("unit"), tdee.Prop("indicative").GetBoolean()));
        Assert.True(tdee.IsNull("omittedReason"));
        Assert.Equal(0, tdee.Prop("omittedDays").GetInt32());
        var days = tdee.Items("days");
        Assert.Equal(30, days.Count);
        Assert.Equal(("2026-08-17", "2026-09-15"), (days[0].Str("day"), days[^1].Str("day")));
        var basal = 1618.75 * 4.184;
        var rideDay = days.Single(d => d.Str("day") == "2026-09-10");
        Assert.Equal(basal + 235.0 * 1300 / 1000 / 0.24, rideDay.Num("totalKj"), 6);
        Assert.Equal(basal, rideDay.Num("basalKj"), 6);
        Assert.Equal(235.0 * 1300 / 1000 / 0.24, rideDay.Num("activityKj"), 6);
        Assert.Equal("medium", rideDay.Str("confidence"));
        Assert.Equal(["bmr=mifflin-st-jeor", "activities=1"], rideDay.Items("dataUsed").Select(v => v.GetString()));
        Assert.Equal(["indicative", "mifflin-population-average", "efficiency-assumed", "net-energy-approximation"], rideDay.Items("limits").Select(v => v.GetString()));
        var restDay = days.Single(d => d.Str("day") == "2026-09-11");
        Assert.Equal((basal, basal, 0d), (restDay.Num("totalKj"), restDay.Num("basalKj"), restDay.Num("activityKj")));
        Assert.Equal(["bmr=mifflin-st-jeor", "activities=0"], restDay.Items("dataUsed").Select(v => v.GetString()));
        Assert.Equal(AlgorithmInfo.Version, tdee.Prop("algorithmVersion").GetInt32());
    }

    [Fact]
    public async Task TheVo2maxTrend_UsesTheSamplesBeforeFromForTheSmoothing_ButReturnsOnlyThePointsInTheRange()
    {
        var (user, _) = await UserWithThreeRidesAsync();
        await using var rig = await ApiRig.StartAsync(db, nats);

        var json = (await rig.GetAsync(user, "/estimates?from=2026-09-05&to=2026-09-15")).Json;

        var vo2 = json.Prop("vo2max");
        var point = Assert.Single(vo2.Items("points"));
        Assert.Equal("2026-09-10", point.Str("day"));
        Assert.Equal((Vo2(250) + Vo2(240) + Vo2(235)) / 3, point.Num("smoothed"), 6);   // stessa media del calcolo su tutto lo storico
        Assert.Equal(3, point.Prop("windowCount").GetInt32());
        Assert.Equal(11, json.Prop("tdee").Items("days").Count);
    }

    [Fact]
    public async Task WithoutEnoughData_VO2maxAndFtpAreAbsentWithTheReason_WhileTheBasalMetabolismStillExists()
    {
        var user = Guid.NewGuid();
        await MetricsData.SetFullProfileAsync(db, user);
        await using var rig = await ApiRig.StartAsync(db, nats);

        var json = (await rig.GetAsync(user, "/estimates")).Json;

        var vo2 = json.Prop("vo2max");
        Assert.Equal("insufficient-data", vo2.Str("omittedReason"));
        Assert.True(vo2.IsNull("latest"));
        Assert.True(vo2.IsNull("confidence"));
        Assert.Empty(vo2.Items("points"));
        Assert.Equal("vo2max-trend-sma-28d", vo2.Str("method"));
        Assert.True(vo2.Prop("indicative").GetBoolean());
        var ftp = json.Prop("ftp");
        Assert.Equal("insufficient-data", ftp.Str("omittedReason"));
        Assert.True(ftp.IsNull("watts"));
        Assert.True(ftp.IsNull("sourceActivityId"));
        Assert.True(ftp.IsNull("confidence"));
        Assert.Equal("ftp-95pct-20min", ftp.Str("method"));
        var days = json.Prop("tdee").Items("days");
        Assert.Equal(30, days.Count);
        Assert.All(days, d => Assert.Equal(1618.75 * 4.184, d.Num("totalKj"), 6));
    }

    [Fact]
    public async Task WithoutAProfile_TheTdeeIsAbsentWithMissingThreshold_AndNothingIsAssumed()
    {
        var user = Guid.NewGuid();
        await StoreAsync(user, Ride(250, new DateTimeOffset(2026, 9, 1, 8, 0, 0, TimeSpan.Zero)));
        await using var rig = await ApiRig.StartAsync(db, nats);

        var json = (await rig.GetAsync(user, "/estimates")).Json;

        var tdee = json.Prop("tdee");
        Assert.Equal("missing-threshold", tdee.Str("omittedReason"));
        Assert.Empty(tdee.Items("days"));
        Assert.Equal(30, tdee.Prop("omittedDays").GetInt32());
        Assert.Equal("insufficient-data", json.Prop("vo2max").Str("omittedReason"));   // senza peso il campione di VO2max non c'e'
        Assert.Equal(237.5, json.Prop("ftp").Num("watts"), 6);                        // la FTP stimata non richiede il profilo
    }

    [Fact]
    public async Task TheFtpUsesOnlyTheNinetyDaysBeforeTo_AndToIsTheReferenceDay()
    {
        var user = Guid.NewGuid();
        var old = Ride(260, new DateTimeOffset(2026, 5, 1, 8, 0, 0, TimeSpan.Zero));
        await StoreAsync(user, old);
        await using var rig = await ApiRig.StartAsync(db, nats);

        // Al 15 settembre il 1 maggio e' a 137 giorni: fuori finestra. Il 10 maggio (9 giorni dopo) e' dentro.
        var today = (await rig.GetAsync(user, "/estimates")).Json.Prop("ftp");
        var then = (await rig.GetAsync(user, "/estimates?to=2026-05-10")).Json;

        Assert.Equal("insufficient-data", today.Str("omittedReason"));
        Assert.Equal(247, then.Prop("ftp").Num("watts"), 6);   // 95% di 260 W
        Assert.Equal(("2026-04-11", "2026-05-10"), (then.Str("from"), then.Str("to")));   // `from` predefinito: 29 giorni prima di `to`
        Assert.Equal(old.ActivityId, then.Prop("ftp").Prop("sourceActivityId").GetGuid());
    }

    [Fact]
    public async Task AnActivityThatUsesTheHeartRateEquation_LowersTheDayConfidence()
    {
        var user = Guid.NewGuid();
        await MetricsData.SetFullProfileAsync(db, user);
        var hrOnly = Streams.Activity(NewExternalId(), Sport.Ride, Streams.Build(1801, heartRate: _ => 150.0), new DateTimeOffset(2026, 9, 10, 8, 0, 0, TimeSpan.Zero), moving: 1800);
        await StoreAsync(user, hrOnly);
        await using var rig = await ApiRig.StartAsync(db, nats);

        var days = (await rig.GetAsync(user, "/estimates")).Json.Prop("tdee").Items("days");

        var day = days.Single(d => d.Str("day") == "2026-09-10");
        Assert.Equal("low", day.Str("confidence"));
        Assert.True(day.Num("activityKj") > 0);
        Assert.Contains("keytel-wide-error", day.Items("limits").Select(v => v.GetString()));
    }

    [Fact]
    public async Task EstimatesOfOneUser_NeverUseTheDataOfAnother()
    {
        var (alice, _) = await UserWithThreeRidesAsync();
        var bob = Guid.NewGuid();
        await MetricsData.SetFullProfileAsync(db, bob);
        await using var rig = await ApiRig.StartAsync(db, nats);

        var json = (await rig.GetAsync(bob, "/estimates")).Json;

        Assert.Equal("insufficient-data", json.Prop("ftp").Str("omittedReason"));
        Assert.Equal("insufficient-data", json.Prop("vo2max").Str("omittedReason"));
        Assert.True((await rig.GetAsync(alice, "/estimates")).Json.Prop("ftp").Num("watts") > 0);
    }

    [Fact]
    public async Task TheResponse_NeverCarriesTheProfile()
    {
        var (user, _) = await UserWithThreeRidesAsync();
        await using var rig = await ApiRig.StartAsync(db, nats);

        var body = (await rig.GetAsync(user, "/estimates")).Body;

        foreach (var forbidden in new[] { "\"weight", "\"height", "\"birth", "\"sex", "\"age", "\"hrMax", "\"hrRest", "1990-01-01", "male", user.ToString() })
        {
            Assert.DoesNotContain(forbidden, body, StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed class ToleranceComparer : IEqualityComparer<double>
    {
        public bool Equals(double x, double y) => Math.Abs(x - y) < 1e-6;

        public int GetHashCode(double obj) => 0;
    }
}
