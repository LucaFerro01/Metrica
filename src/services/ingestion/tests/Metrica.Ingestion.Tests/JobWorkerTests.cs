using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Metrica.Ingestion.Jobs;
using Metrica.TestInfrastructure;

namespace Metrica.Ingestion.Tests;

/// <summary>Cio' che i gestori di prova hanno visto e cio' che l'hook di fine lavoro ha ricevuto (condiviso tra gli ambiti).</summary>
internal sealed class WorkerProbe
{
    public ConcurrentQueue<Guid> Handled { get; } = new();

    public ConcurrentQueue<(Guid JobId, JobFinish Finish)> Finished { get; } = new();

    public Func<SyncJob, Task<JobResult>> Behaviour { get; set; } = _ => Task.FromResult(JobResult.Succeeded(JobDetails.Published));

    public Func<SyncJob, JobFinish, Task>? OnFinished { get; set; }
}

internal sealed class ProbeHandler(WorkerProbe probe) : ISyncJobHandler
{
    public const string TestKind = "test_job";

    public string Kind => TestKind;

    public Task<JobResult> HandleAsync(SyncJob job, CancellationToken cancellationToken)
    {
        probe.Handled.Enqueue(job.Id);
        return probe.Behaviour(job);
    }
}

internal sealed class ProbeLifecycle(WorkerProbe probe) : IJobLifecycle
{
    public async Task OnFinishedAsync(SyncJob job, JobFinish finish, CancellationToken cancellationToken)
    {
        probe.Finished.Enqueue((job.Id, finish));
        if (probe.OnFinished is { } hook)
        {
            await hook(job, finish);
        }
    }
}

/// <summary>JobWorker (T07, DEC-006, DEC-018): esiti dei gestori, tentativi, pausa per i limiti, hook di fine lavoro, privacy dei log.</summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Jobs")]
public sealed class JobWorkerTests(TimescaleFixture db)
{
    private static readonly IReadOnlyDictionary<string, string?> Defaults = SyncHarness.Settings(
        ("Sync:Enabled", "true"),
        ("Sync:LeaseSeconds", "120"),
        ("Sync:MaxAttempts", "3"),
        ("Sync:BackoffBaseSeconds", "10"),
        ("Sync:BackoffMaxSeconds", "100"));

    private async Task<(SyncHarness Harness, WorkerProbe Probe, JobWorker Worker)> StartAsync(
        IReadOnlyDictionary<string, string?>? settings = null, LogCapture? logs = null)
    {
        var probe = new WorkerProbe();
        var harness = await SyncHarness.CreateAsync(
            db,
            settings ?? Defaults,
            services =>
            {
                services.AddSingleton(probe);
                services.AddScoped<ISyncJobHandler, ProbeHandler>();
                services.AddScoped<IJobLifecycle, ProbeLifecycle>();
            },
            logs);
        return (harness, probe, ActivatorUtilities.CreateInstance<JobWorker>(harness.Services));
    }

    private static NewSyncJob Job(string kind = ProbeHandler.TestKind, short priority = SyncJobPriority.Low, Guid? userId = null, string payload = "{}") =>
        new(kind, payload, priority, userId);

    private static async Task<Guid> EnqueueAsync(SyncHarness harness, NewSyncJob job)
    {
        await using var scope = harness.NewScope();
        return (await scope.Queue().EnqueueAsync(job))!.Value;
    }

    [Fact]
    public async Task SuccessfulJob_IsClosedAsSucceeded_AndTheHookReceivesTheDetailOnce()
    {
        var (harness, probe, worker) = await StartAsync();
        await using var _ = harness;
        var id = await EnqueueAsync(harness, Job());

        Assert.True(await worker.RunOnceAsync());

        Assert.Equal(SyncJobStates.Succeeded, (await harness.JobAsync(id)).State);
        var (finishedId, finish) = Assert.Single(probe.Finished);
        Assert.Equal(id, finishedId);
        Assert.Equal(new JobFinish.Succeeded(JobDetails.Published), finish);
        Assert.False(await worker.RunOnceAsync());   // coda vuota
    }

    [Fact]
    public async Task SkippedImport_ReportsTheSkippedDetailToTheHook()
    {
        var (harness, probe, worker) = await StartAsync();
        await using var _ = harness;
        probe.Behaviour = _ => Task.FromResult(JobResult.Succeeded(JobDetails.Skipped));
        await EnqueueAsync(harness, Job());

        await worker.RunOnceAsync();

        Assert.Equal(new JobFinish.Succeeded("skipped"), Assert.Single(probe.Finished).Finish);
    }

    [Fact]
    public async Task CancelledOutcome_ClosesTheJobAsCancelled_AndNotifiesTheHook()
    {
        var (harness, probe, worker) = await StartAsync();
        await using var _ = harness;
        probe.Behaviour = _ => Task.FromResult(JobResult.Cancelled());
        var id = await EnqueueAsync(harness, Job());

        await worker.RunOnceAsync();

        Assert.Equal(SyncJobStates.Cancelled, (await harness.JobAsync(id)).State);
        Assert.Equal(new JobFinish.Cancelled(), Assert.Single(probe.Finished).Finish);
    }

    [Fact]
    public async Task FailingHandler_ConsumesAttempts_WithBackoff_AndTheHookRunsOnlyAtTheFinalFailure()
    {
        var (harness, probe, worker) = await StartAsync();
        await using var _ = harness;
        probe.Behaviour = _ => throw new TimeoutException("dettaglio che non deve finire altrove");
        var id = await EnqueueAsync(harness, Job());

        // Tentativo 1 e 2: torna in coda con backoff 10 s e 20 s; l'hook NON e' chiamato (non e' una chiusura definitiva).
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            Assert.True(await worker.RunOnceAsync());
            var row = await harness.JobAsync(id);
            Assert.Equal(SyncJobStates.Queued, row.State);
            Assert.Equal(attempt, row.Attempts);
            Assert.Equal("TimeoutException", row.LastErrorCode);   // solo il tipo, mai il messaggio
            Assert.Equal(harness.Clock.GetUtcNow().AddSeconds(10 * (1 << (attempt - 1))), row.NextAttemptAt);
            Assert.False(await worker.RunOnceAsync());              // in attesa del backoff
            Assert.Empty(probe.Finished);
            harness.Clock.Advance(TimeSpan.FromSeconds(10 * (1 << (attempt - 1))));
        }

        Assert.True(await worker.RunOnceAsync());   // tentativo 3 = massimo

        var failed = await harness.JobAsync(id);
        Assert.Equal(SyncJobStates.Failed, failed.State);
        Assert.Equal(3, failed.Attempts);
        Assert.Equal(new JobFinish.FailedPermanently(), Assert.Single(probe.Finished).Finish);
        Assert.Equal(3, probe.Handled.Count);
    }

    [Fact]
    public async Task RateLimitedHandler_PausesTheJobUntilTheReset_WithoutConsumingAnAttempt_EvenRepeatedly()
    {
        var (harness, probe, worker) = await StartAsync();
        await using var _ = harness;
        var reset = harness.Clock.GetUtcNow().AddMinutes(8);
        probe.Behaviour = _ => throw new StravaRateLimitedException(reset);
        var id = await EnqueueAsync(harness, Job());

        // Piu' volte di MaxAttempts: il lavoro non puo' fallire per colpa dei limiti.
        for (var round = 0; round < 5; round++)
        {
            Assert.True(await worker.RunOnceAsync());
            var row = await harness.JobAsync(id);
            Assert.Equal(SyncJobStates.Queued, row.State);
            Assert.Equal(0, row.Attempts);
            Assert.Equal(reset, row.NextAttemptAt);
            Assert.Null(row.LastErrorCode);
            Assert.False(await worker.RunOnceAsync());   // fino al reset non si riprende
            harness.Clock.Advance(reset - harness.Clock.GetUtcNow());
            reset = harness.Clock.GetUtcNow().AddMinutes(8);
        }

        Assert.Empty(probe.Finished);   // nessuna chiusura definitiva

        probe.Behaviour = _ => Task.FromResult(JobResult.Succeeded(JobDetails.Published));
        harness.Clock.Advance(TimeSpan.FromMinutes(8));
        Assert.True(await worker.RunOnceAsync());
        Assert.Equal(SyncJobStates.Succeeded, (await harness.JobAsync(id)).State);
    }

    [Fact]
    public async Task UnknownKind_FailsImmediately_WithAFixedCode_AndNotifiesTheHook()
    {
        var (harness, probe, worker) = await StartAsync();
        await using var _ = harness;
        var id = await EnqueueAsync(harness, Job(kind: "tipo_inesistente"));

        Assert.True(await worker.RunOnceAsync());

        var row = await harness.JobAsync(id);
        Assert.Equal(SyncJobStates.Failed, row.State);
        Assert.Equal("unknown-kind", row.LastErrorCode);
        Assert.Equal(new JobFinish.FailedPermanently(), Assert.Single(probe.Finished).Finish);
        Assert.Empty(probe.Handled);
    }

    [Fact]
    public async Task ExpiredLeaseBeyondTheMaxAttempts_FailsWithoutRunningTheHandlerAgain()
    {
        var settings = SyncHarness.Settings(("Sync:Enabled", "true"), ("Sync:LeaseSeconds", "60"), ("Sync:MaxAttempts", "1"));
        var (harness, probe, worker) = await StartAsync(settings);
        await using var _ = harness;
        var id = await EnqueueAsync(harness, Job());
        await using (var scope = harness.NewScope())
        {
            Assert.NotNull(await scope.Queue().LeaseAsync());   // un worker prende il lavoro e "muore": tentativo 1 consumato
        }

        harness.Clock.Advance(TimeSpan.FromSeconds(61));
        Assert.True(await worker.RunOnceAsync());

        var row = await harness.JobAsync(id);
        Assert.Equal(SyncJobStates.Failed, row.State);
        Assert.Equal("attempts-exhausted", row.LastErrorCode);
        Assert.Empty(probe.Handled);
        Assert.Equal(new JobFinish.FailedPermanently(), Assert.Single(probe.Finished).Finish);
    }

    [Fact]
    public async Task HighPriorityJobs_AreHandledBeforeTheBackfill()
    {
        var (harness, probe, worker) = await StartAsync();
        await using var _ = harness;
        var backfill = await EnqueueAsync(harness, Job(priority: SyncJobPriority.Low));
        var webhook = await EnqueueAsync(harness, Job(priority: SyncJobPriority.High));

        await worker.RunOnceAsync();
        await worker.RunOnceAsync();

        Assert.Equal([webhook, backfill], probe.Handled.ToArray());
    }

    [Fact]
    public async Task HookRunsInTheSameTransactionAsTheClosing_IfItThrowsTheJobStaysInProgress()
    {
        var (harness, probe, worker) = await StartAsync();
        await using var _ = harness;
        var states = new List<string>();
        probe.OnFinished = async (job, finish) =>
        {
            // Dentro la transazione la chiusura e' gia' scritta per il chiamante, ma non ancora per gli altri.
            states.Add((await harness.JobAsync(job.Id)).State);
            throw new InvalidOperationException("hook rotto");
        };
        var id = await EnqueueAsync(harness, Job());

        Assert.True(await worker.RunOnceAsync());   // l'errore dell'hook non esce dal worker

        Assert.Equal([SyncJobStates.Running], states);                          // gli altri vedono ancora il lavoro in corso
        Assert.Equal(SyncJobStates.Running, (await harness.JobAsync(id)).State);   // chiusura annullata con l'hook

        // Alla scadenza del lease il lavoro viene ripreso (tentativo 2) e, se l'hook funziona, si chiude.
        probe.OnFinished = null;
        harness.Clock.Advance(TimeSpan.FromSeconds(121));
        Assert.True(await worker.RunOnceAsync());
        Assert.Equal(SyncJobStates.Succeeded, (await harness.JobAsync(id)).State);
    }

    [Fact]
    public async Task JobCancelledWhileRunning_IsNotClosedAsSucceeded_AndTheHookIsNotCalled()
    {
        var (harness, probe, worker) = await StartAsync();
        await using var _ = harness;
        var user = Guid.NewGuid();
        probe.Behaviour = async job =>
        {
            await using var scope = harness.NewScope();
            await scope.Queue().CancelForUserAsync(user);   // l'utente si scollega mentre il lavoro gira
            return JobResult.Succeeded(JobDetails.Published);
        };
        var id = await EnqueueAsync(harness, Job(userId: user));

        Assert.True(await worker.RunOnceAsync());

        Assert.Equal(SyncJobStates.Cancelled, (await harness.JobAsync(id)).State);
        Assert.Empty(probe.Finished);
    }

    [Fact]
    public async Task LeaseIsRenewedWhileAHandlerRunsLongerThanTheLease()
    {
        var settings = SyncHarness.Settings(("Sync:Enabled", "true"), ("Sync:LeaseSeconds", "3"));
        var (harness, probe, worker) = await StartAsync(settings);
        await using var _ = harness;
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        probe.Behaviour = async _ =>
        {
            started.TrySetResult();
            await release.Task;
            return JobResult.Succeeded();
        };
        var id = await EnqueueAsync(harness, Job());

        var run = worker.RunOnceAsync();
        await started.Task;
        var firstLock = (await harness.JobAsync(id)).LockedUntil!.Value;

        // Il lease dura 3 s e il rinnovo parte ogni secondo: senza rinnovo, dopo qualche secondo il tempo manuale (che avanza
        // solo se lo decide il test) non basterebbe a dimostrarlo, quindi si fa avanzare l'orologio e si attende il rinnovo.
        harness.Clock.Advance(TimeSpan.FromSeconds(2));
        await Eventually.AssertAsync(
            async () => (await harness.JobAsync(id)).LockedUntil > firstLock, TimeSpan.FromSeconds(10), "il worker deve rinnovare il lease");

        release.SetResult();
        Assert.True(await run);
        Assert.Equal(SyncJobStates.Succeeded, (await harness.JobAsync(id)).State);
    }

    [Fact]
    public async Task Logs_NeverContainThePayload_ThePayloadSecretsOrTheExceptionMessage()
    {
        var logs = new LogCapture();
        var (harness, probe, worker) = await StartAsync(logs: logs);
        await using var _ = harness;
        var user = Guid.NewGuid();
        probe.Behaviour = _ => throw new InvalidOperationException("TOKEN-SEGRETO-ABC https://www.strava.com/api/v3/athlete?access_token=XYZ");
        var payload = """{"stravaToken":"PAYLOAD-SEGRETO-123","name":"Corsa al parco di Mario"}""";
        await EnqueueAsync(harness, Job(userId: user, payload: payload));
        await EnqueueAsync(harness, Job(kind: "tipo_inesistente", userId: user, payload: payload));

        await worker.RunOnceAsync();
        await worker.RunOnceAsync();

        Assert.NotEmpty(logs.Entries);   // qualcosa e' stato scritto (altrimenti il controllo sarebbe vuoto)
        foreach (var text in logs.AllText)
        {
            Assert.DoesNotContain("TOKEN-SEGRETO-ABC", text);
            Assert.DoesNotContain("access_token", text);
            Assert.DoesNotContain("strava.com", text);
            Assert.DoesNotContain("PAYLOAD-SEGRETO-123", text);
            Assert.DoesNotContain("Corsa al parco", text);
            Assert.DoesNotContain(user.ToString(), text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task RateLimitedJob_SupersededByAQueuedTwin_IsClosedCancelled_AndTheHookIsNotified()
    {
        var (harness, probe, worker) = await StartAsync();
        await using var _ = harness;
        var user = Guid.NewGuid();
        probe.Behaviour = async job =>
        {
            await using var scope = harness.NewScope();   // lo stesso compito viene riaccodato mentre il primo gira
            await scope.Queue().EnqueueAsync(new NewSyncJob(ProbeHandler.TestKind, "{}", SyncJobPriority.Low, user, null, "activity:42"));
            throw new StravaRateLimitedException(harness.Clock.GetUtcNow().AddMinutes(5));
        };
        var id = (await EnqueueWithKeyAsync(harness, user, "activity:42"));

        Assert.True(await worker.RunOnceAsync());

        var row = await harness.JobAsync(id);
        Assert.Equal(SyncJobStates.Cancelled, row.State);
        Assert.Equal("superseded", row.LastErrorCode);
        var (finishedId, finish) = Assert.Single(probe.Finished);   // chiusura definitiva: l'hook e' chiamato, una volta
        Assert.Equal(id, finishedId);
        Assert.Equal(new JobFinish.Cancelled(), finish);
        Assert.Equal(1, (await harness.AllJobsAsync()).Count(j => j.State == SyncJobStates.Queued));   // il gemello resta in coda
    }

    [Fact]
    public async Task FailingJob_SupersededByAQueuedTwin_IsClosedCancelled_AndTheHookIsNotified()
    {
        var (harness, probe, worker) = await StartAsync();
        await using var _ = harness;
        var user = Guid.NewGuid();
        probe.Behaviour = async job =>
        {
            await using var scope = harness.NewScope();
            await scope.Queue().EnqueueAsync(new NewSyncJob(ProbeHandler.TestKind, "{}", SyncJobPriority.Low, user, null, "activity:43"));
            throw new TimeoutException();
        };
        var id = await EnqueueWithKeyAsync(harness, user, "activity:43");

        await worker.RunOnceAsync();

        Assert.Equal(SyncJobStates.Cancelled, (await harness.JobAsync(id)).State);
        Assert.Equal(new JobFinish.Cancelled(), Assert.Single(probe.Finished).Finish);
    }

    [Fact]
    public async Task ShutdownDuringTheHandler_DoesNotLeaveAFinishedJobOpen_AndTheHookRuns()
    {
        var (harness, probe, worker) = await StartAsync();
        await using var _ = harness;
        using var stop = new CancellationTokenSource();
        probe.Behaviour = _ =>
        {
            stop.Cancel();   // l'arresto arriva quando il lavoro e' gia' finito con successo
            return Task.FromResult(JobResult.Succeeded(JobDetails.Published));
        };
        var id = await EnqueueAsync(harness, Job());

        Assert.True(await worker.RunOnceAsync(stop.Token));

        Assert.Equal(SyncJobStates.Succeeded, (await harness.JobAsync(id)).State);
        Assert.Equal(new JobFinish.Succeeded(JobDetails.Published), Assert.Single(probe.Finished).Finish);
    }

    [Fact]
    public async Task RateLimitReset_AlreadyPassed_IsDeferredByAMinimumDelay_WithoutConsumingTheAttempt()
    {
        var settings = SyncHarness.Settings(("Sync:Enabled", "true"), ("Sync:PollIntervalMs", "500"));
        var (harness, probe, worker) = await StartAsync(settings);
        await using var _ = harness;
        probe.Behaviour = _ => throw new StravaRateLimitedException(harness.Clock.GetUtcNow().AddSeconds(-10));   // reset nel passato
        var id = await EnqueueAsync(harness, Job());
        var now = harness.Clock.GetUtcNow();

        Assert.True(await worker.RunOnceAsync());

        var row = await harness.JobAsync(id);
        Assert.Equal(SyncJobStates.Queued, row.State);
        Assert.Equal(0, row.Attempts);
        Assert.Equal(now.AddMilliseconds(500), row.NextAttemptAt);   // niente ciclo stretto
        Assert.False(await worker.RunOnceAsync());                    // subito dopo non e' ancora prenotabile
        harness.Clock.Advance(TimeSpan.FromMilliseconds(500));
        Assert.True(await worker.RunOnceAsync());
    }

    private static async Task<Guid> EnqueueWithKeyAsync(SyncHarness harness, Guid user, string key)
    {
        await using var scope = harness.NewScope();
        return (await scope.Queue().EnqueueAsync(new NewSyncJob(ProbeHandler.TestKind, "{}", SyncJobPriority.Low, user, null, key)))!.Value;
    }
}
