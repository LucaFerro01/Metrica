using System.Diagnostics;
using Metrica.TestInfrastructure;
using Xunit.Abstractions;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Tempi di risposta (REQ-043): la lettura di un mese di calendario con 100 voci e il dettaglio di un piano di 52 settimane restano sotto i 300 ms al 95o percentile.
/// Si scarta un giro di riscaldamento (compilazione dei percorsi, connessioni), poi 10 richieste in serie. Database e host reali, in-process: misura il servizio, non la rete.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Performance")]
public sealed class PerformanceTests(TimescaleFixture db, ITestOutputHelper output)
{
    private const int Samples = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(300);

    private async Task<TimeSpan> P95Async(string label, Func<Task<ApiReply>> request)
    {
        var warm = await request();
        Assert.Equal(200, warm.Code);

        var times = new List<TimeSpan>();
        for (var i = 0; i < Samples; i++)
        {
            var started = Stopwatch.GetTimestamp();
            var reply = await request();
            times.Add(Stopwatch.GetElapsedTime(started));
            Assert.Equal(200, reply.Code);
        }

        times.Sort();
        var p95 = times[(int)Math.Ceiling(0.95 * times.Count) - 1];   // con 10 campioni e' il piu' lento
        output.WriteLine($"PERF {label}: min {times[0].TotalMilliseconds:0.0} ms, mediana {times[times.Count / 2].TotalMilliseconds:0.0} ms, p95 {p95.TotalMilliseconds:0.0} ms, max {times[^1].TotalMilliseconds:0.0} ms (N={Samples})");
        return p95;
    }

    [Fact]
    public async Task AMonthWith100Entries_IsReadInUnder300Ms_AtTheP95()
    {
        await using var analytics = SyntheticAnalytics.Full();   // analytics raggiungibile (come in produzione): una porta chiusa costa ~2 s di connessione su Windows
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        await TrainingPlanSql.ExecuteAsync(
            db,
            """
            INSERT INTO training_plan.calendar_entries (id, user_id, day, sport, title, document, schema_version, version, created_at, updated_at)
            SELECT gen_random_uuid(), @u, date '2026-03-01' + (g % 28), 'run', 'Seed ' || g, @doc::jsonb, 1, 1, now(), now()
            FROM generate_series(1, 100) AS g
            """,
            ("u", user), ("doc", TemplateSamples.Ac001Document));

        var p95 = await P95Async("GET /calendar (marzo, 100 voci)", () => rig.CalendarAsync(user, "2026-03-01", "2026-03-31"));

        Assert.Equal(100, (await rig.CalendarAsync(user, "2026-03-01", "2026-03-31")).EntryIds().Count);
        Assert.True(p95 < Budget, $"p95 {p95.TotalMilliseconds:0.0} ms >= 300 ms");
    }

    [Fact]
    public async Task APlanOf52Weeks_IsReadInUnder300Ms_AtTheP95()
    {
        await using var analytics = SyntheticAnalytics.Full();   // analytics raggiungibile (come in produzione): una porta chiusa costa ~2 s di connessione su Windows
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var template = (await rig.RunTemplateAsync(user, "Facile")).ToString("D");
        string Week() => PlanSamples.Micro(300, 5, false, PlanSamples.Work(0, template), PlanSamples.Work(2, template), PlanSamples.Work(5, template));
        var document = PlanSamples.Document("run", Enumerable.Range(0, 13).Select(_ => PlanSamples.Meso("base", [Week(), Week(), Week(), Week()])));
        var plan = await rig.CreatePlanAsync(user, PlanSamples.Body("Un anno", "run", document));

        var p95 = await P95Async("GET /plans/{id} (52 settimane)", () => rig.GetPlanAsync(user, plan.Id));

        Assert.True(p95 < Budget, $"p95 {p95.TotalMilliseconds:0.0} ms >= 300 ms");
    }
}
