using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;
using Metrica.Contracts;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.ApiData;
using static Metrica.Analytics.Tests.SnapshotEvents;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Esecuzione dei lavori di ricalcolo sul database reale, pilotata a mano un lotto per volta (REQ-021, REQ-022; AC-009, AC-018, AC-019;
/// DEC-002, DEC-010): cursore e ripresa, lease e fusione, concorrenza con altri processi, con eventi e con le API, errori per attivita',
/// versione dell'algoritmo e conservazione. Ogni test parte da un database senza attivita' ne' lavori (i lavori sono globali: il processore
/// prende il piu' vecchio di QUALUNQUE utente). Le attivita' sono sintetiche (<see cref="Synthetic"/>).
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Recompute")]
public sealed class RecomputeJobsTests(TimescaleFixture db, NatsFixture nats, ITestOutputHelper output)
{
    /// <summary>Istante dei ricalcoli di prova: dopo quello dei primi calcoli (<see cref="TestCalculator.Now"/>), cosi' <c>computed_at</c> dice chi e' stato rivisto.</summary>
    private static readonly DateTimeOffset Later = TestCalculator.Now.AddDays(10);

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(90);

    private async Task ResetAsync()
    {
        await MigratedDatabase.EnsureAsync(db);
        await AnalyticsData.ExecuteAsync(db, "TRUNCATE analytics.recompute_jobs; TRUNCATE analytics.activities CASCADE;");
    }

    private static string Normalize(MetricsRow row) => (row with { UserId = default, ActivityId = default, ComputedAt = default }).ToString();

    /// <summary>I risultati dell'utente (metriche, record e proposte di soglia) sono uguali, riga per riga, a quelli dell'utente calcolato in un colpo con lo stesso profilo finale.</summary>
    private async Task AssertSameAsFromScratchAsync(Guid recomputed, Guid scratch, int expectedActivities)
    {
        var actual = await RecomputeData.AllMetricsAsync(db, recomputed);
        var expected = await RecomputeData.AllMetricsAsync(db, scratch);
        Assert.Equal(expectedActivities, actual.Count);
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        foreach (var (externalId, row) in actual)
        {
            Assert.Equal(Normalize(expected[externalId]), Normalize(row));
        }

        var actualEfforts = await RecomputeData.AllBestEffortsAsync(db, recomputed);
        var expectedEfforts = await RecomputeData.AllBestEffortsAsync(db, scratch);
        Assert.Equal(expectedEfforts.Count, actualEfforts.Count);
        foreach (var (key, value) in actualEfforts)
        {
            Assert.Equal(expectedEfforts[key], value);
        }

        // Anche lo stato finale delle proposte di soglia e' quello di un calcolo da zero.
        Assert.Equal(await RecomputeData.ProposalSummaryAsync(db, scratch), await RecomputeData.ProposalSummaryAsync(db, recomputed));
    }

    // ------------------------------------------------------------------ AC-018: interruzione e ripresa dal cursore

    [Fact]
    public async Task Ac018_AnInterruptedRun_KeepsItsCursorAndCount_ResumesFromThere_ComputesEachActivityOnce_AndEqualsAFromScratchRun()
    {
        await ResetAsync();
        var (user, scratch) = (Guid.NewGuid(), Guid.NewGuid());
        await Synthetic.BaseProfileAsync(db, user);
        await Synthetic.SeedAsync(db, user, 60);
        await Synthetic.BaseProfileAsync(db, scratch);
        await MetricsData.SetProfileAsync(db, scratch, ProfileKinds.Ftp, D("2026-01-01"), 250);
        await Synthetic.SeedAsync(db, scratch, 60);

        // La modifica del profilo come la scrivono le API: valore e lavoro. Da qui contiamo i calcoli confermati dell'utente.
        await MetricsData.SetProfileAsync(db, user, ProfileKinds.Ftp, D("2026-01-01"), 250);
        var jobId = await RecomputeData.InsertJobAsync(db, user, "profile:ftp", null, null);
        await using var audit = await ComputationAudit.StartAsync(db, user);

        // Arresto a meta': l'orologio annulla il token alla 90a lettura dell'ora (circa all'attivita' 44 su 60).
        using var cancellation = new CancellationTokenSource();
        using (var first = ProcessorRig.Create(db, clock: new CancelAfterReadsClock(Later, reads: 90, cancellation), batchSize: 10))
        {
            var job = await first.Processor.ClaimAsync(CancellationToken.None);
            Assert.NotNull(job);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                BatchResult result;
                do
                {
                    result = await first.Processor.RunBatchAsync(job!, cancellation.Token);
                }
                while (result.Outcome == BatchOutcome.Continue);
            });
        }

        // L'arresto ordinato ha rimesso il lavoro in coda conservando cursore e avanzamento, coerenti con i risultati confermati.
        var interrupted = await RecomputeData.JobAsync(db, user, jobId);
        Assert.Equal("queued", interrupted.State);
        Assert.InRange(interrupted.Processed, 1, 59);
        Assert.NotNull(interrupted.CursorStartTime);
        Assert.NotNull(interrupted.CursorActivityId);
        var order = await ActivityOrderAsync(user);
        var recomputed = (await RecomputeData.AllMetricsAsync(db, user)).Where(m => m.Value.ComputedAt == Later.UtcDateTime).Select(m => m.Key).ToHashSet();
        Assert.Equal(interrupted.Processed, recomputed.Count);
        Assert.Equal(order.Take(interrupted.Processed).Select(o => o.ExternalId).Order(StringComparer.Ordinal), recomputed.Order(StringComparer.Ordinal));
        Assert.Equal(order[interrupted.Processed - 1].Id, interrupted.CursorActivityId);
        Assert.Equal(interrupted.Processed, await audit.CountAsync());

        // Ripresa: un altro processo riparte dal cursore e conclude; ogni attivita' e' stata calcolata esattamente una volta.
        using (var second = ProcessorRig.Create(db, clock: new ManualTimeProvider(Later.AddMinutes(1)), batchSize: 10))
        {
            Assert.Equal(1, await second.RunAllAsync());
        }

        var done = await RecomputeData.JobAsync(db, user, jobId);
        Assert.Equal(("completed", 60), (done.State, done.Processed));
        Assert.Equal(60, await audit.CountAsync());
        Assert.Equal(0, await audit.RepeatedAsync());
        await AssertSameAsFromScratchAsync(user, scratch, 60);
    }

    private async Task<IReadOnlyList<(Guid Id, string ExternalId)>> ActivityOrderAsync(Guid user)
    {
        await using var connection = new Npgsql.NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand("SELECT id, external_id FROM analytics.activities WHERE user_id = @u ORDER BY start_time, id", connection);
        command.Parameters.AddWithValue("u", user);
        var rows = new List<(Guid, string)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetGuid(0), reader.GetString(1)));
        }

        return rows;
    }

    [Fact]
    public async Task EachBatch_StopsAtItsSize_AndTheCursorOrdersByStartTimeThenId_EvenWithEqualStartTimes()
    {
        await ResetAsync();
        var user = Guid.NewGuid();
        await Synthetic.BaseProfileAsync(db, user);
        await Synthetic.SeedAsync(db, user, 16);   // le attivita' 10..13 hanno lo stesso istante di inizio
        await RecomputeData.InsertJobAsync(db, user, "profile:ftp", null, null);
        using var rig = ProcessorRig.Create(db, clock: new ManualTimeProvider(Later), batchSize: 5);
        var job = await rig.Processor.ClaimAsync(default);
        var order = await ActivityOrderAsync(user);
        var seen = new List<Guid>();

        for (var batch = 1; batch <= 3; batch++)
        {
            var result = await rig.Processor.RunBatchAsync(job!, default);
            Assert.Equal(5, result.Processed);
            Assert.Equal(BatchOutcome.Continue, result.Outcome);
            var detail = await RecomputeData.JobAsync(db, user, job!.Id);
            Assert.Equal(("running", batch * 5), (detail.State, detail.Processed));
            Assert.Equal(order[(batch * 5) - 1].Id, detail.CursorActivityId);
            seen.Add(detail.CursorActivityId!.Value);
        }

        var last = await rig.Processor.RunBatchAsync(job!, default);
        Assert.Equal((BatchOutcome.Completed, 1), (last.Outcome, last.Processed));
        var finished = await RecomputeData.JobAsync(db, user, job!.Id);
        Assert.Equal(("completed", 16), (finished.State, finished.Processed));
        Assert.Equal(16, (await RecomputeData.AllMetricsAsync(db, user)).Values.Count(m => m.ComputedAt == Later.UtcDateTime));
    }

    // ------------------------------------------------------------------ AC-009: zone

    [Fact]
    public async Task Ac009_ChangingTheZoneLimits_RecomputesAllTheHistoryOfTheRightSportsAndFinishes()
    {
        await ResetAsync();
        var user = Guid.NewGuid();
        await Synthetic.BaseProfileAsync(db, user);
        await Synthetic.SeedAsync(db, user, 12);   // indice % 3: 0 bici, 1 corsa, 2 nuoto: tutte con FC
        var before = await RecomputeData.AllMetricsAsync(db, user);
        Assert.All(before.Values, m => Assert.NotEqual([120.0, 140, 160, 175], m.ZoneLimitsOf("hr")!));

        // Come le API: i nuovi limiti e il lavoro su tutto lo storico della metrica.
        await MetricsData.SetZoneOverrideAsync(db, user, ZoneMetrics.HeartRate, [120, 140, 160, 175]);
        await RecomputeData.InsertJobAsync(db, user, "zones:hr", null, null);
        using var rig = ProcessorRig.Create(db, clock: new ManualTimeProvider(Later));
        Assert.Equal(1, await rig.RunAllAsync());

        var after = await RecomputeData.AllMetricsAsync(db, user);
        Assert.Equal(12, after.Count);
        Assert.All(after.Values, m =>
        {
            Assert.Equal([120.0, 140, 160, 175], m.ZoneLimitsOf("hr")!);
            Assert.Equal(Later.UtcDateTime, m.ComputedAt);
        });
        Assert.Equal("completed", (await RecomputeData.JobsAsync(db, user)).Single().State);

        // Solo la bici per i limiti di potenza: corsa e nuoto non si toccano.
        await MetricsData.SetZoneOverrideAsync(db, user, ZoneMetrics.Power, [100, 140, 170, 200, 230, 280]);
        await RecomputeData.InsertJobAsync(db, user, "zones:power", null, null, createdAt: Later);
        using var again = ProcessorRig.Create(db, clock: new ManualTimeProvider(Later.AddHours(1)));
        Assert.Equal(1, await again.RunAllAsync());
        var rides = await RecomputeData.AllMetricsAsync(db, user);
        foreach (var (externalId, row) in rides)
        {
            var isRide = int.Parse(externalId[4..], System.Globalization.CultureInfo.InvariantCulture) % 3 == 0;
            Assert.Equal(isRide ? Later.AddHours(1).UtcDateTime : Later.UtcDateTime, row.ComputedAt);
            if (isRide)
            {
                Assert.Equal([100.0, 140, 170, 200, 230, 280], row.ZoneLimitsOf("power")!);
            }
        }
    }

    // ------------------------------------------------------------------ AC-019: versione dell'algoritmo

    [Fact]
    public async Task Ac019_AVersionIncrease_RecomputesEveryResultToTheNewVersion_WithNothingLostOrDuplicated_AndNoDuplicateJobs()
    {
        await ResetAsync();
        var (u1, u2, u3) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        foreach (var user in new[] { u1, u2, u3 })
        {
            await Synthetic.BaseProfileAsync(db, user);
        }

        await Synthetic.SeedAsync(db, u1, 30);
        await Synthetic.SeedAsync(db, u2, 10);
        await Synthetic.SeedAsync(db, u3, 5, version: 2);   // gia' alla versione 2: non va rivisto
        Assert.All((await RecomputeData.AllMetricsAsync(db, u1)).Values, m => Assert.Equal(1, m.AlgorithmVersion));
        var metricsBefore = new Dictionary<Guid, IReadOnlyDictionary<string, MetricsRow>>();
        var effortsBefore = new Dictionary<Guid, IReadOnlyDictionary<string, double>>();
        foreach (var user in new[] { u1, u2, u3 })
        {
            metricsBefore[user] = await RecomputeData.AllMetricsAsync(db, user);
            effortsBefore[user] = await RecomputeData.AllBestEffortsAsync(db, user);
        }

        Assert.NotEmpty(effortsBefore[u1]);

        using var rig = ProcessorRig.Create(db, version: 2, clock: new ManualTimeProvider(Later));
        Assert.Equal(2, await rig.Maintenance.EnqueueVersionJobsAsync(default));
        Assert.Equal(0, await rig.Maintenance.EnqueueVersionJobsAsync(default));   // nessun lavoro doppio
        foreach (var user in new[] { u1, u2 })
        {
            var job = Assert.Single(await RecomputeData.JobsAsync(db, user));
            Assert.Equal(("algorithm-version *..* queued", 2), (RecomputeData.Interval(job), job.AlgorithmVersion));
        }

        Assert.Empty(await RecomputeData.JobsAsync(db, u3));
        Assert.Equal(2, await rig.RunAllAsync());
        Assert.Equal(0, await rig.Maintenance.EnqueueVersionJobsAsync(default));   // tutto alla versione corrente

        foreach (var (user, count) in new[] { (u1, 30), (u2, 10), (u3, 5) })
        {
            var after = await RecomputeData.AllMetricsAsync(db, user);
            Assert.Equal(count, after.Count);
            Assert.All(after.Values, m => Assert.Equal(2, m.AlgorithmVersion));
            Assert.Equal(metricsBefore[user].Keys.Order(StringComparer.Ordinal), after.Keys.Order(StringComparer.Ordinal));
            // Stessi risultati (la versione e' l'unica differenza: le formule non sono cambiate) e nessun record perso o duplicato.
            foreach (var (externalId, row) in after)
            {
                Assert.Equal(Normalize(metricsBefore[user][externalId] with { AlgorithmVersion = 2 }), Normalize(row));
            }

            var efforts = await RecomputeData.AllBestEffortsAsync(db, user);
            Assert.Equal(effortsBefore[user].Count, efforts.Count);
            Assert.Equal(effortsBefore[user].Count, await RecomputeData.BestEffortCountAsync(db, user));
            Assert.All(efforts, e => Assert.Equal(effortsBefore[user][e.Key], e.Value));
        }

        // La terza utente non e' stata rivista; le altre due si'.
        Assert.All((await RecomputeData.AllMetricsAsync(db, u3)).Values, m => Assert.Equal(TestCalculator.Now.UtcDateTime, m.ComputedAt));
        Assert.All((await RecomputeData.AllMetricsAsync(db, u1)).Values, m => Assert.Equal(Later.UtcDateTime, m.ComputedAt));
        var first = (await RecomputeData.JobsAsync(db, u1)).Single();
        Assert.Equal(("completed", 30), (first.State, first.Processed));
    }

    [Fact]
    public async Task AVersionJob_IsNotCreated_WhenAnEquivalentOneIsOpenOrFailed_AndIsCreatedAgainForAHigherVersion()
    {
        await ResetAsync();
        var (queued, running, failed, completed) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        foreach (var user in new[] { queued, running, failed, completed })
        {
            await Synthetic.BaseProfileAsync(db, user);
            await Synthetic.SeedAsync(db, user, 2);
        }

        await RecomputeData.InsertJobAsync(db, queued, "algorithm-version", null, null, "queued", version: 2);
        await RecomputeData.InsertJobAsync(db, running, "algorithm-version", null, null, "running", version: 2);
        await RecomputeData.InsertJobAsync(db, failed, "algorithm-version", null, null, "failed", version: 2);
        await RecomputeData.InsertJobAsync(db, completed, "algorithm-version", null, null, "completed", version: 2);

        using var v2 = ProcessorRig.Create(db, version: 2);
        Assert.Equal(1, await v2.Maintenance.EnqueueVersionJobsAsync(default));   // solo l'utente con il lavoro completato (e risultati ancora vecchi)
        Assert.Single(await RecomputeData.JobsAsync(db, queued));
        Assert.Single(await RecomputeData.JobsAsync(db, running));
        Assert.Single(await RecomputeData.JobsAsync(db, failed));
        Assert.Equal(2, (await RecomputeData.JobsAsync(db, completed)).Count);

        using var v3 = ProcessorRig.Create(db, version: 3);   // una versione ancora piu' alta: i lavori per la 2 non bastano
        Assert.Equal(4, await v3.Maintenance.EnqueueVersionJobsAsync(default));
    }

    // ------------------------------------------------------------------ cambio di soglia durante un ricalcolo

    [Fact]
    public async Task AThresholdChangeDuringARecompute_QueuesAnotherJob_AndTheFinalResultEqualsAFromScratchRun()
    {
        await ResetAsync();
        var (user, scratch) = (Guid.NewGuid(), Guid.NewGuid());
        await Synthetic.BaseProfileAsync(db, user);
        await Synthetic.SeedAsync(db, user, 60);
        await Synthetic.BaseProfileAsync(db, scratch);
        await MetricsData.SetProfileAsync(db, scratch, ProfileKinds.Ftp, D("2026-01-01"), 250);
        await MetricsData.SetProfileAsync(db, scratch, ProfileKinds.Ftp, D("2026-01-20"), 300);
        await Synthetic.SeedAsync(db, scratch, 60);

        // Primo cambio: 250 W dal 1 gennaio (copre tutto: e' l'ultimo valore); il lavoro parte e fa un solo lotto.
        await MetricsData.SetProfileAsync(db, user, ProfileKinds.Ftp, D("2026-01-01"), 250);
        var first = await RecomputeData.InsertJobAsync(db, user, "profile:ftp", "2026-01-01", null, createdAt: Later);
        using var rig = ProcessorRig.Create(db, clock: new ManualTimeProvider(Later.AddMinutes(1)), batchSize: 10);
        var job = await rig.Processor.ClaimAsync(default);
        Assert.Equal(BatchOutcome.Continue, (await rig.Processor.RunBatchAsync(job!, default)).Outcome);

        // Secondo cambio durante il ricalcolo: 300 W dal 20 gennaio (il primo lavoro ha un intervallo piu' ampio del necessario: innocuo).
        await MetricsData.SetProfileAsync(db, user, ProfileKinds.Ftp, D("2026-01-20"), 300);
        var second = await RecomputeData.InsertJobAsync(db, user, "profile:ftp", "2026-01-20", null, createdAt: Later.AddMinutes(1));
        using var parallel = ProcessorRig.Create(db, clock: new ManualTimeProvider(Later.AddMinutes(2)));
        Assert.Null(await parallel.Processor.ClaimAsync(default));   // il secondo non parte mentre il primo e' in corso, e non si fonde con lui
        Assert.Equal("queued", (await RecomputeData.JobAsync(db, user, second)).State);
        Assert.Equal("running", (await RecomputeData.JobAsync(db, user, first)).State);

        // Il primo prosegue (le attivita' dopo il cursore leggono il profilo attuale) e poi parte il secondo: nessun lavoro perso.
        BatchResult result;
        do
        {
            result = await rig.Processor.RunBatchAsync(job!, default);
        }
        while (result.Outcome == BatchOutcome.Continue);
        Assert.Equal(BatchOutcome.Completed, result.Outcome);
        Assert.Equal(1, await rig.RunAllAsync());
        Assert.Equal(["completed", "completed"], (await RecomputeData.JobsAsync(db, user)).Select(j => j.State));

        await AssertSameAsFromScratchAsync(user, scratch, 60);
    }

    // ------------------------------------------------------------------ fusione dei lavori sovrapposti

    [Fact]
    public async Task QueuedJobsOfTheSameUserAndSports_ThatOverlapOrAreAdjacent_AreMergedIntoOne_WithoutDuplicatedWork()
    {
        await ResetAsync();
        var (user, other) = (Guid.NewGuid(), Guid.NewGuid());
        var t = TestCalculator.Now;
        var a = await RecomputeData.InsertJobAsync(db, user, "profile:ftp", "2026-03-01", "2026-03-31", createdAt: t);
        var b = await RecomputeData.InsertJobAsync(db, user, "profile:weight", "2026-04-01", "2026-04-30", createdAt: t.AddSeconds(1));   // adiacente ad A
        var c = await RecomputeData.InsertJobAsync(db, user, "profile:hr_max", "2026-04-15", null, createdAt: t.AddSeconds(2));   // si sovrappone a B: a catena
        var d = await RecomputeData.InsertJobAsync(db, user, "profile:ftp", "2025-01-01", "2025-01-31", createdAt: t.AddSeconds(3));   // lontano: resta
        var e = await RecomputeData.InsertJobAsync(db, user, "zones:power", null, null, createdAt: t.AddSeconds(4));   // altro insieme di sport: resta
        var f = await RecomputeData.InsertJobAsync(db, user, "zones:power", "2026-03-10", "2026-03-12", createdAt: t.AddSeconds(5));   // stesso insieme di E: assorbito
        var g = await RecomputeData.InsertJobAsync(db, other, "profile:ftp", "2026-03-01", "2026-03-31", createdAt: t.AddSeconds(6));   // altro utente: mai toccato

        using var rig = ProcessorRig.Create(db);
        var job = await rig.Processor.ClaimAsync(default);

        Assert.NotNull(job);
        Assert.Equal(a, job.Id);
        Assert.Equal(((DateOnly?)D("2026-03-01"), (DateOnly?)null, "merged"), (job.FromDate, job.ToDate, job.Reason));
        var jobs = (await RecomputeData.JobsAsync(db, user)).ToDictionary(j => j.Id);
        string[] expected = ["merged 2026-03-01..* running", "profile:ftp 2025-01-01..2025-01-31 queued", "zones:power *..* queued", "zones:power 2026-03-10..2026-03-12 queued"];
        Assert.Equal(expected.Order(StringComparer.Ordinal), jobs.Values.Select(RecomputeData.Interval).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(b, jobs.Keys);
        Assert.DoesNotContain(c, jobs.Keys);
        Assert.Equal("profile:ftp 2026-03-01..2026-03-31 queued", RecomputeData.Interval((await RecomputeData.JobsAsync(db, other)).Single()));

        // Conclude A (nessuna attivita'), poi D; poi E assorbe F (stessa ragione: resta) e l'altro utente non e' mai stato toccato.
        Assert.Equal(BatchOutcome.Completed, (await rig.Processor.RunBatchAsync(job, default)).Outcome);
        var second = await rig.Processor.ClaimAsync(default);
        Assert.Equal(d, second!.Id);
        Assert.Equal(BatchOutcome.Completed, (await rig.Processor.RunBatchAsync(second, default)).Outcome);
        var third = await rig.Processor.ClaimAsync(default);
        Assert.Equal(e, third!.Id);
        Assert.Equal(("zones:power", (DateOnly?)null, (DateOnly?)null), (third.Reason, third.FromDate, third.ToDate));
        var remaining = await RecomputeData.JobsAsync(db, user);
        Assert.DoesNotContain(f, remaining.Select(j => j.Id));
        Assert.Equal(["completed", "completed", "running"], remaining.Select(j => j.State).Order(StringComparer.Ordinal));
        Assert.Equal(g, (await rig.Processor.ClaimAsync(default))!.Id);   // l'altro utente non e' occupato: il suo lavoro parte per conto suo
    }

    [Fact]
    public async Task ARunningOrStartedJob_IsNeverMerged_AndTheOverlappingNewJobsWaitAndThenRunInOrder()
    {
        await ResetAsync();
        var user = Guid.NewGuid();
        await Synthetic.BaseProfileAsync(db, user);
        await Synthetic.SeedAsync(db, user, 12);
        var t = TestCalculator.Now;
        var running = await RecomputeData.InsertJobAsync(db, user, "profile:ftp", "2026-01-01", null, createdAt: t);
        using var rig = ProcessorRig.Create(db, clock: new ManualTimeProvider(Later), batchSize: 5);
        var job = await rig.Processor.ClaimAsync(default);
        Assert.Equal(running, job!.Id);

        // Un lavoro nuovo che si sovrappone a quello in corso non viene assorbito: resta in coda e l'utente non ne ha due insieme.
        var overlapping = await RecomputeData.InsertJobAsync(db, user, "profile:weight", "2026-01-03", "2026-01-04", createdAt: t.AddSeconds(1));
        Assert.Null(await rig.Processor.ClaimAsync(default));
        Assert.Equal("queued", (await RecomputeData.JobAsync(db, user, overlapping)).State);
        var current = await RecomputeData.JobAsync(db, user, running);
        Assert.Equal(("running", "profile:ftp"), (current.State, current.Reason));

        while ((await rig.Processor.RunBatchAsync(job, default)).Outcome == BatchOutcome.Continue)
        {
        }

        var next = await rig.Processor.ClaimAsync(default);
        Assert.Equal(overlapping, next!.Id);   // parte dopo, per conto suo, con la sua ragione
        Assert.Equal("profile:weight", next.Reason);

        // Un lavoro gia' iniziato (rimesso in coda con un cursore) non assorbe ne' viene assorbito.
        var started = await RecomputeData.InsertJobAsync(db, user, "profile:ftp", "2026-02-01", null, createdAt: t.AddSeconds(2), processed: 3);
        await AnalyticsData.ExecuteAsync(db, "UPDATE analytics.recompute_jobs SET cursor_start_time = now(), cursor_activity_id = gen_random_uuid() WHERE id = @i", ("i", started));
        var fresh = await RecomputeData.InsertJobAsync(db, user, "profile:ftp", "2026-02-10", null, createdAt: t.AddSeconds(3));
        while ((await rig.Processor.RunBatchAsync(next, default)).Outcome == BatchOutcome.Continue)
        {
        }

        Assert.Equal(started, (await rig.Processor.ClaimAsync(default))!.Id);
        Assert.Equal("queued", (await RecomputeData.JobAsync(db, user, fresh)).State);
    }

    // ------------------------------------------------------------------ lease

    [Fact]
    public async Task AnExpiredLease_IsResumedFromTheCursor_AndTheOldOwnerCanNoLongerWrite()
    {
        await ResetAsync();
        var user = Guid.NewGuid();
        await Synthetic.BaseProfileAsync(db, user);
        await Synthetic.SeedAsync(db, user, 30);
        var jobId = await RecomputeData.InsertJobAsync(db, user, "profile:ftp", null, null);
        var clockA = new ManualTimeProvider(Later);
        var clockB = new ManualTimeProvider(Later);
        using var crashed = ProcessorRig.Create(db, clock: clockA, batchSize: 10, leaseSeconds: 60);
        using var survivor = ProcessorRig.Create(db, clock: clockB, batchSize: 10, leaseSeconds: 60);

        var lost = await crashed.Processor.ClaimAsync(default);
        Assert.Equal(BatchOutcome.Continue, (await crashed.Processor.RunBatchAsync(lost!, default)).Outcome);
        var afterFirstBatch = await RecomputeData.JobAsync(db, user, jobId);
        Assert.Equal(("running", 10), (afterFirstBatch.State, afterFirstBatch.Processed));

        // Lease valido: nessun altro lo prende. Poi il processo "cade": il battito smette e il lease scade.
        clockB.Advance(TimeSpan.FromSeconds(59));
        Assert.Null(await survivor.Processor.ClaimAsync(default));
        clockB.Advance(TimeSpan.FromSeconds(2));
        var resumed = await survivor.Processor.ClaimAsync(default);
        Assert.Equal(jobId, resumed!.Id);
        Assert.Equal((10, afterFirstBatch.CursorActivityId), (resumed.Processed, resumed.CursorActivityId));

        // Il vecchio proprietario, se si risvegliasse, non puo' piu' scrivere: perde il lease senza toccare cursore e conteggio.
        clockA.Advance(TimeSpan.FromSeconds(200));
        var zombie = await crashed.Processor.RunBatchAsync(lost!, default);
        Assert.Equal(BatchOutcome.LeaseLost, zombie.Outcome);
        var duringTakeover = await RecomputeData.JobAsync(db, user, jobId);
        Assert.Equal(("running", 10), (duringTakeover.State, duringTakeover.Processed));

        BatchResult result;
        do
        {
            result = await survivor.Processor.RunBatchAsync(resumed, default);
        }
        while (result.Outcome == BatchOutcome.Continue);
        var done = await RecomputeData.JobAsync(db, user, jobId);
        Assert.Equal(("completed", 30), (done.State, done.Processed));
        Assert.All((await RecomputeData.AllMetricsAsync(db, user)).Values, m => Assert.NotEqual(TestCalculator.Now.UtcDateTime, m.ComputedAt));
    }

    [Fact]
    public async Task ReleasingAJob_PutsItBackInTheQueueKeepingItsProgress_AndAnotherProcessResumesIt()
    {
        await ResetAsync();
        var user = Guid.NewGuid();
        await Synthetic.BaseProfileAsync(db, user);
        await Synthetic.SeedAsync(db, user, 15);
        var jobId = await RecomputeData.InsertJobAsync(db, user, "profile:ftp", null, null);
        using var first = ProcessorRig.Create(db, clock: new ManualTimeProvider(Later), batchSize: 10);
        var job = await first.Processor.ClaimAsync(default);
        await first.Processor.RunBatchAsync(job!, default);

        await first.Processor.ReleaseAsync(job!);

        var released = await RecomputeData.JobAsync(db, user, jobId);
        Assert.Equal(("queued", 10), (released.State, released.Processed));
        Assert.NotNull(released.CursorActivityId);
        using var second = ProcessorRig.Create(db, clock: new ManualTimeProvider(Later));
        var resumed = await second.Processor.ClaimAsync(default);
        Assert.Equal((jobId, 10, released.CursorActivityId), (resumed!.Id, resumed.Processed, resumed.CursorActivityId));
    }

    // ------------------------------------------------------------------ concorrenza

    [Fact]
    public async Task TwoProcessesOnTheSameJobs_NeverComputeAnActivityTwice_NeverLoseOne_AndNeverDeadlock()
    {
        await ResetAsync();
        var (u1, u2) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var user in new[] { u1, u2 })
        {
            await Synthetic.BaseProfileAsync(db, user);
            await Synthetic.SeedAsync(db, user, 40);
            await RecomputeData.InsertJobAsync(db, user, "profile:ftp", null, null);
        }

        await using var audit = await ComputationAudit.StartAsync(db, u1, u2);

        async Task WorkerAsync()
        {
            using var rig = ProcessorRig.Create(db, clock: new ManualTimeProvider(Later), batchSize: 4);
            var idle = 0;
            while (idle < 5)
            {
                var job = await rig.Processor.ClaimAsync(default);
                if (job is null)
                {
                    // Un lavoro in mano all'altro processo: si attende che finisca.
                    var open = await AnalyticsData.ScalarAsync<long>(db, "SELECT count(*) FROM analytics.recompute_jobs WHERE state IN ('queued','running')");
                    idle = open == 0 ? idle + 1 : 0;
                    await Task.Delay(20);
                    continue;
                }

                BatchResult result;
                do
                {
                    result = await rig.Processor.RunBatchAsync(job, default);
                }
                while (result.Outcome == BatchOutcome.Continue);
            }
        }

        await Task.WhenAll(WorkerAsync(), WorkerAsync(), WorkerAsync()).WaitAsync(Limit);

        Assert.Equal(80, await audit.CountAsync());
        Assert.Equal(0, await audit.RepeatedAsync());
        foreach (var user in new[] { u1, u2 })
        {
            var job = Assert.Single(await RecomputeData.JobsAsync(db, user));
            Assert.Equal(("completed", 40), (job.State, job.Processed));
            Assert.Equal(40, (await RecomputeData.AllMetricsAsync(db, user)).Count);
        }
    }

    [Fact]
    public async Task ConcurrentClaims_OfASingleJob_GiveItToExactlyOneProcess()
    {
        await ResetAsync();
        for (var round = 0; round < 5; round++)
        {
            var user = Guid.NewGuid();
            var jobId = await RecomputeData.InsertJobAsync(db, user, "profile:ftp", null, null);
            var rigs = Enumerable.Range(0, 6).Select(_ => ProcessorRig.Create(db)).ToList();
            try
            {
                var claims = await Task.WhenAll(rigs.Select(r => Task.Run(() => r.Processor.ClaimAsync(default)))).WaitAsync(Limit);

                Assert.Equal(jobId, Assert.Single(claims, c => c is not null)!.Id);
            }
            finally
            {
                rigs.ForEach(r => r.Dispose());
            }

            await AnalyticsData.ExecuteAsync(db, "DELETE FROM analytics.recompute_jobs WHERE id = @i", ("i", jobId));
        }
    }

    [Fact]
    public async Task AConsumerEventStream_OnTheSameSource_RunningWithTheRecompute_DoesNotDeadlock_AndDec002IsPreserved()
    {
        await ResetAsync();
        var user = Guid.NewGuid();
        await Synthetic.BaseProfileAsync(db, user);
        await Synthetic.SeedAsync(db, user, 30);
        await MetricsData.SetProfileAsync(db, user, ProfileKinds.Ftp, D("2026-01-01"), 300);
        await RecomputeData.InsertJobAsync(db, user, "profile:ftp", null, null);
        var clockBefore = await RecomputeData.EventClockAsync(db, user);
        var removedAt = T0.AddSeconds(1000);

        var recompute = Task.Run(async () =>
        {
            using var rig = ProcessorRig.Create(db, clock: new ManualTimeProvider(Later), batchSize: 3);
            await rig.RunAllAsync();
        });
        var events = Task.Run(async () =>
        {
            await Apply.InTransactionAsync(db, new AppliedEvent.Removed(Removed(user, Synthetic.Source, Synthetic.ExternalId(5), removedAt)));
            for (var i = 6; i <= 15; i++)
            {
                var updated = Streams.Activity(
                    Synthetic.ExternalId(i), Sport.Ride, Streams.Build(600, power: _ => 400.0 + i), Synthetic.StartOf(i), distance: 8000, moving: 599, source: Synthetic.Source);
                await Apply.InTransactionAsync(db, new AppliedEvent.Updated(Updated(user, updated, T0.AddSeconds(2000 + i))));
            }
        });
        await Task.WhenAll(recompute, events).WaitAsync(Limit);

        // DEC-002: la cancellazione resta (lapide con il suo istante, nessuna attivita' ne' metriche) e i last_event_at sono quelli degli eventi.
        var after = await RecomputeData.EventClockAsync(db, user);
        Assert.Contains($"t|{Synthetic.ExternalId(5)}|{removedAt.UtcDateTime:yyyy-MM-ddTHH:mm:ss.ffffff}", after);
        Assert.DoesNotContain(after, row => row.StartsWith($"a|{Synthetic.ExternalId(5)}|", StringComparison.Ordinal));
        for (var i = 6; i <= 15; i++)
        {
            Assert.Contains($"a|{Synthetic.ExternalId(i)}|{T0.AddSeconds(2000 + i).UtcDateTime:yyyy-MM-ddTHH:mm:ss.ffffff}", after);
        }

        // Le attivita' non toccate dagli eventi hanno lo stesso last_event_at di prima.
        var untouched = clockBefore.Where(r => r.StartsWith("a|", StringComparison.Ordinal) && !Enumerable.Range(5, 11).Any(i => r.Contains(Synthetic.ExternalId(i), StringComparison.Ordinal)));
        Assert.All(untouched, r => Assert.Contains(r, after));

        var metrics = await RecomputeData.AllMetricsAsync(db, user);
        Assert.False(metrics.ContainsKey(Synthetic.ExternalId(5)));
        Assert.Equal(29, metrics.Count);
        for (var i = 6; i <= 15; i++)
        {
            // Qualunque sia stato l'ordine tra evento e ricalcolo, il risultato e' quello dell'ultimo evento: 400+i W costanti.
            Assert.Equal(400.0 + i, metrics[Synthetic.ExternalId(i)].NormalizedPower!.Value, 6);
        }

        // Un evento piu' vecchio della cancellazione, arrivato dopo il ricalcolo, non fa risorgere l'attivita'.
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(user, Synthetic.Activity(5), T0.AddSeconds(500))));
        Assert.Null(await AnalyticsData.ActivityAsync(db, user, Synthetic.Source, Synthetic.ExternalId(5)));
        Assert.Equal(removedAt.UtcDateTime, await AnalyticsData.TombstoneAsync(db, user, Synthetic.Source, Synthetic.ExternalId(5)));
        Assert.Equal("completed", (await RecomputeData.JobsAsync(db, user)).Single().State);
    }

    [Fact]
    public async Task AnActivityDeletedBeforeItsTurn_IsSkipped_TheCursorMovesOn_AndTheTombstoneIsUntouched()
    {
        await ResetAsync();
        var user = Guid.NewGuid();
        await Synthetic.BaseProfileAsync(db, user);
        await Synthetic.SeedAsync(db, user, 5);
        var jobId = await RecomputeData.InsertJobAsync(db, user, "profile:ftp", null, null);
        var removedAt = T0.AddSeconds(900);

        // Una cancellazione in corso (blocchi presi, non confermata) sulla prima attivita' che il lotto vorra' rielaborare.
        await using var holder = MigratedDatabase.NewContext(db);
        await using var transaction = await holder.Database.BeginTransactionAsync();
        await new ActivityRemovedHandler(holder, TestCalculator.For(holder))
            .HandleAsync(Removed(user, Synthetic.Source, Synthetic.ExternalId(0), removedAt), default);
        using var rig = ProcessorRig.Create(db, clock: new ManualTimeProvider(Later));
        var job = await rig.Processor.ClaimAsync(default);
        var batch = Task.Run(() => rig.Processor.RunBatchAsync(job!, default));
        await RecomputeData.WaitUntilAsync(async () => await RecomputeData.LockWaitersAsync(db) >= 1, "il ricalcolo deve attendere il blocco di fonte");
        Assert.False(batch.IsCompleted);

        await transaction.CommitAsync();
        var result = await batch.WaitAsync(Limit);

        Assert.Equal((BatchOutcome.Completed, 4, 1, 0), (result.Outcome, result.Processed, result.Skipped, result.Failed));
        var done = await RecomputeData.JobAsync(db, user, jobId);
        Assert.Equal(("completed", 4), (done.State, done.Processed));
        Assert.Null(await AnalyticsData.ActivityAsync(db, user, Synthetic.Source, Synthetic.ExternalId(0)));
        Assert.Equal(removedAt.UtcDateTime, await AnalyticsData.TombstoneAsync(db, user, Synthetic.Source, Synthetic.ExternalId(0)));
        Assert.Equal(4, (await RecomputeData.AllMetricsAsync(db, user)).Count);
    }

    // ------------------------------------------------------------------ corsa tra calcolatore e profilo (difetto segnalato da T13)

    [Fact]
    public async Task AProfileChangeCommittingWhileAnEventIsBeingCalculated_NeverLeavesTheNewActivityWithTheOldProfile()
    {
        await ResetAsync();
        var user = Guid.NewGuid();
        await Synthetic.BaseProfileAsync(db, user);   // FTP 200 W dal 2020

        // La modifica del profilo, come la fanno le API: blocco per utente, valore e lavoro nella stessa transazione, non ancora confermata.
        await using var writer = MigratedDatabase.NewContext(db);
        await using var profileTransaction = await writer.Database.BeginTransactionAsync();
        await UserLocks.AcquireAsync(writer, user, default);
        writer.ProfileValues.Add(new ProfileValue { Id = Guid.NewGuid(), UserId = user, Kind = ProfileKinds.Ftp, ValidFrom = D("2026-01-01"), ValueNumber = 300, CreatedAt = TestCalculator.Now });
        new RecomputeRequests(writer, new AlgorithmVersionProvider()).Request(user, "profile:ftp", D("2026-01-01"), null, TestCalculator.Now);
        await writer.SaveChangesAsync();

        // Intanto arriva un'attivita' nuova (non ancora visibile a nessun ricalcolo): il calcolo non deve usare il profilo vecchio.
        var ride = Streams.Activity(
            "defect-ride", Sport.Ride, Streams.Build(3601, power: _ => 200.0), new DateTimeOffset(2026, 3, 1, 8, 0, 0, TimeSpan.Zero), distance: 30000, moving: 3600, source: Synthetic.Source);
        var calculating = Task.Run(() => Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(user, ride, T0))));
        await RecomputeData.WaitUntilAsync(async () => await RecomputeData.LockWaitersAsync(db) >= 1, "il calcolo deve attendere il blocco per utente");
        Assert.False(calculating.IsCompleted);

        await profileTransaction.CommitAsync();
        await calculating.WaitAsync(Limit);

        // Subito, senza aspettare alcun ricalcolo: 200 W con FTP 300 W = IF 2/3, TSS = 100 * (2/3)^2.
        var metrics = Assert.IsType<MetricsRow>(await MetricsData.MetricsAsync(db, user, Synthetic.Source, "defect-ride"));
        Assert.Equal(100.0 * 200 * 200 / (300 * 300), metrics.Tss!.Value, 3);

        // E il lavoro del profilo, che nasce dopo l'attivita' confermata, la rivede senza cambiarla.
        using var rig = ProcessorRig.Create(db, clock: new ManualTimeProvider(Later));
        Assert.Equal(1, await rig.RunAllAsync());
        var again = Assert.IsType<MetricsRow>(await MetricsData.MetricsAsync(db, user, Synthetic.Source, "defect-ride"));
        Assert.Equal(metrics.Tss, again.Tss);
        Assert.Equal(Later.UtcDateTime, again.ComputedAt);
    }

    [Fact]
    public async Task AProfileChange_WaitsAtMostForTheCalculationInProgress_AndTheJobThenCoversTheNewActivity()
    {
        await ResetAsync();
        var user = Guid.NewGuid();
        await Synthetic.BaseProfileAsync(db, user);
        var ride = Streams.Activity(
            "late-ride", Sport.Ride, Streams.Build(3601, power: _ => 200.0), new DateTimeOffset(2026, 3, 1, 8, 0, 0, TimeSpan.Zero), distance: 30000, moving: 3600, source: Synthetic.Source);

        // Un calcolo in corso (blocchi presi, non confermato) e, nel frattempo, la modifica del profilo.
        await using var holder = MigratedDatabase.NewContext(db);
        await using var transaction = await holder.Database.BeginTransactionAsync();
        await new ActivityStoredHandler(holder, TestCalculator.For(holder)).HandleAsync(Stored(user, ride, T0), default);
        await using var rig = await ApiRig.StartAsync(db, nats);
        var put = Task.Run(() => rig.PutValueAsync(user, "ftp", "2026-01-01", 300));
        await RecomputeData.WaitUntilAsync(async () => await RecomputeData.LockWaitersAsync(db) >= 1, "la modifica deve attendere il calcolo");
        Assert.False(put.IsCompleted);

        await transaction.CommitAsync();
        Assert.Equal(201, (await put.WaitAsync(Limit)).Code);

        using var processor = ProcessorRig.Create(db, clock: new ManualTimeProvider(Later));
        Assert.Equal(1, await processor.RunAllAsync());
        var metrics = Assert.IsType<MetricsRow>(await MetricsData.MetricsAsync(db, user, Synthetic.Source, "late-ride"));
        Assert.Equal(100.0 * 200 * 200 / (300 * 300), metrics.Tss!.Value, 3);
    }

    // ------------------------------------------------------------------ errori per attivita'

    [Fact]
    public async Task AnActivityThatAlwaysFails_IsSkippedOnce_TheJobEndsFailed_TheOthersAreRecomputed_AndTheLogsHoldNoData()
    {
        await ResetAsync();
        var user = Guid.NewGuid();
        await Synthetic.BaseProfileAsync(db, user);
        await Synthetic.SeedAsync(db, user, 12);
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        var jobId = await RecomputeData.InsertJobAsync(db, user, "profile:ftp", null, null);
        var poisoned = Synthetic.ExternalId(4);

        await using (await PoisonedActivity.StartAsync(db, user, poisoned))
        {
            using var rig = ProcessorRig.Create(db, clock: new ManualTimeProvider(Later), batchSize: 5, logs: factory);
            var job = await rig.Processor.ClaimAsync(default);
            BatchResult result;
            var failed = 0;
            do
            {
                result = await rig.Processor.RunBatchAsync(job!, default);
                failed += result.Failed;
            }
            while (result.Outcome == BatchOutcome.Continue);

            Assert.Equal(BatchOutcome.Failed, result.Outcome);
            Assert.Equal(1, failed);
            Assert.Null(await rig.Processor.ClaimAsync(default));   // la ritenta nessuno: il lavoro e' finito
        }

        var detail = await RecomputeData.JobAsync(db, user, jobId);
        Assert.Equal(("failed", 11), (detail.State, detail.Processed));
        var metrics = await RecomputeData.AllMetricsAsync(db, user);
        Assert.Equal(Later.UtcDateTime, metrics.Where(m => m.Key != poisoned).Select(m => m.Value.ComputedAt).Distinct().Single());
        Assert.Equal(TestCalculator.Now.UtcDateTime, metrics[poisoned].ComputedAt);   // la sua riga resta com'era: la transazione e' stata annullata

        var messages = logs.Messages.ToArray();
        Assert.Single(messages, m => m.Contains("non e' stata ricalcolata", StringComparison.Ordinal));
        foreach (var secret in new[] { Marker, user.ToString(), user.ToString("N"), poisoned, jobId.ToString() })
        {
            Assert.DoesNotContain(messages, m => m.Contains(secret, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task AVersionJob_ThatFails_IsNotRecreatedAtEveryMaintenancePass()
    {
        await ResetAsync();
        var user = Guid.NewGuid();
        await Synthetic.BaseProfileAsync(db, user);
        await Synthetic.SeedAsync(db, user, 6);

        await using (await PoisonedActivity.StartAsync(db, user, Synthetic.ExternalId(2)))
        {
            using var rig = ProcessorRig.Create(db, version: 2, clock: new ManualTimeProvider(Later), batchSize: 4);
            Assert.Equal(1, await rig.Maintenance.EnqueueVersionJobsAsync(default));
            Assert.Equal(1, await rig.RunAllAsync());
            for (var pass = 0; pass < 3; pass++)
            {
                Assert.Equal(0, await rig.Maintenance.EnqueueVersionJobsAsync(default));   // l'attivita' resta alla versione 1: nessun lavoro nuovo
                Assert.Equal(0, await rig.RunAllAsync());
            }
        }

        var job = Assert.Single(await RecomputeData.JobsAsync(db, user));
        Assert.Equal(("algorithm-version *..* failed", 5), (RecomputeData.Interval(job), job.Processed));
        var metrics = await RecomputeData.AllMetricsAsync(db, user);
        Assert.Equal(5, metrics.Values.Count(m => m.AlgorithmVersion == 2));
        Assert.Equal(1, metrics.Values.Count(m => m.AlgorithmVersion == 1));
    }

    // ------------------------------------------------------------------ conservazione

    [Fact]
    public async Task Maintenance_RemovesCompletedAndFailedVersionJobsOlderThanTheRetention_AndKeepsOtherFailedOpenAndRecentOnes()
    {
        await ResetAsync();
        var user = Guid.NewGuid();
        var now = TestCalculator.Now;
        async Task<Guid> JobAsync(string state, int ageDays)
        {
            var id = await RecomputeData.InsertJobAsync(db, user, "profile:ftp", null, null, state, createdAt: now.AddDays(-ageDays));
            return id;
        }

        var oldCompleted = await JobAsync("completed", 31);
        var recentCompleted = await JobAsync("completed", 29);
        var oldFailed = await JobAsync("failed", 400);
        var oldQueued = await JobAsync("queued", 400);
        var oldRunning = await JobAsync("running", 400);
        var oldFailedVersion = await RecomputeData.InsertJobAsync(db, user, "algorithm-version", null, null, "failed", createdAt: now.AddDays(-31));
        var recentFailedVersion = await RecomputeData.InsertJobAsync(db, user, "algorithm-version", null, null, "failed", createdAt: now.AddDays(-29));
        using var rig = ProcessorRig.Create(db, clock: new ManualTimeProvider(now), retentionDays: 30);

        Assert.Equal(2, await rig.Maintenance.PurgeCompletedAsync(default));

        var ids = (await RecomputeData.JobsAsync(db, user)).Select(j => j.Id).ToHashSet();
        Assert.DoesNotContain(oldCompleted, ids);
        Assert.DoesNotContain(oldFailedVersion, ids);   // un lavoro di versione fallito scade: cosi' si ritenta una volta per periodo
        Assert.All(new[] { recentCompleted, oldFailed, oldQueued, oldRunning, recentFailedVersion }, id => Assert.Contains(id, ids));   // gli altri failed restano
    }

    // ------------------------------------------------------------------ prestazioni

    [Fact]
    public async Task Performance_RecomputingTwoHundredActivities_FinishesInReasonableTime()
    {
        await ResetAsync();
        var user = Guid.NewGuid();
        await Synthetic.BaseProfileAsync(db, user);
        var seeding = Stopwatch.StartNew();
        for (var i = 0; i < 200; i++)
        {
            await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(user, Synthetic.Activity(i, points: 1800), T0.AddSeconds(i + 1))));
        }

        seeding.Stop();
        await MetricsData.SetProfileAsync(db, user, ProfileKinds.Ftp, D("2026-02-01"), 250);
        await RecomputeData.InsertJobAsync(db, user, "profile:ftp", null, null);   // tutte e 200
        using var rig = ProcessorRig.Create(db, clock: new ManualTimeProvider(Later), batchSize: 25);

        var watch = Stopwatch.StartNew();
        Assert.Equal(1, await rig.RunAllAsync());
        watch.Stop();

        var jobs = await RecomputeData.JobsAsync(db, user);
        var processed = jobs.Sum(j => j.Processed);
        output.WriteLine($"Ricalcolo di {processed} attivita' (un lavoro su tutto lo storico, 1800 punti per attivita'): {watch.Elapsed.TotalSeconds:0.00} s ({watch.Elapsed.TotalMilliseconds / processed:0.0} ms per attivita'); salvataggio iniziale di 200 eventi: {seeding.Elapsed.TotalSeconds:0.00} s.");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), $"troppo lento: {watch.Elapsed.TotalSeconds:0.0} s");
        Assert.All(jobs, j => Assert.Equal("completed", j.State));
    }
}
