using Metrica.Analytics.Formulas;
using System.Text.Json;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.ReadJson;

namespace Metrica.Analytics.Tests;

/// <summary>
/// <c>GET /summaries</c> e <c>GET /compare</c> (REQ-016, REQ-017; AC-015, AC-016): riepiloghi settimanali (lunedi'-domenica UTC) e mensili
/// (mese di calendario UTC) con volume, tempo in movimento, dislivello e carico, totali e per sport, e confronto tra due intervalli con
/// differenza assoluta e percentuale (assente se la base e' zero). Valori attesi sommati a mano (vedi la tabella nei commenti).
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Api")]
public sealed class SummariesAndCompareApiTests(TimescaleFixture db, NatsFixture nats)
{
    // Attivita' (UTC)                   sport  distanza m  tempo s  dislivello  TSS
    //  A1 domenica 30 ago 23:30         ride    40000      5400     500         80     settimana 24-30 ago
    //  A2 lunedi' 31 ago 00:30          run     10000      3000     100         60     settimana 31 ago-6 set (cambia anche il mese: agosto)
    //  A3 martedi' 1 set 07:00          swim     2000      2400     assente     30
    //  A6 mercoledi' 2 set 09:00        ride    20000      3600     200         50
    //  A7 giovedi' 3 set 09:00          run      8000      2400     40          assente (senza TSS: conta nei volumi, non nel carico)
    //  A4 domenica 6 set 18:00          ride    60000      7200     800         120
    //  A5 lunedi' 7 set 06:00           run      5000      1500     50          40     settimana 7-13 set
    private async Task<Guid> SeedAsync()
    {
        var user = Guid.NewGuid();
        await ReadSeed.ActivityAsync(db, user, "2026-08-30T23:30:00Z", "ride", 80, 40000, 5400, 500);
        await ReadSeed.ActivityAsync(db, user, "2026-08-31T00:30:00Z", "run", 60, 10000, 3000, 100);
        await ReadSeed.ActivityAsync(db, user, "2026-09-01T07:00:00Z", "swim", 30, 2000, 2400, null);
        await ReadSeed.ActivityAsync(db, user, "2026-09-02T09:00:00Z", "ride", 50, 20000, 3600, 200);
        await ReadSeed.ActivityAsync(db, user, "2026-09-03T09:00:00Z", "run", null, 8000, 2400, 40);
        await ReadSeed.ActivityAsync(db, user, "2026-09-06T18:00:00Z", "ride", 120, 60000, 7200, 800);
        await ReadSeed.ActivityAsync(db, user, "2026-09-07T06:00:00Z", "run", 40, 5000, 1500, 50);
        return user;
    }

    private static (double Distance, double Moving, double Elevation, double Tss, int Count) Totals(JsonElement totals) =>
        (totals.Num("distanceMeters"), totals.Num("movingSeconds"), totals.Num("elevationGainMeters"), totals.Num("tss"), totals.Prop("activityCount").GetInt32());

    private static JsonElement Sport(JsonElement owner, string sport) =>
        owner.Items("bySport").Single(s => s.Str("sport") == sport).Prop("totals");

    [Fact]
    public async Task Ac015_WeeklySummaries_AreMondayToSundayUtc_WithTotalsAndPerSport()
    {
        var user = await SeedAsync();
        await using var rig = await ApiRig.StartAsync(db, nats);

        var response = await rig.GetAsync(user, "/summaries?period=week&from=2026-08-30&to=2026-09-07");

        Assert.Equal(200, response.Code);
        var json = response.Json;
        Assert.Equal(("week", "2026-08-30", "2026-09-07", "calendar-summaries-utc"), (json.Str("period"), json.Str("from"), json.Str("to"), json.Str("method")));
        Assert.Equal(AlgorithmInfo.Version, json.Prop("algorithmVersion").GetInt32());
        Assert.False(json.Prop("recomputing").GetBoolean());
        var periods = json.Items("periods");
        Assert.Equal([("2026-08-24", "2026-08-30"), ("2026-08-31", "2026-09-06"), ("2026-09-07", "2026-09-13")], periods.Select(p => (p.Str("start")!, p.Str("end")!)));

        // Settimana 24-30 ago: solo A1 (le 23:30 di domenica sono ancora domenica UTC).
        Assert.Equal((40000d, 5400d, 500d, 80d, 1), Totals(periods[0].Prop("total")));
        Assert.Equal(["ride"], periods[0].Items("bySport").Select(s => s.Str("sport")));

        // Settimana 31 ago-6 set: A2 + A3 + A6 + A7 + A4 = distanza 10000 + 2000 + 20000 + 8000 + 60000 = 100000, tempo 3000 + 2400 + 3600 + 2400 + 7200 = 18600,
        // dislivello 100 + 0 (assente) + 200 + 40 + 800 = 1140, TSS 60 + 30 + 50 + 0 + 120 = 260.
        Assert.Equal((100000d, 18600d, 1140d, 260d, 5), Totals(periods[1].Prop("total")));
        Assert.Equal(["run", "ride", "swim"], periods[1].Items("bySport").Select(s => s.Str("sport")));   // ordine fisso: run, ride, swim, other
        Assert.Equal((18000d, 5400d, 140d, 60d, 2), Totals(Sport(periods[1], "run")));
        Assert.Equal((80000d, 10800d, 1000d, 170d, 2), Totals(Sport(periods[1], "ride")));
        Assert.Equal((2000d, 2400d, 0d, 30d, 1), Totals(Sport(periods[1], "swim")));

        // Settimana 7-13 set: solo A5.
        Assert.Equal((5000d, 1500d, 50d, 40d, 1), Totals(periods[2].Prop("total")));

        // Totali dell'intero intervallo: 145000 m, 25500 s, 1690 m, 380 TSS, 7 attivita'; per sport run 23000/6900/190/100/3, ride 120000/16200/1500/250/3, swim.
        Assert.Equal((145000d, 25500d, 1690d, 380d, 7), Totals(json.Prop("total")));
        Assert.Equal((23000d, 6900d, 190d, 100d, 3), Totals(Sport(json, "run")));
        Assert.Equal((120000d, 16200d, 1500d, 250d, 3), Totals(Sport(json, "ride")));
        Assert.Equal((2000d, 2400d, 0d, 30d, 1), Totals(Sport(json, "swim")));
    }

    [Fact]
    public async Task Ac015_MonthlySummaries_AreCalendarMonthsUtc()
    {
        var user = await SeedAsync();
        await using var rig = await ApiRig.StartAsync(db, nats);

        var json = (await rig.GetAsync(user, "/summaries?period=month&from=2026-08-30&to=2026-09-07")).Json;

        Assert.Equal("month", json.Str("period"));
        var periods = json.Items("periods");
        Assert.Equal([("2026-08-01", "2026-08-31"), ("2026-09-01", "2026-09-30")], periods.Select(p => (p.Str("start")!, p.Str("end")!)));

        // Agosto: A1 + A2 = 50000 m, 8400 s, 600 m, 140 TSS. Settembre: A3 + A6 + A7 + A4 + A5 = 95000 m, 17100 s, 1090 m, 240 TSS, 5 attivita'.
        Assert.Equal((50000d, 8400d, 600d, 140d, 2), Totals(periods[0].Prop("total")));
        Assert.Equal((95000d, 17100d, 1090d, 240d, 5), Totals(periods[1].Prop("total")));
        Assert.Equal((10000d, 3000d, 100d, 60d, 1), Totals(Sport(periods[0], "run")));
        Assert.Equal((13000d, 3900d, 90d, 40d, 2), Totals(Sport(periods[1], "run")));
        Assert.Equal((145000d, 25500d, 1690d, 380d, 7), Totals(json.Prop("total")));
    }

    [Fact]
    public async Task EmptyPeriods_AreIncludedWithZeros_AndOnlyTheRangeCounts()
    {
        var user = await SeedAsync();
        await using var rig = await ApiRig.StartAsync(db, nats);

        // Dal 17 ago: la prima settimana (17-23) e' vuota; il 7 settembre e' escluso dall'intervallo (to = 6 set), e con lui A5.
        var json = (await rig.GetAsync(user, "/summaries?period=week&from=2026-08-17&to=2026-09-06")).Json;

        var periods = json.Items("periods");
        Assert.Equal(3, periods.Count);
        Assert.Equal((0d, 0d, 0d, 0d, 0), Totals(periods[0].Prop("total")));
        Assert.Empty(periods[0].Items("bySport"));
        Assert.Equal((140000d, 24000d, 1640d, 340d, 6), Totals(json.Prop("total")));

        // Un utente senza attivita': tutti i periodi a zero.
        var none = (await rig.GetAsync(Guid.NewGuid(), "/summaries?period=month&from=2026-07-15&to=2026-09-02")).Json;
        Assert.Equal(3, none.Items("periods").Count);
        Assert.All(none.Items("periods"), p => Assert.Equal((0d, 0d, 0d, 0d, 0), Totals(p.Prop("total"))));
        Assert.Empty(none.Items("bySport"));
    }

    [Fact]
    public async Task Ac016_Compare_GivesTheTwoValues_TheAbsoluteDifference_AndThePercentageRelativeToA_AlsoPerSport()
    {
        var user = await SeedAsync();
        await using var rig = await ApiRig.StartAsync(db, nats);

        // A = settimana 24-30 ago (solo A1), B = settimana 31 ago-6 set (vedi sopra).
        var response = await rig.GetAsync(user, "/compare?aFrom=2026-08-24&aTo=2026-08-30&bFrom=2026-08-31&bTo=2026-09-06");

        Assert.Equal(200, response.Code);
        var json = response.Json;
        Assert.Equal(("2026-08-24", "2026-08-30", "2026-08-31", "2026-09-06"), (json.Prop("a").Str("from"), json.Prop("a").Str("to"), json.Prop("b").Str("from"), json.Prop("b").Str("to")));
        Assert.Equal("period-comparison", json.Str("method"));
        Assert.Equal(AlgorithmInfo.Version, json.Prop("algorithmVersion").GetInt32());
        Assert.False(json.Prop("recomputing").GetBoolean());

        var total = json.Prop("total");
        AssertComparison(total.Prop("distance"), 40000, 100000, 60000, 150);
        AssertComparison(total.Prop("movingTime"), 5400, 18600, 13200, 13200 / 5400.0 * 100);
        AssertComparison(total.Prop("elevation"), 500, 1140, 640, 128);
        AssertComparison(total.Prop("tss"), 80, 260, 180, 225);

        // Per sport (l'unione degli sport dei due periodi): ride 40000 -> 80000; run e swim non c'erano in A: base zero, percentuale assente.
        var sports = json.Items("bySport");
        Assert.Equal(["run", "ride", "swim"], sports.Select(s => s.Str("sport")));
        AssertComparison(sports[1].Prop("comparison").Prop("distance"), 40000, 80000, 40000, 100);
        AssertComparison(sports[1].Prop("comparison").Prop("tss"), 80, 170, 90, 112.5);
        AssertComparison(sports[0].Prop("comparison").Prop("distance"), 0, 18000, 18000, null);
        AssertComparison(sports[2].Prop("comparison").Prop("tss"), 0, 30, 30, null);
    }

    [Fact]
    public async Task Ac016_WhenTheBaseIsZero_ThePercentageIsAbsent_NeverInfiniteOrNaN()
    {
        var user = await SeedAsync();
        await using var rig = await ApiRig.StartAsync(db, nats);

        // A (luglio) senza attivita': ogni grandezza ha base zero.
        var json = (await rig.GetAsync(user, "/compare?aFrom=2026-07-01&aTo=2026-07-07&bFrom=2026-08-31&bTo=2026-09-06")).Json;

        var total = json.Prop("total");
        AssertComparison(total.Prop("distance"), 0, 100000, 100000, null);
        AssertComparison(total.Prop("movingTime"), 0, 18600, 18600, null);
        AssertComparison(total.Prop("elevation"), 0, 1140, 1140, null);
        AssertComparison(total.Prop("tss"), 0, 260, 260, null);

        // Scambiando A e B la base e' quella di prima: la differenza e' negativa e la percentuale -100.
        var reversed = (await rig.GetAsync(user, "/compare?aFrom=2026-08-31&aTo=2026-09-06&bFrom=2026-07-01&bTo=2026-07-07")).Json;
        AssertComparison(reversed.Prop("total").Prop("distance"), 100000, 0, -100000, -100);
        Assert.DoesNotContain("Infinity", reversed.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("NaN", reversed.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Compare_OverlappingIntervals_CountEachActivityOncePerInterval()
    {
        var user = await SeedAsync();
        await using var rig = await ApiRig.StartAsync(db, nats);

        // A (24 ago - 2 set) e B (31 ago - 6 set) si sovrappongono: A1 + A2 + A3 + A6 = 72000 m; B = 100000 m (A2 + A3 + A6 + A7 + A4).
        var json = (await rig.GetAsync(user, "/compare?aFrom=2026-08-24&aTo=2026-09-02&bFrom=2026-08-31&bTo=2026-09-06")).Json;

        AssertComparison(json.Prop("total").Prop("distance"), 72000, 100000, 28000, 28000 / 72000.0 * 100);
    }

    private static void AssertComparison(JsonElement comparison, double a, double b, double difference, double? percent)
    {
        Assert.Equal(a, comparison.Num("a"), 6);
        Assert.Equal(b, comparison.Num("b"), 6);
        Assert.Equal(difference, comparison.Num("difference"), 6);
        if (percent is null)
        {
            Assert.True(comparison.IsNull("percentChange"), comparison.GetRawText());
        }
        else
        {
            Assert.Equal(percent.Value, comparison.Num("percentChange"), 6);
        }
    }
}
