using Metrica.Analytics.Formulas;
using Metrica.Contracts;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.SnapshotEvents;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Metriche e consumo degli eventi insieme (REQ-005, REQ-020; AC-002, AC-003; DEC-010): ogni evento applicato ricalcola le metriche
/// nella stessa transazione, un aggiornamento e una cancellazione cambiano i dati da cui si legge il carico, e rieseguire lo stesso
/// evento non cambia nulla.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Consumers")]
public sealed class ActivityMetricsConsumerTests(TimescaleFixture db)
{
    private static string NewExternalId() => $"ext-{Guid.NewGuid():N}";

    private static ActivitySnapshot Ride(string externalId, double watts, DateTimeOffset start, Guid? activityId = null) =>
        Streams.Activity(externalId, Sport.Ride, Streams.Build(3601, power: _ => watts), start, distance: 30_000) with
        {
            ActivityId = activityId ?? Guid.NewGuid(),
        };

    private async Task<Guid> UserWithFullProfileAsync()
    {
        var userId = Guid.NewGuid();
        await MetricsData.SetFullProfileAsync(db, userId);
        return userId;
    }

    private static readonly DateTimeOffset Day1 = new(2026, 3, 1, 8, 0, 0, TimeSpan.Zero);

    private async Task<IReadOnlyList<FitnessDay>> CurveAsync(Guid userId)
    {
        var rows = await MetricsData.DailyTssAsync(db, userId);
        var result = Fitness.Compute(rows.Where(r => r.Tss.HasValue).Select(r => new ActivityLoad(r.Day, r.Tss!.Value)), new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 6));
        Assert.False(result.IsOmitted);
        return result.Value!;
    }

    [Fact]
    public async Task Ac003_UpdateThenRemoval_LeaveTheMetricsAndTheCurveOfAFromScratchCalculation()
    {
        var userId = await UserWithFullProfileAsync();
        var (a, b, c) = (NewExternalId(), NewExternalId(), NewExternalId());
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, Ride(a, 200, Day1), T0)));
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, Ride(b, 250, Day1.AddDays(1)), T0)));
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, Ride(c, 150, Day1.AddDays(2)), T0)));
        var original = await CurveAsync(userId);
        // FTP 200 W: un'ora a 200, 250 e 150 W vale 100, 156,25 e 56,25.
        Assert.Equal(
            new[] { (new DateOnly(2026, 3, 1), 100.0), (new DateOnly(2026, 3, 2), 156.25), (new DateOnly(2026, 3, 3), 56.25) },
            (await MetricsData.DailyTssAsync(db, userId)).Select(r => (r.Day, r.Tss!.Value)));

        // La seconda cambia: 100 W, un'ora -> TSS 25. Il giorno e i seguenti della curva cambiano.
        await Apply.InTransactionAsync(db, new AppliedEvent.Updated(Updated(userId, Ride(b, 100, Day1.AddDays(1)), T0.AddSeconds(10))));
        Assert.Equal(25, (await MetricsData.MetricsAsync(db, userId, "file", b))!.Tss!.Value, 6);
        var updated = await CurveAsync(userId);
        Assert.NotEqual(original, updated);

        // Poi viene cancellata: restano la prima e la terza, e la curva e' quella di chi ha importato solo quelle due.
        await Apply.InTransactionAsync(db, new AppliedEvent.Removed(Removed(userId, "file", b, T0.AddSeconds(20))));
        Assert.Null(await MetricsData.MetricsAsync(db, userId, "file", b));
        var remaining = await MetricsData.DailyTssAsync(db, userId);

        var fromScratch = await UserWithFullProfileAsync();
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(fromScratch, Ride(NewExternalId(), 200, Day1), T0)));
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(fromScratch, Ride(NewExternalId(), 150, Day1.AddDays(2)), T0)));
        Assert.Equal(await MetricsData.DailyTssAsync(db, fromScratch), remaining);
        Assert.Equal(await CurveAsync(fromScratch), await CurveAsync(userId));
    }

    [Fact]
    public async Task Ac002_TheSameEventTwice_LeavesTheSameRow_AndAnEquivalentLaterEventTheSameMetrics()
    {
        var userId = await UserWithFullProfileAsync();
        var externalId = NewExternalId();
        var activityId = Guid.NewGuid();
        var data = Ride(externalId, 200, Day1, activityId);
        var envelope = Stored(userId, data, T0);

        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(envelope));
        var first = (await MetricsData.MetricsAsync(db, userId, "file", externalId))!;
        var firstRecords = await MetricsData.BestEffortsAsync(db, userId, "file", externalId);
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(envelope));                                   // lo stesso evento
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, data, T0)));                   // stesso istante, altro id di busta

        Assert.Equal(first, await MetricsData.MetricsAsync(db, userId, "file", externalId));   // identica, computed_at compreso: non ricalcolata
        Assert.Equal(1, await AnalyticsData.CountAsync(db, "activity_metrics", userId));

        // Un aggiornamento piu' recente con gli stessi dati ricalcola, ma il risultato e' lo stesso e la riga una sola.
        await Apply.InTransactionAsync(db, new AppliedEvent.Updated(Updated(userId, data, T0.AddSeconds(5))));
        var recomputed = (await MetricsData.MetricsAsync(db, userId, "file", externalId))!;
        Assert.Equal(first.WithoutInstant(), recomputed.WithoutInstant());
        Assert.Equal(firstRecords, await MetricsData.BestEffortsAsync(db, userId, "file", externalId));
        Assert.Equal(1, await AnalyticsData.CountAsync(db, "activity_metrics", userId));
        Assert.Equal(5, await AnalyticsData.CountAsync(db, "best_efforts", userId));
    }

    [Fact]
    public async Task Ac002_AnOlderUpdate_AndASaveAfterARemoval_DoNotChangeOrRecreateTheMetrics()
    {
        var userId = await UserWithFullProfileAsync();
        var externalId = NewExternalId();
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, Ride(externalId, 200, Day1), T0.AddSeconds(10))));
        var before = (await MetricsData.MetricsAsync(db, userId, "file", externalId))!;

        // Un aggiornamento piu' vecchio (potenza diversa) e' ignorato: nessun ricalcolo.
        await Apply.InTransactionAsync(db, new AppliedEvent.Updated(Updated(userId, Ride(externalId, 100, Day1), T0.AddSeconds(5))));
        Assert.Equal(before, await MetricsData.MetricsAsync(db, userId, "file", externalId));

        // Cancellazione, poi un salvataggio piu' vecchio: l'attivita' non ricompare e non ha metriche.
        await Apply.InTransactionAsync(db, new AppliedEvent.Removed(Removed(userId, "file", externalId, T0.AddSeconds(20))));
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, Ride(externalId, 200, Day1), T0.AddSeconds(15))));
        Assert.Null(await MetricsData.MetricsAsync(db, userId, "file", externalId));
        Assert.Equal(0, await AnalyticsData.CountAsync(db, "activity_metrics", userId));
        Assert.Equal(0, await AnalyticsData.CountAsync(db, "best_efforts", userId));
    }

    [Fact]
    public async Task AFailureInTheCalculation_RollsBackTheWholeEvent_ActivityIncluded()
    {
        var userId = Guid.NewGuid();
        var externalId = NewExternalId();
        await MigratedDatabase.EnsureAsync(db);
        await using (var context = MigratedDatabase.NewContext(db))
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            var handler = new ActivityStoredHandler(context, TestCalculator.For(context, clock: new ThrowingClock()));

            await Assert.ThrowsAsync<InvalidOperationException>(() => handler.HandleAsync(Stored(userId, Ride(externalId, 200, Day1), T0), CancellationToken.None));
            await transaction.RollbackAsync();   // come fa il consumatore: l'evento torna in coda
        }

        Assert.Null(await AnalyticsData.ActivityAsync(db, userId, "file", externalId));
        Assert.Null(await MetricsData.MetricsAsync(db, userId, "file", externalId));
    }

    private sealed class ThrowingClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => throw new InvalidOperationException("Guasto simulato nel calcolo.");
    }
}
