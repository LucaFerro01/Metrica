using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Metrica.Ingestion.Jobs;
using Metrica.TestInfrastructure;

namespace Metrica.Ingestion.Tests;

/// <summary>Gestore di prova che passa dal limitatore come farebbe un client di Strava (T08): controlla, "chiama", registra.</summary>
internal sealed class RateLimitedProbeHandler(StravaRateLimiter limiter, WorkerProbe probe) : ISyncJobHandler
{
    public string Kind => ProbeHandler.TestKind;

    public async Task<JobResult> HandleAsync(SyncJob job, CancellationToken cancellationToken)
    {
        await limiter.EnsureAvailableAsync(cancellationToken);
        probe.Handled.Enqueue(job.Id);
        await limiter.RecordResponseAsync(null, tooManyRequests: false, cancellationToken);
        return JobResult.Succeeded(JobDetails.Published);
    }
}

/// <summary>Limitatore di richieste di Strava (T07, REQ-012, DEC-008) con orologio manuale: pausa, ripresa, riavvio.</summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "RateLimit")]
public sealed class StravaRateLimiterTests(TimescaleFixture db)
{
    // L'orologio parte alle 10:07:30 UTC del 10 marzo 2026: la finestra di 15 minuti e' 10:00-10:15.
    private static readonly DateTimeOffset Quarter = new(2026, 3, 10, 10, 15, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Midnight = new(2026, 3, 11, 0, 0, 0, TimeSpan.Zero);

    private static readonly IReadOnlyDictionary<string, string?> Fallback = SyncHarness.Settings(
        ("Strava:RateLimit:Per15Minutes", "5"),
        ("Strava:RateLimit:PerDay", "20"),
        ("Sync:Enabled", "true"),
        ("Sync:MaxAttempts", "3"));

    private Task<SyncHarness> HarnessAsync(bool reset = true, DateTimeOffset? start = null) =>
        SyncHarness.CreateAsync(db, Fallback, reset: reset, start: start);

    private static async Task<StravaRateUsage> RowAsync(SyncHarness harness)
    {
        await using var scope = harness.NewScope();
        var context = scope.ServiceProvider.GetRequiredService<IngestionDbContext>();
        return await context.StravaRateUsages.AsNoTracking().SingleAsync();
    }

    private static async Task<StravaRateLimitedException> AssertPausedAsync(StravaRateLimiter limiter)
    {
        var exception = await Assert.ThrowsAsync<StravaRateLimitedException>(() => limiter.EnsureAvailableAsync());
        Assert.DoesNotContain("http", exception.Message, StringComparison.OrdinalIgnoreCase);
        return exception;
    }

    [Fact]
    public async Task NothingRecordedYet_MeansNoPause_AndNoRowIsCreatedByAChecking()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();

        await scope.Limiter().EnsureAvailableAsync();

        Assert.Null(await scope.Limiter().GetPausedUntilAsync());
        await using var check = harness.NewScope();
        Assert.Empty(await check.ServiceProvider.GetRequiredService<IngestionDbContext>().StravaRateUsages.ToListAsync());
    }

    [Fact]
    public async Task FirstWrite_CreatesTheSingleRow_WithTheFallbackLimits()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();

        await scope.Limiter().RecordResponseAsync(null, tooManyRequests: false);
        await scope.Limiter().RecordResponseAsync(null, tooManyRequests: false);   // la seconda non crea un'altra riga

        var row = await RowAsync(harness);
        Assert.Equal(StravaRateUsage.SingletonId, row.Id);
        Assert.Equal((5, 20), (row.Limit15Minutes, row.LimitDay));
        Assert.Equal((2, 2), (row.Usage15Minutes, row.UsageDay));
        Assert.Equal(new DateTimeOffset(2026, 3, 10, 10, 0, 0, TimeSpan.Zero), row.WindowStart);
        Assert.Null(row.PausedUntil);
    }

    [Fact]
    public async Task WithoutHeaders_TheFallbackLimitPausesUntilTheNextQuarterHour_ThenResumes()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();
        var limiter = scope.Limiter();

        for (var i = 0; i < 4; i++)
        {
            await limiter.EnsureAvailableAsync();
            await limiter.RecordResponseAsync(null, tooManyRequests: false);
        }

        await limiter.EnsureAvailableAsync();                                   // 4 su 5: si puo' ancora
        await limiter.RecordResponseAsync(null, tooManyRequests: false);        // 5 su 5: limite raggiunto

        Assert.Equal(Quarter, (await AssertPausedAsync(limiter)).ResetAt);
        Assert.Equal(Quarter, await limiter.GetPausedUntilAsync());

        harness.Clock.Advance(Quarter - harness.Clock.GetUtcNow() - TimeSpan.FromSeconds(1));
        await AssertPausedAsync(limiter);

        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        await limiter.EnsureAvailableAsync();                                   // nuova finestra: si riparte
        Assert.Null(await limiter.GetPausedUntilAsync());
        await limiter.RecordResponseAsync(null, tooManyRequests: false);
        Assert.Equal(1, (await RowAsync(harness)).Usage15Minutes);
        Assert.Equal(6, (await RowAsync(harness)).UsageDay);
    }

    [Fact]
    public async Task Headers_OverrideTheFallbackValues()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();

        await scope.Limiter().RecordResponseAsync(new StravaRateLimitHeaders(100, 1000, 40, 300), tooManyRequests: false);

        var row = await RowAsync(harness);
        Assert.Equal((100, 1000, 40, 300), (row.Limit15Minutes, row.LimitDay, row.Usage15Minutes, row.UsageDay));
        Assert.Null(row.PausedUntil);
        await scope.Limiter().EnsureAvailableAsync();   // con il fallback (5) sarebbe gia' in pausa
    }

    [Fact]
    public async Task HeadersAtTheQuarterLimit_PauseUntilTheNextQuarterHour()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();
        var limiter = scope.Limiter();

        await limiter.RecordResponseAsync(new StravaRateLimitHeaders(100, 1000, 100, 300), tooManyRequests: false);

        Assert.Equal(Quarter, (await AssertPausedAsync(limiter)).ResetAt);
        Assert.Equal(Quarter, (await RowAsync(harness)).PausedUntil);
        harness.Clock.Advance(TimeSpan.FromMinutes(8));
        await limiter.EnsureAvailableAsync();
    }

    [Fact]
    public async Task HeadersAtTheDailyLimit_PauseUntilUtcMidnight()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();
        var limiter = scope.Limiter();

        await limiter.RecordResponseAsync(new StravaRateLimitHeaders(100, 1000, 10, 1000), tooManyRequests: false);

        Assert.Equal(Midnight, (await AssertPausedAsync(limiter)).ResetAt);
        harness.Clock.Advance(TimeSpan.FromHours(1));   // una nuova finestra di 15 minuti non basta: il limite e' giornaliero
        await AssertPausedAsync(limiter);
        harness.Clock.Advance(Midnight - harness.Clock.GetUtcNow());
        await limiter.EnsureAvailableAsync();

        await limiter.RecordResponseAsync(null, tooManyRequests: false);
        Assert.Equal(1, (await RowAsync(harness)).UsageDay);   // il conteggio giornaliero riparte da zero
    }

    [Fact]
    public async Task TooManyRequests_PausesUntilTheNextQuarterHour_EvenWithoutHeaders()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();
        var limiter = scope.Limiter();

        await limiter.RecordResponseAsync(null, tooManyRequests: true);

        Assert.Equal(Quarter, (await AssertPausedAsync(limiter)).ResetAt);
        harness.Clock.Advance(Quarter - harness.Clock.GetUtcNow());
        await limiter.EnsureAvailableAsync();
    }

    [Fact]
    public async Task TooManyRequests_WithTheDailyLimitExhausted_PausesUntilMidnight()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();
        var limiter = scope.Limiter();

        await limiter.RecordResponseAsync(new StravaRateLimitHeaders(100, 1000, 10, 1000), tooManyRequests: true);

        Assert.Equal(Midnight, (await AssertPausedAsync(limiter)).ResetAt);
    }

    [Fact]
    public async Task TheDailyCountRestartsAtMidnight_AndTheQuarterCountAtTheNextWindow()
    {
        await using var harness = await HarnessAsync(start: new DateTimeOffset(2026, 3, 10, 23, 50, 0, TimeSpan.Zero));
        await using var scope = harness.NewScope();
        var limiter = scope.Limiter();
        await limiter.RecordResponseAsync(new StravaRateLimitHeaders(100, 1000, 40, 900), tooManyRequests: false);

        harness.Clock.Advance(TimeSpan.FromMinutes(11));   // 00:01 del giorno dopo
        await limiter.RecordResponseAsync(null, tooManyRequests: false);

        var row = await RowAsync(harness);
        Assert.Equal((1, 1), (row.Usage15Minutes, row.UsageDay));
        Assert.Equal(new DateTimeOffset(2026, 3, 11, 0, 0, 0, TimeSpan.Zero), row.WindowStart);
    }

    [Fact]
    public async Task ThePauseSurvivesASimulatedRestart()
    {
        await using (var first = await HarnessAsync())
        {
            await using var scope = first.NewScope();
            await scope.Limiter().RecordResponseAsync(null, tooManyRequests: true);
        }

        await using var second = await HarnessAsync(reset: false);   // nuovi servizi, stesso database, stesso istante
        await using var restarted = second.NewScope();

        Assert.Equal(Quarter, (await AssertPausedAsync(restarted.Limiter())).ResetAt);
        second.Clock.Advance(TimeSpan.FromMinutes(8));
        await restarted.Limiter().EnsureAvailableAsync();
    }

    [Theory]
    [InlineData("100,1000", "45,300", 100, 1000, 45, 300)]
    [InlineData(" 200 , 2000 ", " 3 , 4 ", 200, 2000, 3, 4)]
    public void Parse_ReadsTheTwoValuesOfEachHeader(string limit, string usage, int limit15, int limitDay, int usage15, int usageDay) =>
        Assert.Equal(new StravaRateLimitHeaders(limit15, limitDay, usage15, usageDay), StravaRateLimitHeaders.Parse(limit, usage));

    [Theory]
    [InlineData(null, null)]
    [InlineData("100,1000", null)]
    [InlineData(null, "1,2")]
    [InlineData("", "")]
    [InlineData("abc", "1,2")]
    [InlineData("100", "1,2")]
    [InlineData("100,1000,5", "1,2")]
    [InlineData("100,1000", "-1,2")]
    [InlineData("0,1000", "1,2")]
    [InlineData("100,1000", "x,y")]
    [InlineData("99999999999,1000", "1,2")]
    public void Parse_RejectsMissingOrMalformedHeaders(string? limit, string? usage) =>
        Assert.Null(StravaRateLimitHeaders.Parse(limit, usage));

    [Fact]
    public async Task RateLimitedHandler_PausesTheQueueAtTheLimit_WithoutLosingOrFailingJobs_AndResumesAfterTheReset()
    {
        var probe = new WorkerProbe();
        await using var harness = await SyncHarness.CreateAsync(
            db,
            SyncHarness.Settings(
                ("Strava:RateLimit:Per15Minutes", "3"), ("Strava:RateLimit:PerDay", "100"), ("Sync:Enabled", "true"), ("Sync:MaxAttempts", "2")),
            services =>
            {
                services.AddSingleton(probe);
                services.AddScoped<ISyncJobHandler, RateLimitedProbeHandler>();
            });
        var worker = ActivatorUtilities.CreateInstance<JobWorker>(harness.Services);
        var ids = new List<Guid>();
        await using (var scope = harness.NewScope())
        {
            for (var i = 0; i < 5; i++)
            {
                ids.Add((await scope.Queue().EnqueueAsync(new NewSyncJob(ProbeHandler.TestKind, "{}", SyncJobPriority.Low)))!.Value);
                harness.Clock.Advance(TimeSpan.FromMilliseconds(1));   // ordine di arrivo stabile
            }
        }

        // Tre lavori passano (3 richieste su 3); il quarto e il quinto trovano il limite raggiunto e vanno in pausa fino al reset.
        for (var i = 0; i < 5; i++)
        {
            Assert.True(await worker.RunOnceAsync());
        }

        Assert.Equal(3, probe.Handled.Count);
        var paused = await harness.AllJobsAsync();
        Assert.Equal(3, paused.Count(j => j.State == SyncJobStates.Succeeded));
        Assert.Equal(2, paused.Count(j => j.State == SyncJobStates.Queued));
        Assert.All(paused.Where(j => j.State == SyncJobStates.Queued), j => Assert.Equal(0, j.Attempts));   // nessun tentativo consumato
        Assert.False(await worker.RunOnceAsync());                                                          // in pausa: nulla da prendere

        // Dopo il reset il limitatore riparte e i due lavori restanti si completano.
        harness.Clock.Advance(Quarter - harness.Clock.GetUtcNow());
        Assert.True(await worker.RunOnceAsync());
        Assert.True(await worker.RunOnceAsync());

        Assert.All(await harness.AllJobsAsync(), j => Assert.Equal(SyncJobStates.Succeeded, j.State));
        Assert.Equal(5, probe.Handled.Count);
        Assert.Equal(ids.OrderBy(i => i), probe.Handled.OrderBy(i => i));
    }
}
