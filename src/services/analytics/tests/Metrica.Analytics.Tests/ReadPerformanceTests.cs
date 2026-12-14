using System.Diagnostics;
using Xunit.Abstractions;
using Metrica.Analytics.Formulas;
using Metrica.TestInfrastructure;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Prestazioni delle letture (DEC-010): su un utente con migliaia di attivita', una lettura di 1830 giorni di <c>/load</c> o <c>/summaries</c>
/// (aggregazioni SQL su indici per utente e data, nessuno stream) resta rapida. La soglia e' generosa e i tempi misurati sono scritti
/// nell'output del test.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Api")]
public sealed class ReadPerformanceTests(TimescaleFixture db, NatsFixture nats, ITestOutputHelper output)
{
    private const int Activities = 3000;

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);

    [Fact]
    public async Task ThreeThousandActivities_OverFiveYears_AreReadInWellUnderTheLimit()
    {
        var user = Guid.NewGuid();
        var today = new DateOnly(2026, 9, 15);
        var days = Fitness.MaxRangeDays;
        var first = today.AddDays(-(days - 1));
        await MigratedDatabase.EnsureAsync(db);
        await ReadSeed.BulkAsync(db, user, Activities, days, first);
        await MetricsData.SetFullProfileAsync(db, user);
        Assert.Equal(Activities, await AnalyticsData.CountAsync(db, "activities", user));
        var anyActivity = await AnalyticsData.ScalarAsync<Guid>(db, "SELECT activity_id FROM analytics.activities WHERE user_id = @u LIMIT 1", ("u", user));
        await using var rig = await ApiRig.StartAsync(db, nats);
        var range = $"from={first:yyyy-MM-dd}&to={today:yyyy-MM-dd}";
        var half = first.AddDays(days / 2);

        var requests = new (string Name, string Path)[]
        {
            ("GET /load (1830 giorni)", $"/load?{range}"),
            ("GET /load?sport=ride (1830 giorni)", $"/load?{range}&sport=ride"),
            ("GET /summaries?period=week (1830 giorni)", $"/summaries?period=week&{range}"),
            ("GET /summaries?period=month (1830 giorni)", $"/summaries?period=month&{range}"),
            ("GET /compare (2 x 915 giorni)", $"/compare?aFrom={first:yyyy-MM-dd}&aTo={half.AddDays(-1):yyyy-MM-dd}&bFrom={half:yyyy-MM-dd}&bTo={today:yyyy-MM-dd}"),
            ("GET /records", "/records"),
            ("GET /estimates (30 giorni)", "/estimates"),
            ("GET /estimates (1830 giorni)", $"/estimates?{range}"),
            ("GET /activities/{id}/metrics", $"/activities/{anyActivity}/metrics"),
        };

        foreach (var (name, path) in requests)
        {
            Assert.Equal(200, (await rig.GetAsync(user, path)).Code);   // riscaldamento: piano delle query e JIT
            var times = new List<TimeSpan>();
            for (var i = 0; i < 5; i++)
            {
                var watch = Stopwatch.StartNew();
                var response = await rig.GetAsync(user, path);
                watch.Stop();
                Assert.Equal(200, response.Code);
                times.Add(watch.Elapsed);
            }

            times.Sort();
            output.WriteLine($"{name}: mediana {times[2].TotalMilliseconds:0} ms, massimo {times[^1].TotalMilliseconds:0} ms ({Activities} attivita').");
            Assert.True(times[2] < Limit, $"{name}: troppo lenta, mediana {times[2].TotalMilliseconds:0} ms (soglia {Limit.TotalMilliseconds:0} ms).");
        }
    }
}
