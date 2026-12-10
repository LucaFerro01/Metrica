using System.Text.Json;
using Metrica.Analytics.Formulas;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.ReadJson;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Casi limite delle API di lettura: riepiloghi a cavallo d'anno, date agli estremi del calendario, attivita' senza risultati, profilo che
/// cambia nel tempo per il TDEE e il limite della finestra di lead-in del VO2max.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Api")]
public sealed class ReadEdgeCaseTests(TimescaleFixture db, NatsFixture nats)
{
    private static readonly DateTimeOffset Now = new(2027, 2, 1, 12, 0, 0, TimeSpan.Zero);

    private static (double, double, double, double, int) Totals(JsonElement t) =>
        (t.Num("distanceMeters"), t.Num("movingSeconds"), t.Num("elevationGainMeters"), t.Num("tss"), t.Prop("activityCount").GetInt32());

    [Fact]
    public async Task SummariesAcrossTheNewYear_SplitTheMonthsButKeepTheWeekTogether()
    {
        var user = Guid.NewGuid();
        // Giovedi' 31 dicembre 2026 alle 23:59:59 UTC e venerdi' 1 gennaio 2027 alle 00:00:00 UTC: giorni UTC diversi.
        await ReadSeed.ActivityAsync(db, user, "2026-12-31T23:59:59Z", "ride", 50, distance: 10_000, moving: 1000, elevation: 100);
        await ReadSeed.ActivityAsync(db, user, "2027-01-01T00:00:00Z", "run", 30, distance: 5_000, moving: 1500, elevation: 20);
        await using var rig = await ApiRig.StartAsync(db, nats, Now);

        var week = (await rig.GetAsync(user, "/summaries?period=week&from=2026-12-31&to=2027-01-01")).Json;
        var month = (await rig.GetAsync(user, "/summaries?period=month&from=2026-12-31&to=2027-01-01")).Json;

        var one = Assert.Single(week.Items("periods"));
        Assert.Equal(("2026-12-28", "2027-01-03"), (one.Str("start"), one.Str("end")));   // lunedi' - domenica, a cavallo d'anno
        Assert.Equal((15_000d, 2500d, 120d, 80d, 2), Totals(one.Prop("total")));
        var months = month.Items("periods");
        Assert.Equal([("2026-12-01", "2026-12-31"), ("2027-01-01", "2027-01-31")], months.Select(p => (p.Str("start")!, p.Str("end")!)));
        Assert.Equal((10_000d, 1000d, 100d, 50d, 1), Totals(months[0].Prop("total")));
        Assert.Equal((5_000d, 1500d, 20d, 30d, 1), Totals(months[1].Prop("total")));
        Assert.Equal((15_000d, 2500d, 120d, 80d, 2), Totals(month.Prop("total")));
    }

    [Fact]
    public async Task TheFirstAndTheLastPeriod_CanExceedTheRangeButCountOnlyTheActivitiesInIt()
    {
        var user = Guid.NewGuid();
        await ReadSeed.ActivityAsync(db, user, "2026-12-29T08:00:00Z", "ride", 40, distance: 1000, moving: 100);   // stessa settimana, fuori dall'intervallo
        await ReadSeed.ActivityAsync(db, user, "2026-12-31T08:00:00Z", "ride", 60, distance: 2000, moving: 200);
        await using var rig = await ApiRig.StartAsync(db, nats, Now);

        var one = Assert.Single((await rig.GetAsync(user, "/summaries?period=week&from=2026-12-31&to=2026-12-31")).Json.Items("periods"));

        Assert.Equal(("2026-12-28", "2027-01-03"), (one.Str("start"), one.Str("end")));
        Assert.Equal((2000d, 200d, 0d, 60d, 1), Totals(one.Prop("total")));
    }

    [Fact]
    public async Task TheExtremeDatesOfTheCalendar_AreRejectedOrHandledWithoutErrors()
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats, Now);
        const string Min = "0001-01-01";
        const string Max = "9999-12-31";

        var rejected = new[]
        {
            await rig.GetAsync(user, $"/load?from={Max}&to={Max}"),
            await rig.GetAsync(user, $"/load?from={Min}&to={Max}"),
            await rig.GetAsync(user, $"/summaries?period=month&from={Max}&to={Max}"),
            await rig.GetAsync(user, $"/summaries?period=week&from={Min}&to={Max}"),
            await rig.GetAsync(user, $"/estimates?from={Max}&to={Max}"),
            await rig.GetAsync(user, $"/compare?aFrom={Max}&aTo={Max}&bFrom=2027-01-01&bTo=2027-01-02"),
        };
        var accepted = new[]
        {
            await rig.GetAsync(user, $"/load?from={Min}&to={Min}"),
            await rig.GetAsync(user, $"/summaries?period=week&from={Min}&to=0001-01-10"),
            await rig.GetAsync(user, $"/summaries?period=month&from={Min}&to={Min}"),
            await rig.GetAsync(user, $"/estimates?from={Min}&to=0001-01-02"),
            await rig.GetAsync(user, $"/compare?aFrom={Min}&aTo={Min}&bFrom={Min}&bTo=0001-01-02"),
        };

        Assert.All(rejected, r => Assert.Equal(400, r.Code));
        Assert.All(rejected, r => Assert.Contains(r.ProblemCode, new[] { "invalid-range", "range-too-large" }));
        Assert.All(accepted, r => Assert.True(r.Code == 200, $"{r.Code} {r.Body}"));
    }

    [Fact]
    public async Task AnActivityWithoutResults_IsAnIdenticalNotFoundToAnUnknownOne()
    {
        var user = Guid.NewGuid();
        var withoutMetrics = await ReadSeed.ActivityAsync(db, user, "2026-08-01T08:00:00Z", "ride", null, withMetrics: false);
        await using var rig = await ApiRig.StartAsync(db, nats, Now);

        var pending = await rig.GetAsync(user, $"/activities/{withoutMetrics}/metrics");
        var unknown = await rig.GetAsync(user, $"/activities/{Guid.NewGuid()}/metrics");

        Assert.Equal((404, "activity-not-found"), (pending.Code, pending.ProblemCode));
        Assert.Equal((pending.Code, pending.ProblemCode, pending.ContentType), (unknown.Code, unknown.ProblemCode, unknown.ContentType));
        Assert.Equal(pending.Json.Prop("detail").GetString(), unknown.Json.Prop("detail").GetString());
        Assert.Equal(pending.Json.Prop("title").GetString(), unknown.Json.Prop("title").GetString());
    }

    [Fact]
    public async Task TheDailyEnergy_UsesTheProfileInForceEachDay_AndTheAgeAtThatDate()
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats, Now);
        await rig.SeedValueAsync(user, "height", "2026-01-01", 175.0);
        await rig.SeedValueAsync(user, "sex", "2026-01-01", "male");
        await rig.SeedValueAsync(user, "birth_date", "2026-01-01", "1990-09-12");   // 36 anni dal 12 settembre 2026
        await rig.SeedValueAsync(user, "weight", "2026-01-01", 70.0);
        await rig.SeedValueAsync(user, "weight", "2026-09-10", 80.0);

        var days = (await rig.GetAsync(user, "/estimates?from=2026-09-09&to=2026-09-12")).Json.Prop("tdee").Items("days");

        // Mifflin-St Jeor: 10 * peso + 6,25 * 175 - 5 * eta' + 5 (kcal), in kJ * 4,184.
        static double Basal(double weight, int age) => (10 * weight + 6.25 * 175 - 5 * age + 5) * 4.184;
        Assert.Equal(["2026-09-09", "2026-09-10", "2026-09-11", "2026-09-12"], days.Select(d => d.Str("day")));
        var expected = new[] { Basal(70, 35), Basal(80, 35), Basal(80, 35), Basal(80, 36) };
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i], days[i].Num("basalKj"), 6);
        }
    }

    [Fact]
    public async Task TheVo2maxLeadIn_ReachesTwentySevenDaysBeforeFrom_NotTwentyEight()
    {
        var user = Guid.NewGuid();
        var method = MethodCodes.Encode(Estimates.MethodVo2Run);
        // Punto il 1 settembre (60). Il 5 agosto e' 27 giorni prima: nella finestra di 28 giorni (50). Il 4 agosto e' 28 giorni prima: fuori (40).
        await ReadSeed.ActivityAsync(db, user, "2026-08-04T08:00:00Z", "run", 10, vo2max: 40, vo2maxMethod: method);
        await ReadSeed.ActivityAsync(db, user, "2026-08-05T08:00:00Z", "run", 10, vo2max: 50, vo2maxMethod: method);
        await ReadSeed.ActivityAsync(db, user, "2026-09-01T08:00:00Z", "run", 10, vo2max: 60, vo2maxMethod: method);
        await using var rig = await ApiRig.StartAsync(db, nats);

        var vo2 = (await rig.GetAsync(user, "/estimates?from=2026-09-01&to=2026-09-10")).Json.Prop("vo2max");

        var point = Assert.Single(vo2.Items("points"));
        Assert.Equal("2026-09-01", point.Str("day"));
        Assert.Equal(55, point.Num("smoothed"), 6);
        Assert.Equal(2, point.Prop("windowCount").GetInt32());
    }
}
