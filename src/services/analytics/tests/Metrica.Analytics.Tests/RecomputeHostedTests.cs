using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit.Abstractions;
using Metrica.Contracts;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.ApiData;
using static Metrica.Analytics.Tests.SnapshotEvents;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Il servizio in background dentro l'host reale, le API di stato e le opzioni (REQ-009, REQ-021, REQ-022, REQ-026; AC-018): un cambio di
/// FTP dalle API avvia il ricalcolo, lo stato dice «in aggiornamento», le letture restano rapide, l'arresto dell'host a meta' rimette il lavoro in
/// coda e un secondo host lo riprende; il risultato e' uguale a un calcolo da zero. Ogni test parte da un database senza attivita' ne' lavori.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Recompute")]
public sealed class RecomputeHostedTests(TimescaleFixture db, NatsFixture nats, ITestOutputHelper output)
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(120);

    private static readonly Dictionary<string, string?> WorkerOn = new()
    {
        ["Recompute:Enabled"] = "true",
        ["Recompute:BatchSize"] = "5",
        ["Recompute:PollSeconds"] = "1",
    };

    private async Task ResetAsync()
    {
        await MigratedDatabase.EnsureAsync(db);
        await AnalyticsData.ExecuteAsync(db, "TRUNCATE analytics.recompute_jobs; TRUNCATE analytics.activities CASCADE;");
    }

    private static string Normalize(MetricsRow row) => (row with { UserId = default, ActivityId = default, ComputedAt = default }).ToString();

    private static JsonElement StatusOf(ApiResponse response)
    {
        Assert.Equal(200, response.Code);
        return response.Json;
    }

    // ------------------------------------------------------------------ AC-018 con il servizio vero

    [Fact]
    public async Task Ac018_AnFtpChangeFromADate_StartsTheBackgroundRecompute_ReadsDoNotWait_AStoppedHostIsResumedByAnother_AndTheResultEqualsAFromScratchRun()
    {
        await ResetAsync();
        var (user, scratch) = (Guid.NewGuid(), Guid.NewGuid());
        await Synthetic.BaseProfileAsync(db, user);
        await Synthetic.SeedAsync(db, user, 200, version: AlgorithmInfo());
        await Synthetic.BaseProfileAsync(db, scratch);
        await MetricsData.SetProfileAsync(db, scratch, ProfileKinds.Ftp, D("2026-02-01"), 250);
        await Synthetic.SeedAsync(db, scratch, 200, version: AlgorithmInfo());
        var inRange = Enumerable.Range(0, 200).Count(i => Synthetic.StartOf(i) >= new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero));
        const int StopAfter = 15;

        // --- Primo host: il servizio vero, sospeso da un cancello DOPO la quindicesima attivita' confermata (nessuna attesa a tempo, nessuna
        // asserzione sulla velocita': l'ordine degli eventi e' fissato dalla sincronizzazione).
        var gate = new GateProbe(StopAfter);
        Guid jobId;
        var readLatencies = new List<(string Read, double Millis)>();
        await using (var first = await ApiRig.StartAsync(
            db, nats, extraSettings: WorkerOn, configureServices: services =>
            {
                services.RemoveAll<IRecomputeProbe>();
                services.AddSingleton<IRecomputeProbe>(gate);
            }))
        {
            var put = await first.PutValueAsync(user, "ftp", "2026-02-01", 250);
            Assert.Equal(201, put.Code);
            var status = StatusOf(await first.GetAsync(user, "/status"));
            Assert.Equal("recomputing", status.GetProperty("state").GetString());
            Assert.True(status.GetProperty("openJobs").GetInt32() >= 1);
            Assert.Equal(AlgorithmInfo(), status.GetProperty("algorithmVersion").GetInt32());
            jobId = (await RecomputeData.JobsAsync(db, user)).Single().Id;

            await gate.Reached.WaitAsync(Limit);   // il servizio e' fermo nel cancello, con il lavoro in corso

            var midway = await RecomputeData.JobAsync(db, user, jobId);
            Assert.Equal(("running", StopAfter), (midway.State, midway.Processed));
            Assert.NotNull(midway.CursorActivityId);

            // Le letture non prendono blocchi: con il lavoro a meta' rispondono con lo stato e i dati correnti (tempi solo riportati).
            for (var i = 0; i < 3; i++)
            {
                var watch = Stopwatch.StartNew();
                var statusNow = await first.GetAsync(user, "/status");
                readLatencies.Add(("GET /status", watch.Elapsed.TotalMilliseconds));
                watch.Restart();
                var profile = await first.GetAsync(user, "/profile");
                readLatencies.Add(("GET /profile", watch.Elapsed.TotalMilliseconds));
                watch.Restart();
                var rows = await RecomputeData.AllMetricsAsync(db, user);
                readLatencies.Add(("lettura diretta delle metriche", watch.Elapsed.TotalMilliseconds));
                Assert.Equal("recomputing", statusNow.Json.GetProperty("state").GetString());
                Assert.Equal(200, profile.Code);
                Assert.Equal(200, rows.Count);
            }
        }   // arresto ordinato dell'host: il cancello si annulla e il lavoro torna in coda

        output.WriteLine($"Letture con il ricalcolo a meta' (ms): {string.Join("; ", readLatencies.GroupBy(r => r.Read).Select(g => $"{g.Key} max {g.Max(r => r.Millis):0}"))}");

        var interrupted = await RecomputeData.JobAsync(db, user, jobId);
        Assert.Equal(("queued", StopAfter), (interrupted.State, interrupted.Processed));   // esattamente quanto confermato: ne' una in piu' ne' una in meno
        Assert.NotNull(interrupted.CursorActivityId);

        // --- Secondo host: nessun cancello; riprende dal cursore e conclude.
        var resumed = Stopwatch.StartNew();
        await using (var second = await ApiRig.StartAsync(db, nats, extraSettings: WorkerOn))
        {
            await RecomputeData.WaitUntilAsync(
                async () => (await RecomputeData.JobAsync(db, user, jobId)).State == "completed", "il lavoro deve concludersi", seconds: (int)Limit.TotalSeconds);
            resumed.Stop();
            var done = await RecomputeData.JobAsync(db, user, jobId);
            Assert.Equal(inRange, done.Processed);
            var idle = StatusOf(await second.GetAsync(user, "/status"));
            Assert.Equal(("idle", 0), (idle.GetProperty("state").GetString(), idle.GetProperty("openJobs").GetInt32()));
        }

        output.WriteLine($"Ripresa fino alla fine: {resumed.Elapsed.TotalSeconds:0.0} s per le {inRange - interrupted.Processed} attivita' rimaste.");

        // Solo l'intervallo del lavoro e' stato rivisto; il risultato (metriche, record, proposte di soglia) e' uguale a quello dell'utente
        // calcolato in un colpo con lo stesso profilo.
        var rowsAfter = await RecomputeData.AllMetricsAsync(db, user);
        var expected = await RecomputeData.AllMetricsAsync(db, scratch);
        Assert.Equal(200, rowsAfter.Count);
        foreach (var (externalId, row) in rowsAfter)
        {
            var index = int.Parse(externalId[4..], System.Globalization.CultureInfo.InvariantCulture);
            var inJob = Synthetic.StartOf(index) >= new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
            Assert.Equal(inJob ? ApiRig.DefaultNow.UtcDateTime : TestCalculator.Now.UtcDateTime, row.ComputedAt);
            Assert.Equal(Normalize(expected[externalId]), Normalize(row));
        }

        var efforts = await RecomputeData.AllBestEffortsAsync(db, user);
        var expectedEfforts = await RecomputeData.AllBestEffortsAsync(db, scratch);
        Assert.Equal(expectedEfforts.Count, efforts.Count);
        Assert.All(efforts, e => Assert.Equal(expectedEfforts[e.Key], e.Value));
        var proposals = await RecomputeData.ProposalSummaryAsync(db, user);
        output.WriteLine($"Proposte di soglia a fine ricalcolo: {proposals.Count} ({string.Join(", ", proposals)}).");
        Assert.Equal(await RecomputeData.ProposalSummaryAsync(db, scratch), proposals);
    }

    private static int AlgorithmInfo() => Metrica.Analytics.Formulas.AlgorithmInfo.Version;

    [Fact]
    public async Task TheWorker_StartsOnItsOwn_RunsVersionMaintenanceAtStartup_AndStopsGracefully()
    {
        await ResetAsync();
        var user = Guid.NewGuid();
        await Synthetic.BaseProfileAsync(db, user);
        await Synthetic.SeedAsync(db, user, 4, version: 0);   // risultati di una versione precedente alla corrente
        await using var rig = await ApiRig.StartAsync(db, nats, extraSettings: WorkerOn);

        await RecomputeData.WaitUntilAsync(
            async () => (await RecomputeData.JobsAsync(db, user)).Any(j => j.State == "completed"), "il lavoro per la versione deve concludersi", seconds: 60);

        var job = Assert.Single(await RecomputeData.JobsAsync(db, user));
        Assert.Equal(("algorithm-version *..* completed", 4, Metrica.Analytics.Formulas.AlgorithmInfo.Version), (RecomputeData.Interval(job), job.Processed, job.AlgorithmVersion));
        Assert.All((await RecomputeData.AllMetricsAsync(db, user)).Values, m => Assert.Equal(Metrica.Analytics.Formulas.AlgorithmInfo.Version, m.AlgorithmVersion));
        var worker = rig.Host.Services.GetServices<IHostedService>().OfType<RecomputeWorker>().Single();
        Assert.False(worker.ExecuteTask!.IsCompleted);   // gira ancora, in attesa di lavoro
    }

    [Fact]
    public async Task WithTheWorkerOff_NothingIsExecuted_AndTheServiceEndsAtOnceWithoutTouchingTheDatabase()
    {
        await ResetAsync();
        var user = Guid.NewGuid();
        await Synthetic.BaseProfileAsync(db, user);
        await Synthetic.SeedAsync(db, user, 3, version: 0);
        var jobId = await RecomputeData.InsertJobAsync(db, user, "profile:ftp", null, null);
        await using var rig = await ApiRig.StartAsync(db, nats);   // predefinito degli host di prova: spento

        var worker = rig.Host.Services.GetServices<IHostedService>().OfType<RecomputeWorker>().Single();
        await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(1500);

        Assert.True(worker.ExecuteTask.IsCompletedSuccessfully);
        var job = await RecomputeData.JobAsync(db, user, jobId);
        Assert.Equal(("queued", 0), (job.State, job.Processed));
        Assert.Single(await RecomputeData.JobsAsync(db, user));   // nemmeno il lavoro per la versione
    }

    // ------------------------------------------------------------------ GET /status

    [Fact]
    public async Task Status_CountsOnlyOpenJobsOfTheTokenUser_WithNoPersonalData()
    {
        await ResetAsync();
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        await using var rig = await ApiRig.StartAsync(db, nats);

        var empty = await rig.GetAsync(alice, "/status");
        Assert.Equal(200, empty.Code);
        Assert.Equal("application/json", empty.ContentType);
        Assert.Equal(["algorithmVersion", "openJobs", "state"], empty.Json.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(("idle", 0, AlgorithmInfo()), (empty.Json.GetProperty("state").GetString(), empty.Json.GetProperty("openJobs").GetInt32(), empty.Json.GetProperty("algorithmVersion").GetInt32()));

        await RecomputeData.InsertJobAsync(db, alice, "profile:ftp", null, null, "queued");
        await RecomputeData.InsertJobAsync(db, alice, "zones:hr", null, null, "running");
        await RecomputeData.InsertJobAsync(db, alice, "profile:weight", null, null, "completed");
        await RecomputeData.InsertJobAsync(db, alice, "profile:css", null, null, "failed");
        await RecomputeData.InsertJobAsync(db, bob, "profile:ftp", null, null, "completed");

        var aliceStatus = await rig.GetAsync(alice, "/status");
        var bobStatus = await rig.GetAsync(bob, "/status");

        Assert.Equal(("recomputing", 2), (aliceStatus.Json.GetProperty("state").GetString(), aliceStatus.Json.GetProperty("openJobs").GetInt32()));
        Assert.Equal(("idle", 0), (bobStatus.Json.GetProperty("state").GetString(), bobStatus.Json.GetProperty("openJobs").GetInt32()));
        foreach (var body in new[] { aliceStatus.Body, bobStatus.Body, empty.Body })
        {
            Assert.DoesNotContain(alice.ToString(), body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(bob.ToString(), body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("profile", body, StringComparison.Ordinal);
        }

        // L'utente viene solo dal token, mai da query o intestazioni.
        var spoofed = await rig.SendAsync(bob, HttpMethod.Get, $"/status?userId={alice}", headers: [("X-User-Id", alice.ToString())]);
        Assert.Equal("idle", spoofed.Json.GetProperty("state").GetString());

        // Lo stesso servizio che T15 usera' per le letture.
        await using var scope = rig.Host.Services.CreateAsyncScope();
        var status = scope.ServiceProvider.GetRequiredService<IRecomputeStatus>();
        Assert.True(await status.IsRecomputingAsync(alice, default));
        Assert.False(await status.IsRecomputingAsync(bob, default));
        Assert.Equal(2, (await status.GetAsync(alice, default)).OpenJobs);
    }

    [Fact]
    public async Task Status_RequiresTheAnalyticsAudience_AndAWrongMethodIs404()
    {
        await using var rig = await ApiRig.StartAsync(db, nats);

        Assert.Equal(401, (await rig.GetAsync(null, "/status")).Code);
        foreach (var audience in new[] { ApiAudiences.Activities, ApiAudiences.Ingestion, ApiAudiences.Identity })
        {
            var wrong = await rig.SendAsync(Guid.NewGuid(), HttpMethod.Get, "/status", audience: audience);
            Assert.Equal((401, string.Empty), (wrong.Code, wrong.Body));
        }

        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Delete })
        {
            Assert.Equal(404, (await rig.SendAsync(Guid.NewGuid(), method, "/status")).Code);
        }
    }

    // ------------------------------------------------------------------ riservatezza

    [Fact]
    public async Task TheBackgroundRecompute_LogsNoProfileValuesUserIdsOrStreamData_EvenAtTraceLevel()
    {
        await ResetAsync();
        var logs = new CapturingLoggerProvider();
        var user = Guid.NewGuid();
        await Synthetic.BaseProfileAsync(db, user);
        await Synthetic.SeedAsync(db, user, 8, version: AlgorithmInfo());
        await using var rig = await ApiRig.StartAsync(db, nats, logs: logs, traceLogs: true, extraSettings: WorkerOn);

        var put = await rig.PutValueAsync(user, "ftp", "2026-01-01", 287.6543);
        Assert.Equal(201, put.Code);
        await RecomputeData.WaitUntilAsync(
            async () => (await RecomputeData.JobsAsync(db, user)).All(j => j.State == "completed"), "il lavoro deve concludersi", seconds: 60);
        Assert.Equal(8, (await RecomputeData.JobsAsync(db, user)).Single().Processed);

        var messages = logs.Messages.ToArray();
        // Controlli di sanita': il servizio ha davvero lavorato e i comandi SQL sono nei log a Trace.
        Assert.Contains(messages, m => m.Contains("Ricalcolo: lavoro", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("DbCommand", StringComparison.Ordinal));
        var all = string.Join('\n', messages);
        foreach (var secret in new[] { "287.6543", user.ToString(), user.ToString("N"), Synthetic.ExternalId(3), "1990-01-01" })
        {
            Assert.DoesNotContain(secret, all, StringComparison.OrdinalIgnoreCase);
        }
    }

    // ------------------------------------------------------------------ opzioni

    [Theory]
    [InlineData("Recompute:BatchSize", "0")]
    [InlineData("Recompute:BatchSize", "501")]
    [InlineData("Recompute:BatchSize", "abc")]
    [InlineData("Recompute:PollSeconds", "0")]
    [InlineData("Recompute:LeaseSeconds", "29")]
    [InlineData("Recompute:RetentionDays", "0")]
    [InlineData("Recompute:MaintenanceSeconds", "1")]
    [InlineData("Recompute:Enabled", "forse")]
    [InlineData("Recompute:BatchSiz", "10")]
    [InlineData("Recompute:Unknown", "1")]
    public async Task InvalidOrUnknownConfiguration_FailsAtStartup_NamingTheKey(string key, string value)
    {
        await MigratedDatabase.EnsureAsync(db);
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var host = AnalyticsHost.Development(db, nats, issuer, jwks, new Dictionary<string, string?> { [key] = value });

        var error = Record.Exception(() => host.Start());

        Assert.NotNull(error);
        var messages = new List<string>();
        for (var e = error; e is not null; e = e.InnerException)
        {
            messages.Add(e.Message);
        }

        Assert.Contains(key.Split(':')[1], string.Join(" | ", messages), StringComparison.Ordinal);
    }
}

/// <summary>Valori predefiniti, limiti e validazione delle opzioni del ricalcolo: nessun database.</summary>
[Trait("Category", "Recompute")]
public sealed class RecomputeOptionsTests
{
    private static string[] Failures(RecomputeOptions options) =>
        [.. new RecomputeOptionsValidator().Validate(null, options).Failures ?? []];

    [Fact]
    public void Defaults_AreOnWithTheDocumentedValues()
    {
        var options = new RecomputeOptions();

        Assert.True(options.Enabled);
        Assert.Equal((25, 5, 120, 30, 3600), (options.BatchSize, options.PollSeconds, options.LeaseSeconds, options.RetentionDays, options.MaintenanceSeconds));
        Assert.Empty(Failures(options));
    }

    [Theory]
    [InlineData("BatchSize", 1, true)]
    [InlineData("BatchSize", 500, true)]
    [InlineData("BatchSize", 0, false)]
    [InlineData("BatchSize", 501, false)]
    [InlineData("PollSeconds", 1, true)]
    [InlineData("PollSeconds", 3600, true)]
    [InlineData("PollSeconds", 0, false)]
    [InlineData("PollSeconds", 3601, false)]
    [InlineData("LeaseSeconds", 30, true)]
    [InlineData("LeaseSeconds", 86400, true)]
    [InlineData("LeaseSeconds", 29, false)]
    [InlineData("LeaseSeconds", 86401, false)]
    [InlineData("RetentionDays", 1, true)]
    [InlineData("RetentionDays", 3650, true)]
    [InlineData("RetentionDays", 0, false)]
    [InlineData("RetentionDays", 3651, false)]
    [InlineData("MaintenanceSeconds", 10, true)]
    [InlineData("MaintenanceSeconds", 86400, true)]
    [InlineData("MaintenanceSeconds", 9, false)]
    [InlineData("MaintenanceSeconds", 86401, false)]
    public void EachNumericOption_HasItsLimits_AndTheFailureNamesTheKey(string key, int value, bool valid)
    {
        var options = new RecomputeOptions();
        typeof(RecomputeOptions).GetProperty(key)!.SetValue(options, value);

        var failures = Failures(options);

        Assert.Equal(valid, failures.Length == 0);
        if (!valid)
        {
            Assert.Contains($"'Recompute:{key}'", Assert.Single(failures), StringComparison.Ordinal);
        }
    }
}
