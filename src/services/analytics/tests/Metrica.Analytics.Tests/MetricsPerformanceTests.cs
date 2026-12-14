using System.Diagnostics;
using Xunit.Abstractions;
using Metrica.Contracts;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.SnapshotEvents;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Prestazioni del calcolo sull'attivita' piu' grande (100.000 punti, 8 colonne): l'evento intero (validazione, salvataggio dello stream,
/// calcolo, proposte, conferma) deve stare nell'<c>AckWait</c> del consumatore (120 s) con ampio margine. La soglia qui e' generosa
/// (20 s) e i tempi misurati sono scritti nell'output del test.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Metrics")]
public sealed class MetricsPerformanceTests(TimescaleFixture db, ITestOutputHelper output)
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    private static StreamColumns Stream(int points, Func<int, double> power, Func<int, double> speed) =>
        new(
            [.. Enumerable.Range(0, points).Select(i => (double)i)],
            [.. Enumerable.Range(0, points).Select(i => (double?)(45 + i * 1e-5))],
            [.. Enumerable.Range(0, points).Select(i => (double?)(9 + i * 1e-5))],
            [.. Enumerable.Range(0, points).Select(i => (double?)(300 + i % 1000 * 0.05))],
            [.. Enumerable.Range(0, points).Select(i => (double?)(120 + i / 1000 % 40 + i * 31 % 5))],
            [.. Enumerable.Range(0, points).Select(i => (double?)power(i))],
            [.. Enumerable.Range(0, points).Select(i => (double?)(80 + i % 20))],
            [.. Enumerable.Range(0, points).Select(i => (double?)speed(i))]);

    private async Task<TimeSpan> StoreAndMeasureAsync(Sport sport, StreamColumns stream)
    {
        await MigratedDatabase.EnsureAsync(db);
        var userId = Guid.NewGuid();
        await MetricsData.SetFullProfileAsync(db, userId);
        var data = Streams.Activity($"ext-{Guid.NewGuid():N}", sport, stream, distance: 50_000, moving: stream.TimeOffsetSeconds.Count - 1);

        var watch = Stopwatch.StartNew();
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, data, T0)));
        watch.Stop();

        var metrics = Assert.IsType<MetricsRow>(await MetricsData.MetricsAsync(db, userId, data.Source, data.ExternalId));
        Assert.True(metrics.Tss > 0 || metrics.OmittedReason("tss") is not null);
        Assert.True(watch.Elapsed < Limit, $"{sport}: evento troppo lento, {watch.Elapsed.TotalSeconds:0.0} s (soglia {Limit.TotalSeconds:0} s).");
        return watch.Elapsed;
    }

    [Fact]
    public async Task TheLargestRide_IsCalculatedWellWithinTheAckWait()
    {
        var points = StreamLimits.MaxPoints;
        var elapsed = await StoreAndMeasureAsync(Sport.Ride, Stream(points, i => 200 + i * 7919 % 61 - 30 + i / 5000 % 2 * 40, _ => 8));

        output.WriteLine($"Bici, {points} punti x 8 colonne: evento completo in {elapsed.TotalSeconds:0.00} s (AckWait 120 s).");
    }

    [Fact]
    public async Task TheLargestRun_IsCalculatedWellWithinTheAckWait()
    {
        var points = StreamLimits.MaxPoints;
        var elapsed = await StoreAndMeasureAsync(Sport.Run, Stream(points, _ => 0, i => 3 + i * 13 % 10 * 0.1));

        output.WriteLine($"Corsa, {points} punti x 8 colonne: evento completo in {elapsed.TotalSeconds:0.00} s (AckWait 120 s).");
    }

    [Fact]
    public async Task TheLargestSwim_IsCalculatedWellWithinTheAckWait()
    {
        var points = StreamLimits.MaxPoints;
        var elapsed = await StoreAndMeasureAsync(Sport.Swim, Stream(points, _ => 0, i => 1 + i % 7 * 0.01));

        output.WriteLine($"Nuoto, {points} punti x 8 colonne: evento completo in {elapsed.TotalSeconds:0.00} s (AckWait 120 s).");
    }

    [Fact]
    public async Task TheLargestRide_WithRampingPower_IsCalculatedWellWithinTheAckWait()
    {
        // Potenza in rampa da 0 a 2500 W a passi crescenti: ogni finestra e' un nuovo massimo (caso peggiore dei record).
        var points = StreamLimits.MaxPoints;
        var elapsed = await StoreAndMeasureAsync(Sport.Ride, Stream(points, i => 2500.0 * i * i / ((double)(points - 1) * (points - 1)), _ => 8));

        output.WriteLine($"Bici in rampa, {points} punti x 8 colonne: evento completo in {elapsed.TotalSeconds:0.00} s (AckWait 120 s).");
    }

    [Fact]
    public async Task TheLargestRun_WithRampingSpeed_IsCalculatedWellWithinTheAckWait()
    {
        var points = StreamLimits.MaxPoints;
        var elapsed = await StoreAndMeasureAsync(Sport.Run, Stream(points, _ => 0, i => 1.0 + 5.0 * i / (points - 1)));

        output.WriteLine($"Corsa in rampa, {points} punti x 8 colonne: evento completo in {elapsed.TotalSeconds:0.00} s (AckWait 120 s).");
    }
}
