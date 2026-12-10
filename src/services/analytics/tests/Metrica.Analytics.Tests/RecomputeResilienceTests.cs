using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.SnapshotEvents;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Guasti e riavvii del ricalcolo (REQ-021, REQ-022; DEC-010): guasti dell'infrastruttura ripetuti sulla stessa attivita', conteggio delle non
/// riuscite dopo un riavvio, nuove richieste inserite durante la presa di un lavoro, lavori di versione falliti che scadono. Database reale,
/// processore pilotato a mano (o servizio vero dove serve il ciclo con la pausa). Ogni test parte da un database senza attivita' ne' lavori.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Recompute")]
public sealed class RecomputeResilienceTests(TimescaleFixture db, NatsFixture nats)
{
    private static readonly DateTimeOffset Later = TestCalculator.Now.AddDays(10);

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(90);

    private async Task ResetAsync()
    {
        await MigratedDatabase.EnsureAsync(db);
        await AnalyticsData.ExecuteAsync(db, "TRUNCATE analytics.recompute_jobs; TRUNCATE analytics.activities CASCADE;");
    }

    private async Task<Guid> UserWithActivitiesAsync(int count)
    {
        var user = Guid.NewGuid();
        await Synthetic.BaseProfileAsync(db, user);
        await Synthetic.SeedAsync(db, user, count);
        return user;
    }

    // ------------------------------------------------------------------ classificazione degli errori

    [Fact]
    public void IsInfrastructure_LooksThroughNestedExceptions_AndKnowsWhichCodesAreFaults()
    {
        static PostgresException Pg(string state) => new("messaggio", "ERROR", "ERROR", state);

        // Guasti, anche annidati (come li incapsulano EF e i livelli sopra).
        Assert.True(RecomputeErrors.IsInfrastructure(new DbUpdateException("x", Pg("40001"))));
        Assert.True(RecomputeErrors.IsInfrastructure(new InvalidOperationException("a", new DbUpdateException("b", Pg("57P01")))));
        Assert.True(RecomputeErrors.IsInfrastructure(new InvalidOperationException("a", new TimeoutException())));
        Assert.True(RecomputeErrors.IsInfrastructure(new AggregateException(new InvalidOperationException("a", new IOException()))));
        Assert.True(RecomputeErrors.IsInfrastructure(new InvalidOperationException("a", new NpgsqlException("connessione", new IOException()))));
        foreach (var state in new[] { "08006", "40P01", "53300", "57014", "58030" })
        {
            Assert.True(RecomputeErrors.IsInfrastructure(new DbUpdateException("x", Pg(state))), state);
        }

        // Errori dell'attivita' o del programma: mai guasti.
        Assert.False(RecomputeErrors.IsInfrastructure(new DbUpdateException("x", Pg("23505"))));
        Assert.False(RecomputeErrors.IsInfrastructure(new InvalidOperationException("a", new DbUpdateException("b", Pg("P0001")))));
        Assert.False(RecomputeErrors.IsInfrastructure(Pg("22003")));
        Assert.False(RecomputeErrors.IsInfrastructure(new InvalidOperationException("a", new ArgumentException("b"))));
        Assert.False(RecomputeErrors.IsInfrastructure(new FormatException()));
    }

    // ------------------------------------------------------------------ guasto ripetuto: rilascio, precedenza agli altri, soglia

    [Fact]
    public async Task ARepeatedInfrastructureFault_ReleasesTheJobEachTime_LetsOtherUsersGoFirst_AndSkipsTheActivityAtTheFifthTime()
    {
        await ResetAsync();
        var (a, b) = (await UserWithActivitiesAsync(8), await UserWithActivitiesAsync(3));
        var created = TestCalculator.Now.AddDays(1);
        var jobA = await RecomputeData.InsertJobAsync(db, a, "profile:ftp", null, null, createdAt: created);
        var jobB = await RecomputeData.InsertJobAsync(db, b, "profile:ftp", null, null, createdAt: created.AddSeconds(1));
        var poisoned = Synthetic.ExternalId(3);

        await using (await PoisonedActivity.StartAsync(db, a, poisoned, "40001"))
        {
            using var rig = ProcessorRig.Create(db, clock: new ManualTimeProvider(Later), batchSize: 5);

            // Primo guasto: le attivita' 0..2 sono confermate, la 3 fallisce; il lavoro torna in coda con il suo cursore.
            var first = await rig.Processor.ClaimAsync(default);
            Assert.Equal(jobA, first!.Id);
            var error = await Assert.ThrowsAnyAsync<Exception>(() => rig.Processor.RunBatchAsync(first, default));
            Assert.True(RecomputeErrors.IsInfrastructure(error));
            Assert.Equal(1, rig.Failures.CountOf(jobA));
            await rig.Processor.ReleaseAsync(first);
            var released = await RecomputeData.JobAsync(db, a, jobA);
            Assert.Equal(("queued", 3), (released.State, released.Processed));
            Assert.NotNull(released.CursorActivityId);

            // Il lavoro appena rilasciato passa dietro: l'altro utente non resta bloccato dalla coda.
            var other = await rig.Processor.ClaimAsync(default);
            Assert.Equal(jobB, other!.Id);
            Assert.Equal(BatchOutcome.Completed, (await rig.Processor.RunBatchAsync(other, default)).Outcome);
            Assert.Equal("completed", (await RecomputeData.JobAsync(db, b, jobB)).State);

            // Secondo, terzo e quarto guasto sulla stessa attivita': ogni volta rilascio e conteggio in aumento.
            for (var attempt = 2; attempt <= 4; attempt++)
            {
                var job = await rig.Processor.ClaimAsync(default);
                Assert.Equal(jobA, job!.Id);
                await Assert.ThrowsAnyAsync<Exception>(() => rig.Processor.RunBatchAsync(job, default));
                Assert.Equal(attempt, rig.Failures.CountOf(jobA));
                await rig.Processor.ReleaseAsync(job);
                Assert.Equal("queued", (await RecomputeData.JobAsync(db, a, jobA)).State);
            }

            // Quinto: l'attivita' e' trattata come non riuscita, il cursore passa oltre e il lavoro prosegue fino alla fine.
            var fifth = await rig.Processor.ClaimAsync(default);
            Assert.Equal(jobA, fifth!.Id);
            var batch = await rig.Processor.RunBatchAsync(fifth, default);
            Assert.Equal((BatchOutcome.Continue, 4, 1), (batch.Outcome, batch.Processed, batch.Failed));
            Assert.Equal(BatchOutcome.Failed, (await rig.Processor.RunBatchAsync(fifth, default)).Outcome);
            Assert.Equal(0, rig.Failures.CountOf(jobA));
        }

        var detail = await RecomputeData.JobAsync(db, a, jobA);
        Assert.Equal(("failed", 7), (detail.State, detail.Processed));
        var metrics = await RecomputeData.AllMetricsAsync(db, a);
        Assert.Equal(Later.UtcDateTime, metrics.Where(m => m.Key != poisoned).Select(m => m.Value.ComputedAt).Distinct().Single());
        Assert.Equal(TestCalculator.Now.UtcDateTime, metrics[poisoned].ComputedAt);
    }

    [Fact]
    public async Task AnInfrastructureFaultThatGoesAway_IsRetried_NothingIsSkipped_AndTheCountResets()
    {
        await ResetAsync();
        var user = await UserWithActivitiesAsync(6);
        var jobId = await RecomputeData.InsertJobAsync(db, user, "profile:ftp", null, null, createdAt: TestCalculator.Now.AddDays(1));
        using var rig = ProcessorRig.Create(db, clock: new ManualTimeProvider(Later), batchSize: 5);

        await using (await PoisonedActivity.StartAsync(db, user, Synthetic.ExternalId(2), "57P01"))
        {
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                var job = await rig.Processor.ClaimAsync(default);
                await Assert.ThrowsAnyAsync<Exception>(() => rig.Processor.RunBatchAsync(job!, default));
                await rig.Processor.ReleaseAsync(job!);
            }

            Assert.Equal(3, rig.Failures.CountOf(jobId));
        }   // il guasto e' passato

        var result = await rig.RunNextJobAsync();

        Assert.Equal(BatchOutcome.Completed, result!.Outcome);
        Assert.Equal(0, rig.Failures.CountOf(jobId));
        var detail = await RecomputeData.JobAsync(db, user, jobId);
        Assert.Equal(("completed", 6), (detail.State, detail.Processed));
        Assert.Equal(Later.UtcDateTime, (await RecomputeData.AllMetricsAsync(db, user)).Values.Select(m => m.ComputedAt).Distinct().Single());
    }

    [Fact]
    public async Task TheWorker_ReleasesAndBacksOffAfterEachInfrastructureFault_AndAfterTheThresholdTheJobMovesOn_WithNoDataInTheLogs()
    {
        await ResetAsync();
        var logs = new CapturingLoggerProvider();
        var user = await UserWithActivitiesAsync(8);
        var jobId = await RecomputeData.InsertJobAsync(db, user, "profile:ftp", null, null);
        var delay = TimeSpan.FromMilliseconds(300);
        var poisoned = Synthetic.ExternalId(3);
        var watch = Stopwatch.StartNew();

        await using (await PoisonedActivity.StartAsync(db, user, poisoned, "40001"))
        {
            await using var rig = await ApiRig.StartAsync(
                db,
                nats,
                logs: logs,
                extraSettings: new Dictionary<string, string?> { ["Recompute:Enabled"] = "true", ["Recompute:BatchSize"] = "5", ["Recompute:PollSeconds"] = "1" },
                configureServices: services =>
                {
                    services.RemoveAll<RecomputeWorkerPacing>();
                    services.AddSingleton(new RecomputeWorkerPacing { ErrorDelay = delay });
                });
            await RecomputeData.WaitUntilAsync(
                async () => (await RecomputeData.JobAsync(db, user, jobId)).State == "failed", "il lavoro deve concludersi", seconds: (int)Limit.TotalSeconds);
        }

        watch.Stop();
        var detail = await RecomputeData.JobAsync(db, user, jobId);
        Assert.Equal(("failed", 7), (detail.State, detail.Processed));
        Assert.True(watch.Elapsed >= delay * 4, $"quattro pause da {delay.TotalMilliseconds:0} ms prima della soglia, trascorsi {watch.Elapsed.TotalMilliseconds:0} ms");

        var messages = logs.RecomputeMessages.ToArray();
        Assert.Equal(4, messages.Count(m => m.Contains("ciclo non riuscito", StringComparison.Ordinal)));   // i guasti 1-4 propagano, il quinto no
        Assert.Single(messages, m => m.Contains("non e' stata ricalcolata", StringComparison.Ordinal));
        foreach (var secret in new[] { Marker, user.ToString(), user.ToString("N"), poisoned, jobId.ToString() })
        {
            Assert.DoesNotContain(messages, m => m.Contains(secret, StringComparison.Ordinal));
        }
    }

    // ------------------------------------------------------------------ riavvio a meta': il conteggio in memoria non basta

    [Fact]
    public async Task ARestartInTheMiddle_WithAPoisonedActivityAlreadySkipped_StillEndsTheJobFailed_NotCompleted()
    {
        await ResetAsync();
        var user = await UserWithActivitiesAsync(12);
        var jobId = await RecomputeData.InsertJobAsync(db, user, "profile:ftp", null, null, createdAt: TestCalculator.Now.AddDays(5));
        var poisoned = Synthetic.ExternalId(4);
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));

        await using (await PoisonedActivity.StartAsync(db, user, poisoned))
        {
            // Primo "processo": un lotto, l'attivita' avvelenata e' saltata (conteggio in memoria = 1); poi sparisce senza rilasciare il lavoro.
            using (var first = ProcessorRig.Create(db, clock: new ManualTimeProvider(Later), batchSize: 5))
            {
                var job = await first.Processor.ClaimAsync(default);
                var batch = await first.Processor.RunBatchAsync(job!, default);
                Assert.Equal((BatchOutcome.Continue, 4, 1), (batch.Outcome, batch.Processed, batch.Failed));
            }

            var crashed = await RecomputeData.JobAsync(db, user, jobId);
            Assert.Equal(("running", 4), (crashed.State, crashed.Processed));

            // Secondo "processo", dopo la scadenza del lease: parte da zero in memoria e riprende dal cursore.
            using var second = ProcessorRig.Create(db, clock: new ManualTimeProvider(Later.AddSeconds(200)), batchSize: 5, logs: factory);
            var resumed = await second.Processor.ClaimAsync(default);
            Assert.Equal(jobId, resumed!.Id);
            Assert.Equal(0, resumed.Failed);
            BatchResult result;
            do
            {
                result = await second.Processor.RunBatchAsync(resumed, default);
            }
            while (result.Outcome == BatchOutcome.Continue);

            Assert.Equal(BatchOutcome.Failed, result.Outcome);   // il database dice che un'attivita' in ambito non e' stata rivista
        }

        var detail = await RecomputeData.JobAsync(db, user, jobId);
        Assert.Equal(("failed", 11), (detail.State, detail.Processed));
        var messages = logs.Messages.ToArray();
        Assert.Single(messages, m => m.Contains("fine scansione 1 attivita'", StringComparison.Ordinal));
        foreach (var secret in new[] { Marker, user.ToString(), user.ToString("N"), poisoned, jobId.ToString() })
        {
            Assert.DoesNotContain(messages, m => m.Contains(secret, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task ACleanJobAfterARestart_EndsCompleted_TheFinalCheckDoesNotInventFailures()
    {
        await ResetAsync();
        var user = await UserWithActivitiesAsync(12);
        var jobId = await RecomputeData.InsertJobAsync(db, user, "zones:power", null, null, createdAt: TestCalculator.Now.AddDays(5));

        using (var first = ProcessorRig.Create(db, clock: new ManualTimeProvider(Later), batchSize: 3))
        {
            var job = await first.Processor.ClaimAsync(default);
            Assert.Equal(BatchOutcome.Continue, (await first.Processor.RunBatchAsync(job!, default)).Outcome);
        }

        using var second = ProcessorRig.Create(db, clock: new ManualTimeProvider(Later.AddSeconds(200)), batchSize: 3);
        var result = await second.RunNextJobAsync();

        Assert.Equal(BatchOutcome.Completed, result!.Outcome);
        Assert.Equal("completed", (await RecomputeData.JobAsync(db, user, jobId)).State);
    }

    // ------------------------------------------------------------------ una nuova richiesta durante la presa

    [Fact]
    public async Task ARequestInsertedWhileAJobIsBeingClaimed_IsNeverLost_NorAbsorbed_AndRunsRightAfter()
    {
        await ResetAsync();
        var user = await UserWithActivitiesAsync(12);   // giorni 1..6 gennaio 2026
        var created = TestCalculator.Now.AddDays(1);
        var a = await RecomputeData.InsertJobAsync(db, user, "profile:ftp", "2026-01-01", "2026-01-03", createdAt: created);
        var b = await RecomputeData.InsertJobAsync(db, user, "profile:ftp", "2026-01-03", "2026-01-04", createdAt: created.AddSeconds(1));
        using var rig = ProcessorRig.Create(db, clock: new ManualTimeProvider(Later), batchSize: 10);

        Guid c;
        await using (var pause = await ClaimPause.StartAsync(db, user))
        {
            // La presa ha gia' letto i lavori in coda (A assorbe B) e attende, prima del commit, nel trigger.
            var claim = Task.Run(() => rig.Processor.ClaimAsync(default));
            await RecomputeData.WaitUntilAsync(async () => await RecomputeData.LockWaitersAsync(db) > 0, "la presa deve attendere nel trigger");
            Assert.False(claim.IsCompleted);

            // Una nuova richiesta (come quella delle API del profilo) arriva proprio ora.
            c = await RecomputeData.InsertJobAsync(db, user, "profile:ftp", "2026-01-05", "2026-01-06", createdAt: TestCalculator.Now.AddDays(2));
            await pause.ReleaseAsync();

            var job = await claim.WaitAsync(Limit);
            Assert.Equal(a, job!.Id);
            Assert.Equal((new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 4)), (job.FromDate, job.ToDate));   // A e B uniti
            var jobs = (await RecomputeData.JobsAsync(db, user)).ToDictionary(j => j.Id);
            Assert.DoesNotContain(b, jobs.Keys);
            Assert.Equal(("queued", 0), (jobs[c].State, jobs[c].Processed));   // la richiesta nuova c'e' ancora, in attesa
            Assert.Equal(BatchOutcome.Completed, (await rig.Processor.RunBatchAsync(job, default)).Outcome);
        }

        // Il lavoro della richiesta nuova parte subito dopo e rivede la sua parte con il profilo allora confermato.
        var next = await rig.Processor.ClaimAsync(default);
        Assert.Equal(c, next!.Id);
        Assert.Equal(BatchOutcome.Completed, (await rig.Processor.RunBatchAsync(next, default)).Outcome);
        var done = await RecomputeData.JobsAsync(db, user);
        Assert.Equal(["completed", "completed"], done.Select(j => j.State));
        Assert.Equal(12, done.Sum(j => j.Processed));
        Assert.Equal(Later.UtcDateTime, (await RecomputeData.AllMetricsAsync(db, user)).Values.Select(m => m.ComputedAt).Distinct().Single());
    }

    // ------------------------------------------------------------------ lavori di versione falliti

    [Fact]
    public async Task AFailedVersionJob_ExpiresAfterTheRetention_AndTheSamePassCreatesANewOne()
    {
        await ResetAsync();
        var user = await UserWithActivitiesAsync(6);

        await using (await PoisonedActivity.StartAsync(db, user, Synthetic.ExternalId(2)))
        {
            using var first = ProcessorRig.Create(db, version: 2, clock: new ManualTimeProvider(Later), batchSize: 4);
            Assert.Equal(1, await first.Maintenance.EnqueueVersionJobsAsync(default));
            Assert.Equal(1, await first.RunAllAsync());
        }

        var failed = Assert.Single(await RecomputeData.JobsAsync(db, user));
        Assert.Equal("failed", failed.State);

        // Dentro la conservazione resta (visibile) e non se ne crea un altro; scaduta, e' rimossa e sostituita da uno nuovo.
        using var within = ProcessorRig.Create(db, version: 2, clock: new ManualTimeProvider(Later.AddDays(29)), retentionDays: 30);
        var kept = await within.Maintenance.RunAsync(default);
        Assert.Equal((0, 0), (kept.VersionJobs, kept.PurgedJobs));
        Assert.Equal(failed.Id, Assert.Single(await RecomputeData.JobsAsync(db, user)).Id);

        using var expired = ProcessorRig.Create(db, version: 2, clock: new ManualTimeProvider(Later.AddDays(31)), retentionDays: 30);
        var renewed = await expired.Maintenance.RunAsync(default);
        Assert.Equal((1, 1), (renewed.VersionJobs, renewed.PurgedJobs));
        var job = Assert.Single(await RecomputeData.JobsAsync(db, user));
        Assert.NotEqual(failed.Id, job.Id);
        Assert.Equal(("algorithm-version *..* queued"), RecomputeData.Interval(job));
    }
}
