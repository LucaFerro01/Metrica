using System.Text.Json;
using Metrica.Analytics.Formulas;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.ReadJson;

namespace Metrica.Analytics.Tests;

/// <summary>
/// <c>GET /load</c> (REQ-015; AC-014; DEC-010, DEC-017): carico giornaliero (somma dei TSS del giorno UTC), CTL, ATL e TSB per ogni giorno
/// dell'intervallo, anche senza attivita', con le costanti dell'utente. I valori attesi sono calcolati a mano (ricorrenza
/// <c>ctl_t = ctl_(t-1) + (carico_t - ctl_(t-1)) / N</c>, TSB = CTL - ATL del giorno prima) e, per tutti i 60 giorni, da una ricorrenza
/// indipendente scritta nel test.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Api")]
public sealed class LoadApiTests(TimescaleFixture db, NatsFixture nats)
{
    private static readonly DateOnly Day0 = new(2026, 7, 1);

    /// <summary>Attivita' del piano: giorno (dal 1 luglio 2026), sport e TSS. Il giorno 2 ha due attivita' (30 + 20 = 50), i giorni senza voce sono vuoti.</summary>
    private static readonly (int Day, string Sport, double Tss)[] Plan =
    [
        (0, "ride", 100), (2, "ride", 30), (2, "run", 20), (6, "run", 210), (30, "swim", 70), (31, "ride", 35), (59, "ride", 140),
    ];

    private static string At(int day, int hour = 8) => $"{Day0.AddDays(day):yyyy-MM-dd}T{hour:00}:00:00Z";

    private async Task<Guid> SeedPlanAsync(Func<(int Day, string Sport, double Tss), bool>? filter = null)
    {
        var user = Guid.NewGuid();
        foreach (var item in Plan.Where(filter ?? (_ => true)))
        {
            await ReadSeed.ActivityAsync(db, user, At(item.Day), item.Sport, item.Tss);
        }

        return user;
    }

    /// <summary>Riferimento indipendente: ricorrenza in forma <c>x = x * (1 - 1/N) + carico / N</c> per i 60 giorni del piano.</summary>
    private static (double Load, double Ctl, double Atl, double Tsb)[] Reference(int ctlDays, int atlDays, Func<(int Day, string Sport, double Tss), bool>? filter = null)
    {
        var load = new double[60];
        foreach (var item in Plan.Where(filter ?? (_ => true)))
        {
            load[item.Day] += item.Tss;
        }

        var result = new (double, double, double, double)[60];
        double ctl = 0, atl = 0;
        for (var d = 0; d < 60; d++)
        {
            var tsb = ctl - atl;
            ctl = ctl * (1 - 1.0 / ctlDays) + load[d] / ctlDays;
            atl = atl * (1 - 1.0 / atlDays) + load[d] / atlDays;
            result[d] = (load[d], ctl, atl, tsb);
        }

        return result;
    }

    private static void AssertCurve(JsonElement response, (double Load, double Ctl, double Atl, double Tsb)[] expected, int firstIndex)
    {
        var days = response.Items("days");
        Assert.Equal(expected.Length - firstIndex, days.Count);
        for (var i = 0; i < days.Count; i++)
        {
            var (load, ctl, atl, tsb) = expected[firstIndex + i];
            Assert.Equal(Day(Day0.AddDays(firstIndex + i)), days[i].Str("day"));
            Assert.Equal(load, days[i].Num("load"), 6);
            Assert.Equal(ctl, days[i].Num("ctl"), 6);
            Assert.Equal(atl, days[i].Num("atl"), 6);
            Assert.Equal(tsb, days[i].Num("tsb"), 6);
        }
    }

    [Fact]
    public async Task Ac014_SixtyDaysWithEmptyDays_MatchTheHandCalculatedCurve_WithDefaultThenCustomConstants()
    {
        var user = await SeedPlanAsync();
        await using var rig = await ApiRig.StartAsync(db, nats);

        var response = await rig.GetAsync(user, "/load?from=2026-07-01&to=2026-08-29");

        Assert.Equal(200, response.Code);
        var json = response.Json;
        Assert.Equal(("2026-07-01", "2026-08-29", "ctl-atl-ema-1-over-n", 42, 7), (json.Str("from"), json.Str("to"), json.Str("method"), json.Prop("ctlDays").GetInt32(), json.Prop("atlDays").GetInt32()));
        Assert.True(json.IsNull("sport"));
        Assert.Equal("2026-07-01", json.Str("seriesStart"));
        Assert.Equal(AlgorithmInfo.Version, json.Prop("algorithmVersion").GetInt32());
        Assert.False(json.Prop("recomputing").GetBoolean());
        AssertCurve(json, Reference(42, 7), 0);

        // Valori calcolati a mano: giorno 0 (100 TSS): CTL 100/42, ATL 100/7, TSB 0; giorno 1 (vuoto): CTL * 41/42, ATL * 6/7, TSB = CTL0 - ATL0;
        // giorno 2 (30 + 20 = 50 TSS): TSB = CTL1 - ATL1, CTL1 + (50 - CTL1)/42, ATL1 + (50 - ATL1)/7.
        var days = json.Items("days");
        Assert.Equal((100d, 2.380952, 14.285714, 0d), (days[0].Num("load"), Math.Round(days[0].Num("ctl"), 6), Math.Round(days[0].Num("atl"), 6), Math.Round(days[0].Num("tsb"), 6)));
        Assert.Equal((0d, 2.324263, 12.244898, -11.904762), (days[1].Num("load"), Math.Round(days[1].Num("ctl"), 6), Math.Round(days[1].Num("atl"), 6), Math.Round(days[1].Num("tsb"), 6)));
        Assert.Equal((50d, 3.459400, 17.638484, -9.920635), (days[2].Num("load"), Math.Round(days[2].Num("ctl"), 6), Math.Round(days[2].Num("atl"), 6), Math.Round(days[2].Num("tsb"), 6)));
        Assert.Contains(days, d => d.Num("load") == 0);   // i giorni senza attivita' ci sono, con carico 0

        // Costanti dell'utente da PUT /load/settings: 28 e 5.
        Assert.Equal(200, (await rig.SendAsync(user, HttpMethod.Put, "/load/settings", new { ctlDays = 28, atlDays = 5 })).Code);
        var custom = (await rig.GetAsync(user, "/load?from=2026-07-01&to=2026-08-29")).Json;
        Assert.Equal((28, 5), (custom.Prop("ctlDays").GetInt32(), custom.Prop("atlDays").GetInt32()));
        AssertCurve(custom, Reference(28, 5), 0);
        Assert.NotEqual(days[10].Num("ctl"), custom.Items("days")[10].Num("ctl"));   // cambiando le costanti la curva cambia
        Assert.NotEqual(days[10].Num("atl"), custom.Items("days")[10].Num("atl"));
    }

    [Fact]
    public async Task AConstantLoad_FollowsTheClosedForm_ForCtlAtlAndTsb()
    {
        var user = Guid.NewGuid();
        for (var d = 0; d < 30; d++)
        {
            await ReadSeed.ActivityAsync(db, user, At(d), "ride", 60);
        }

        await using var rig = await ApiRig.StartAsync(db, nats);
        var json = (await rig.GetAsync(user, "/load?from=2026-07-01&to=2026-07-30")).Json;

        // Carico costante L dal primo giorno (t = 0): ctl_t = L * (1 - (1 - 1/N)^(t+1)); TSB_t = ctl_(t-1) - atl_(t-1).
        var days = json.Items("days");
        Assert.Equal(30, days.Count);
        for (var t = 0; t < 30; t++)
        {
            Assert.Equal(60 * (1 - Math.Pow(41.0 / 42, t + 1)), days[t].Num("ctl"), 9);
            Assert.Equal(60 * (1 - Math.Pow(6.0 / 7, t + 1)), days[t].Num("atl"), 9);
            var expectedTsb = t == 0 ? 0 : 60 * (1 - Math.Pow(41.0 / 42, t)) - 60 * (1 - Math.Pow(6.0 / 7, t));
            Assert.Equal(expectedTsb, days[t].Num("tsb"), 9);
        }
    }

    [Theory]
    [InlineData("2026-07-01", "2026-08-29")]
    [InlineData("2026-08-10", "2026-08-29")]
    [InlineData("2026-06-20", "2026-08-29")]
    [InlineData("2026-07-20", "2026-07-25")]
    public async Task TheValueOfADay_DoesNotDependOnFrom(string from, string to)
    {
        var user = await SeedPlanAsync();
        await using var rig = await ApiRig.StartAsync(db, nats);

        var json = (await rig.GetAsync(user, $"/load?from={from}&to={to}")).Json;

        // Si parte dal primo giorno con attivita' (1 luglio): i giorni prima valgono 0 e la serie e' la stessa a prescindere da `from`.
        var reference = Reference(42, 7);
        var firstDay = DateOnly.ParseExact(from, "yyyy-MM-dd");
        foreach (var day in json.Items("days"))
        {
            var date = DateOnly.ParseExact(day.Str("day")!, "yyyy-MM-dd");
            var index = date.DayNumber - Day0.DayNumber;
            var (load, ctl, atl, tsb) = index < 0 ? (0d, 0d, 0d, 0d) : reference[index];
            Assert.Equal((load, ctl, atl, tsb).ToTuple4(6), (day.Num("load"), day.Num("ctl"), day.Num("atl"), day.Num("tsb")).ToTuple4(6));
        }

        Assert.Equal(DateOnly.ParseExact(to, "yyyy-MM-dd").DayNumber - firstDay.DayNumber + 1, json.Items("days").Count);
        Assert.Equal("2026-07-01", json.Str("seriesStart"));
    }

    [Fact]
    public async Task ActivitiesAfterTo_AreIgnored_AndDaysBeforeTheFirstActivityAreZero()
    {
        var user = await SeedPlanAsync();
        await using var rig = await ApiRig.StartAsync(db, nats);

        var json = (await rig.GetAsync(user, "/load?from=2026-06-28&to=2026-07-10")).Json;

        var days = json.Items("days");
        Assert.Equal(13, days.Count);
        Assert.All(days.Take(3), d => Assert.Equal((0d, 0d, 0d, 0d), (d.Num("load"), d.Num("ctl"), d.Num("atl"), d.Num("tsb"))));
        var reference = Reference(42, 7);
        Assert.Equal(reference[9].Ctl, days[^1].Num("ctl"), 9);   // 10 luglio = giorno 9; le attivita' dopo `to` non contano
    }

    [Fact]
    public async Task TheLoadOfADay_IsTheSumOfTheUtcDay_ActivitiesWithoutTssCountAsNothing_AndSportFiltersTheCurve()
    {
        var user = Guid.NewGuid();
        await ReadSeed.ActivityAsync(db, user, "2026-08-01T23:30:00Z", "ride", 40);
        await ReadSeed.ActivityAsync(db, user, "2026-08-02T00:30:00Z", "ride", 25);   // giorno UTC seguente
        await ReadSeed.ActivityAsync(db, user, "2026-08-02T10:00:00Z", "run", 15);
        await ReadSeed.ActivityAsync(db, user, "2026-08-03T10:00:00Z", "run", tss: null);
        await ReadSeed.ActivityAsync(db, user, "2026-08-04T10:00:00Z", "swim", 5, withMetrics: false);
        await using var rig = await ApiRig.StartAsync(db, nats);

        var all = (await rig.GetAsync(user, "/load?from=2026-08-01&to=2026-08-04")).Json;
        var ride = (await rig.GetAsync(user, "/load?from=2026-08-01&to=2026-08-04&sport=ride")).Json;
        var run = (await rig.GetAsync(user, "/load?from=2026-08-02&to=2026-08-04&sport=run")).Json;

        Assert.Equal([40d, 40d, 0d, 0d], all.Items("days").Select(d => d.Num("load")));
        Assert.Equal([40d, 25d, 0d, 0d], ride.Items("days").Select(d => d.Num("load")));
        Assert.Equal("ride", ride.Str("sport"));
        Assert.Equal([15d, 0d, 0d], run.Items("days").Select(d => d.Num("load")));
        Assert.Equal("2026-08-02", run.Str("seriesStart"));   // la serie parte dal primo giorno con carico di quello sport
        Assert.Equal("2026-08-01", all.Str("seriesStart"));
    }

    [Fact]
    public async Task WithoutActivities_EveryDayIsZero_AndTheSeriesHasNoStart()
    {
        await using var rig = await ApiRig.StartAsync(db, nats);

        var json = (await rig.GetAsync(Guid.NewGuid(), "/load?from=2026-09-01&to=2026-09-05")).Json;

        Assert.Equal(5, json.Items("days").Count);
        Assert.All(json.Items("days"), d => Assert.Equal((0d, 0d, 0d, 0d), (d.Num("load"), d.Num("ctl"), d.Num("atl"), d.Num("tsb"))));
        Assert.True(json.IsNull("seriesStart"));
    }

    [Fact]
    public async Task TheConstantsOfAnotherUser_NeverApply()
    {
        var (alice, bob) = (await SeedPlanAsync(), await SeedPlanAsync());
        await using var rig = await ApiRig.StartAsync(db, nats);
        await rig.SendAsync(bob, HttpMethod.Put, "/load/settings", new { ctlDays = 28, atlDays = 5 });

        var aliceCurve = (await rig.GetAsync(alice, "/load?from=2026-07-01&to=2026-08-29")).Json;
        var bobCurve = (await rig.GetAsync(bob, "/load?from=2026-07-01&to=2026-08-29")).Json;

        Assert.Equal(42, aliceCurve.Prop("ctlDays").GetInt32());
        AssertCurve(aliceCurve, Reference(42, 7), 0);
        AssertCurve(bobCurve, Reference(28, 5), 0);
    }

    [Fact]
    public async Task StoredConstantsOutOfRange_AreReportedAsInvalidConstant_NeverUsed()
    {
        var user = await SeedPlanAsync();
        await ReadSeed.SetLoadSettingsAsync(db, user, 0, 7);
        await using var rig = await ApiRig.StartAsync(db, nats);

        var response = await rig.GetAsync(user, "/load?from=2026-07-01&to=2026-08-29");

        Assert.Equal(500, response.Code);
        Assert.Equal("application/problem+json", response.ContentType);
        Assert.Equal("invalid-constant", response.ProblemCode);
    }

    [Fact]
    public async Task ANegativeStoredTss_IsReportedAsInvalidInput_NeverSummed()
    {
        var user = Guid.NewGuid();
        await ReadSeed.ActivityAsync(db, user, "2026-08-01T08:00:00Z", "ride", -5);
        await using var rig = await ApiRig.StartAsync(db, nats);

        var load = await rig.GetAsync(user, "/load?from=2026-08-01&to=2026-08-04");
        var summaries = await rig.GetAsync(user, "/summaries?period=week&from=2026-08-01&to=2026-08-04");
        var compare = await rig.GetAsync(user, "/compare?aFrom=2026-08-01&aTo=2026-08-02&bFrom=2026-08-03&bTo=2026-08-04");

        foreach (var response in new[] { load, summaries, compare })
        {
            Assert.Equal(500, response.Code);
            Assert.Equal("invalid-input", response.ProblemCode);
        }
    }
}

internal static class TupleRounding
{
    /// <summary>Arrotonda i quattro valori a <paramref name="digits"/> decimali: i riferimenti e le letture si confrontano senza l'ultimo bit.</summary>
    public static (double, double, double, double) ToTuple4(this (double A, double B, double C, double D) values, int digits) =>
        (Math.Round(values.A, digits), Math.Round(values.B, digits), Math.Round(values.C, digits), Math.Round(values.D, digits));
}
