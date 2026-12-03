using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Metrica.Ingestion.Jobs;
using Metrica.TestInfrastructure;

namespace Metrica.Ingestion.Tests;

/// <summary>Coda durevole dei lavori (T07, DEC-006): lease, deduplica, backoff, priorita', annullamento, riavvio.</summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Jobs")]
public sealed class SyncJobQueueTests(TimescaleFixture db)
{
    private static readonly IReadOnlyDictionary<string, string?> Defaults = SyncHarness.Settings(
        ("Sync:LeaseSeconds", "120"),
        ("Sync:MaxAttempts", "3"),
        ("Sync:BackoffBaseSeconds", "10"),
        ("Sync:BackoffMaxSeconds", "25"));

    private Task<SyncHarness> HarnessAsync(IReadOnlyDictionary<string, string?>? settings = null, bool reset = true) =>
        SyncHarness.CreateAsync(db, settings ?? Defaults, reset: reset);

    private static NewSyncJob Job(
        string kind = "activity_fetch", short priority = SyncJobPriority.Low, Guid? userId = null, string? dedup = null, DateTimeOffset? notBefore = null) =>
        new(kind, "{}", priority, userId, null, dedup, notBefore);

    [Fact]
    public async Task EnqueueThenLease_ReturnsTheJobRunning_WithALeaseAndOneAttempt()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();
        var queue = scope.Queue();
        var userId = Guid.NewGuid();

        var id = await queue.EnqueueAsync(Job(userId: userId));
        var leased = await queue.LeaseAsync();

        Assert.NotNull(id);
        Assert.NotNull(leased);
        Assert.Equal(id, leased.Id);
        Assert.Equal(SyncJobStates.Running, leased.State);
        Assert.Equal(1, leased.Attempts);
        Assert.Equal(userId, leased.UserId);
        Assert.Equal(harness.Clock.GetUtcNow().AddSeconds(120), leased.LockedUntil);
        Assert.Null(await queue.LeaseAsync());   // nulla di altro in coda
        Assert.Equal(SyncJobStates.Running, (await harness.JobAsync(id.Value)).State);
    }

    [Fact]
    public async Task Enqueue_WithTheSameDedupKeyWhileQueued_IsIgnored()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();
        var queue = scope.Queue();

        var first = await queue.EnqueueAsync(Job(dedup: "activity:1"));
        var second = await queue.EnqueueAsync(Job(dedup: "activity:1"));
        var other = await queue.EnqueueAsync(Job(dedup: "activity:2"));

        Assert.NotNull(first);
        Assert.Null(second);
        Assert.NotNull(other);
        Assert.Equal(2, (await harness.AllJobsAsync()).Count);
    }

    [Fact]
    public async Task Enqueue_WithTheSameDedupKeyWhileTheOtherIsRunning_IsAccepted()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();
        var queue = scope.Queue();

        var first = await queue.EnqueueAsync(Job(dedup: "activity:1"));
        var leased = await queue.LeaseAsync();
        var second = await queue.EnqueueAsync(Job(dedup: "activity:1"));
        var third = await queue.EnqueueAsync(Job(dedup: "activity:1"));   // ora ce n'e' uno in coda: ignorato

        Assert.Equal(first, leased!.Id);
        Assert.NotNull(second);
        Assert.NotEqual(first, second);
        Assert.Null(third);
    }

    [Fact]
    public async Task Enqueue_WithTheSameDedupKeyAfterTheOtherFinished_IsAccepted()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();
        var queue = scope.Queue();

        await queue.EnqueueAsync(Job(dedup: "activity:1"));
        Assert.True(await queue.CompleteAsync((await queue.LeaseAsync())!));

        Assert.NotNull(await queue.EnqueueAsync(Job(dedup: "activity:1")));
    }

    [Fact]
    public async Task Enqueue_WithoutDedupKey_AlwaysQueues()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();
        var queue = scope.Queue();

        Assert.NotNull(await queue.EnqueueAsync(Job()));
        Assert.NotNull(await queue.EnqueueAsync(Job()));
        Assert.Equal(2, (await harness.AllJobsAsync()).Count);
    }

    [Fact]
    public async Task Enqueue_InsideATransaction_FollowsItsFate()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();
        var queue = scope.Queue();
        var context = scope.ServiceProvider.GetRequiredService<IngestionDbContext>();

        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            Assert.NotNull(await queue.EnqueueAsync(Job()));
            await transaction.RollbackAsync();
        }

        Assert.Empty(await harness.AllJobsAsync());

        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            Assert.NotNull(await queue.EnqueueAsync(Job()));
            await transaction.CommitAsync();
        }

        Assert.Single(await harness.AllJobsAsync());
    }

    [Fact]
    public async Task Lease_TwoConcurrentWorkers_NeverTakeTheSameJob()
    {
        await using var harness = await HarnessAsync();
        await using (var scope = harness.NewScope())
        {
            for (var i = 0; i < 40; i++)
            {
                await scope.Queue().EnqueueAsync(Job(dedup: $"activity:{i}"));
            }
        }

        async Task<List<Guid>> DrainAsync()
        {
            await using var scope = harness.NewScope();
            var queue = scope.Queue();
            var taken = new List<Guid>();
            while (await queue.LeaseAsync() is { } job)
            {
                taken.Add(job.Id);
                await Task.Yield();
            }

            return taken;
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(DrainAsync)));
        var all = results.SelectMany(r => r).ToList();

        Assert.Equal(40, all.Count);
        Assert.Equal(40, all.Distinct().Count());   // nessun lavoro prenotato due volte
        Assert.All(await harness.AllJobsAsync(), j => Assert.Equal(1, j.Attempts));
    }

    [Fact]
    public async Task Lease_AJobLeasedAndNotCompleted_ComesBackWhenTheLeaseExpires()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();
        var queue = scope.Queue();
        await queue.EnqueueAsync(Job());

        var first = await queue.LeaseAsync();
        harness.Clock.Advance(TimeSpan.FromSeconds(119));
        Assert.Null(await queue.LeaseAsync());   // lease ancora valido

        harness.Clock.Advance(TimeSpan.FromSeconds(2));
        var again = await queue.LeaseAsync();

        Assert.NotNull(again);
        Assert.Equal(first!.Id, again.Id);
        Assert.Equal(2, again.Attempts);   // la prenotazione scaduta ha consumato un tentativo
        Assert.Equal(harness.Clock.GetUtcNow().AddSeconds(120), again.LockedUntil);
    }

    [Fact]
    public async Task Lease_RespectsNextAttemptAt()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();
        var queue = scope.Queue();
        await queue.EnqueueAsync(Job(notBefore: harness.Clock.GetUtcNow().AddMinutes(5)));

        Assert.Null(await queue.LeaseAsync());
        harness.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.NotNull(await queue.LeaseAsync());
    }

    [Fact]
    public async Task Lease_HighPriorityGoesFirst_ThenTheOldestDueJob()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();
        var queue = scope.Queue();
        var now = harness.Clock.GetUtcNow();

        var lowOlder = await queue.EnqueueAsync(Job("activity_fetch", SyncJobPriority.Low, notBefore: now.AddSeconds(-30)));
        var lowNewer = await queue.EnqueueAsync(Job("activity_fetch", SyncJobPriority.Low, notBefore: now.AddSeconds(-10)));
        var high = await queue.EnqueueAsync(Job("webhook_event", SyncJobPriority.High, notBefore: now.AddSeconds(-5)));

        Assert.Equal(high, (await queue.LeaseAsync())!.Id);
        Assert.Equal(lowOlder, (await queue.LeaseAsync())!.Id);
        Assert.Equal(lowNewer, (await queue.LeaseAsync())!.Id);
    }

    [Fact]
    public async Task Renew_ExtendsTheLease_SoTheJobIsNotTakenWhileTheHandlerWorks()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();
        var queue = scope.Queue();
        await queue.EnqueueAsync(Job());
        var job = (await queue.LeaseAsync())!;

        harness.Clock.Advance(TimeSpan.FromSeconds(100));
        Assert.True(await queue.RenewAsync(job));
        harness.Clock.Advance(TimeSpan.FromSeconds(100));   // 200 s dopo la prenotazione: scaduta senza il rinnovo

        Assert.Null(await queue.LeaseAsync());
        Assert.Equal(harness.Clock.GetUtcNow().AddSeconds(20), (await harness.JobAsync(job.Id)).LockedUntil);
    }

    [Fact]
    public async Task Complete_ClosesTheJob_AndClearsTheLease()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();
        var queue = scope.Queue();
        await queue.EnqueueAsync(Job());
        var job = (await queue.LeaseAsync())!;

        Assert.True(await queue.CompleteAsync(job));

        var row = await harness.JobAsync(job.Id);
        Assert.Equal(SyncJobStates.Succeeded, row.State);
        Assert.Null(row.LockedUntil);
        Assert.False(await queue.CompleteAsync(job));   // non e' piu' in corso
    }

    [Fact]
    public async Task Fail_RetriesWithExponentialBackoffCappedAtTheMaximum_ThenFailsAtTheMaxAttempts()
    {
        var settings = SyncHarness.Settings(
            ("Sync:LeaseSeconds", "120"), ("Sync:MaxAttempts", "4"), ("Sync:BackoffBaseSeconds", "10"), ("Sync:BackoffMaxSeconds", "25"));
        await using var harness = await HarnessAsync(settings);
        await using var scope = harness.NewScope();
        var queue = scope.Queue();
        var id = (await queue.EnqueueAsync(Job()))!.Value;

        // Tentativo 1: attesa 10 s; tentativo 2: 20 s; tentativo 3: 40 s ridotti al tetto di 25 s.
        foreach (var (attempt, delay) in new[] { (1, 10), (2, 20), (3, 25) })
        {
            var job = (await queue.LeaseAsync())!;
            Assert.Equal(attempt, job.Attempts);

            Assert.Equal(JobFailResult.WillRetry, await queue.FailAsync(job, "TimeoutException"));

            var row = await harness.JobAsync(id);
            Assert.Equal(SyncJobStates.Queued, row.State);
            Assert.Equal("TimeoutException", row.LastErrorCode);
            Assert.Equal(harness.Clock.GetUtcNow().AddSeconds(delay), row.NextAttemptAt);
            Assert.Null(await queue.LeaseAsync());   // non prima del backoff
            harness.Clock.Advance(TimeSpan.FromSeconds(delay));
        }

        var last = (await queue.LeaseAsync())!;
        Assert.Equal(4, last.Attempts);
        Assert.Equal(JobFailResult.FailedPermanently, await queue.FailAsync(last, "TimeoutException"));

        var failed = await harness.JobAsync(id);
        Assert.Equal(SyncJobStates.Failed, failed.State);
        Assert.Equal("TimeoutException", failed.LastErrorCode);
        Assert.Null(failed.LockedUntil);
        harness.Clock.Advance(TimeSpan.FromDays(1));
        Assert.Null(await queue.LeaseAsync());   // un lavoro fallito non riparte
    }

    [Fact]
    public async Task Fail_FromAWorkerThatLostTheLease_ChangesNothing()
    {
        await using var harness = await HarnessAsync();
        await using var slowScope = harness.NewScope();
        await using var otherScope = harness.NewScope();
        await slowScope.Queue().EnqueueAsync(Job());

        var slow = (await slowScope.Queue().LeaseAsync())!;
        harness.Clock.Advance(TimeSpan.FromSeconds(121));
        var other = (await otherScope.Queue().LeaseAsync())!;   // il lease del primo e' scaduto: il lavoro e' del secondo
        Assert.Equal(2, other.Attempts);

        Assert.Equal(JobFailResult.LeaseLost, await slowScope.Queue().FailAsync(slow, "Boom"));
        Assert.False(await slowScope.Queue().CompleteAsync(slow));
        Assert.False(await slowScope.Queue().RenewAsync(slow));
        Assert.Equal(JobRequeueResult.LeaseLost, await slowScope.Queue().DeferAsync(slow, harness.Clock.GetUtcNow()));

        var row = await harness.JobAsync(slow.Id);
        Assert.Equal(SyncJobStates.Running, row.State);
        Assert.Equal(2, row.Attempts);
        Assert.Null(row.LastErrorCode);
        Assert.True(await otherScope.Queue().CompleteAsync(other));
    }

    [Fact]
    public async Task Defer_PutsTheJobBackInTheQueueWithoutConsumingTheAttempt()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();
        var queue = scope.Queue();
        await queue.EnqueueAsync(Job());
        var job = (await queue.LeaseAsync())!;
        var until = harness.Clock.GetUtcNow().AddMinutes(9);

        Assert.Equal(JobRequeueResult.Requeued, await queue.DeferAsync(job, until));

        var row = await harness.JobAsync(job.Id);
        Assert.Equal(SyncJobStates.Queued, row.State);
        Assert.Equal(0, row.Attempts);
        Assert.Equal(until, row.NextAttemptAt);
        Assert.Null(row.LockedUntil);
        Assert.Null(await queue.LeaseAsync());
        harness.Clock.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(1, (await queue.LeaseAsync())!.Attempts);
    }

    [Fact]
    public async Task Defer_WhenAQueuedJobWithTheSameKeyExists_ClosesTheRunningOneAsSuperseded()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();
        var queue = scope.Queue();
        var first = (await queue.EnqueueAsync(Job(dedup: "activity:7")))!.Value;
        var running = (await queue.LeaseAsync())!;
        var duplicate = (await queue.EnqueueAsync(Job(dedup: "activity:7")))!.Value;   // ammesso: il primo e' running

        Assert.Equal(JobRequeueResult.Superseded, await queue.DeferAsync(running, harness.Clock.GetUtcNow().AddMinutes(1)));

        var row = await harness.JobAsync(first);
        Assert.Equal(SyncJobStates.Cancelled, row.State);
        Assert.Equal("superseded", row.LastErrorCode);
        Assert.Null(row.LockedUntil);
        Assert.Equal(SyncJobStates.Queued, (await harness.JobAsync(duplicate)).State);
    }

    [Fact]
    public async Task Fail_WhenAQueuedJobWithTheSameKeyExists_ReportsSuperseded()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();
        var queue = scope.Queue();
        var first = (await queue.EnqueueAsync(Job(dedup: "activity:8")))!.Value;
        var running = (await queue.LeaseAsync())!;
        await queue.EnqueueAsync(Job(dedup: "activity:8"));

        Assert.Equal(JobFailResult.Superseded, await queue.FailAsync(running, "TimeoutException"));
        Assert.Equal(SyncJobStates.Cancelled, (await harness.JobAsync(first)).State);
    }

    /// <summary>
    /// Corsa deterministica: un accodamento concorrente con la stessa chiave e' scritto ma non ancora confermato, quindi l'EXISTS non lo
    /// vede; la UPDATE di rimessa in coda attende l'indice univoco e, alla conferma, riceve 23505. Il ripiego chiude il lavoro superseded.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Defer_RacingWithAConcurrentEnqueue_FallsBackToSuperseded_EvenInsideATransaction(bool insideTransaction)
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();
        var queue = scope.Queue();
        var context = scope.ServiceProvider.GetRequiredService<IngestionDbContext>();
        var first = (await queue.EnqueueAsync(Job(dedup: "activity:race")))!.Value;
        var running = (await queue.LeaseAsync())!;

        await using var rival = new NpgsqlConnection(db.ConnectionStringFor("ingestion"));
        await rival.OpenAsync();
        await using var rivalTransaction = await rival.BeginTransactionAsync();
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO ingestion.sync_jobs (id, kind, payload, priority, state, attempts, next_attempt_at, dedup_key, created_at)
            VALUES (@id, 'activity_fetch', '{}', 100, 'queued', 0, now(), 'activity:race', now())
            """,
            rival,
            rivalTransaction))
        {
            insert.Parameters.AddWithValue("id", Guid.NewGuid());
            await insert.ExecuteNonQueryAsync();
        }

        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction = insideTransaction ? await context.Database.BeginTransactionAsync() : null;
        var deferring = queue.DeferAsync(running, harness.Clock.GetUtcNow().AddMinutes(1));
        await Task.Delay(500);
        Assert.False(deferring.IsCompleted);   // in attesa dell'inserimento concorrente non ancora confermato

        await rivalTransaction.CommitAsync();
        Assert.Equal(JobRequeueResult.Superseded, await deferring);
        if (transaction is not null)
        {
            await transaction.CommitAsync();   // la transazione del chiamante e' ancora utilizzabile grazie al savepoint
            await transaction.DisposeAsync();
        }

        var row = await harness.JobAsync(first);
        Assert.Equal(SyncJobStates.Cancelled, row.State);
        Assert.Equal("superseded", row.LastErrorCode);
        Assert.Null(row.LockedUntil);
    }

    [Fact]
    public async Task CancelForUser_CancelsQueuedAndRunningJobsOfThatUserOnly_IgnoringJobsWithoutUser()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();
        var queue = scope.Queue();
        var user = Guid.NewGuid();
        var other = Guid.NewGuid();

        var finished = (await queue.EnqueueAsync(Job(userId: user)))!.Value;
        await queue.CompleteAsync(await LeaseSpecificAsync(queue, finished));
        var running = (await queue.EnqueueAsync(Job(userId: user)))!.Value;
        var runningJob = await LeaseSpecificAsync(queue, running);
        var queued1 = (await queue.EnqueueAsync(Job(userId: user)))!.Value;
        var queued2 = (await queue.EnqueueAsync(Job("webhook_event", SyncJobPriority.High, user)))!.Value;
        var othersJob = (await queue.EnqueueAsync(Job(userId: other)))!.Value;
        var noUser = (await queue.EnqueueAsync(Job("housekeeping")))!.Value;

        var cancelled = await queue.CancelForUserAsync(user);

        Assert.Equal(3, cancelled);   // un lavoro in corso e due in coda
        foreach (var id in new[] { running, queued1, queued2 })
        {
            var row = await harness.JobAsync(id);
            Assert.Equal(SyncJobStates.Cancelled, row.State);
            Assert.Null(row.LockedUntil);
        }

        Assert.Equal(SyncJobStates.Queued, (await harness.JobAsync(othersJob)).State);
        Assert.Equal(SyncJobStates.Queued, (await harness.JobAsync(noUser)).State);
        Assert.Equal(SyncJobStates.Succeeded, (await harness.JobAsync(finished)).State);
        Assert.False(await queue.CompleteAsync(runningJob));   // il lavoro in corso annullato non si chiude come riuscito
        Assert.Equal(SyncJobStates.Cancelled, (await harness.JobAsync(running)).State);
        Assert.Equal(0, await queue.CancelForUserAsync(user));
        Assert.Equal(0, await queue.CancelForUserAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task CancelClaimed_ClosesARunningJobAsCancelled()
    {
        await using var harness = await HarnessAsync();
        await using var scope = harness.NewScope();
        var queue = scope.Queue();
        await queue.EnqueueAsync(Job());
        var job = (await queue.LeaseAsync())!;

        Assert.True(await queue.CancelClaimedAsync(job));

        Assert.Equal(SyncJobStates.Cancelled, (await harness.JobAsync(job.Id)).State);
    }

    [Fact]
    public async Task QueueState_SurvivesASimulatedRestart()
    {
        var id = Guid.Empty;
        var user = Guid.NewGuid();
        await using (var first = await HarnessAsync())
        {
            await using var scope = first.NewScope();
            id = (await scope.Queue().EnqueueAsync(Job(userId: user, dedup: "activity:9")))!.Value;
            var leased = await scope.Queue().LeaseAsync();   // il processo "muore" con il lavoro in corso
            Assert.Equal(id, leased!.Id);
        }

        // Nuovo processo (servizi nuovi, nessuna memoria condivisa): dopo la scadenza del lease il lavoro e' di nuovo disponibile.
        await using var second = await SyncHarness.CreateAsync(
            db, Defaults, reset: false, start: new DateTimeOffset(2026, 3, 10, 10, 7, 30, TimeSpan.Zero).AddSeconds(500));
        await using var restarted = second.NewScope();

        var row = await second.JobAsync(id);
        Assert.Equal(user, row.UserId);
        Assert.Equal("activity:9", row.DedupKey);
        var again = await restarted.Queue().LeaseAsync();
        Assert.Equal(id, again!.Id);
        Assert.Equal(2, again.Attempts);
    }

    private static async Task<SyncJob> LeaseSpecificAsync(SyncJobQueue queue, Guid id)
    {
        var job = await queue.LeaseAsync();
        Assert.Equal(id, job!.Id);
        return job;
    }
}
