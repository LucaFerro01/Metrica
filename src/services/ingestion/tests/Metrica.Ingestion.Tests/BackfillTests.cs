using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Metrica.Contracts;
using Metrica.Ingestion.Jobs;
using Metrica.Ingestion.Strava;
using Metrica.TestInfrastructure;

namespace Metrica.Ingestion.Tests;

/// <summary>Operazioni di comodo sul banco <see cref="ImportRig"/> per i test del recupero storico (T10).</summary>
internal static class BackfillRigExtensions
{
    public static readonly IReadOnlyDictionary<string, string?> PageOf10 = new Dictionary<string, string?> { ["Sync:PageSize"] = "10" };

    /// <summary>Banco con i gestori e l'hook REALI di T10 (niente sonda sull'hook), pagine da 10 attivita' e limiti larghi sul finto Strava.</summary>
    public static async Task<ImportRig> CreateBackfillRigAsync(
        TimescaleFixture db,
        bool scripted = false,
        IReadOnlyDictionary<string, string?>? settings = null,
        Action<IServiceCollection>? extra = null)
    {
        var rig = await ImportRig.CreateAsync(
            db,
            scripted,
            services =>
            {
                services.AddStravaBackfill();
                extra?.Invoke(services);
            },
            settings ?? PageOf10,
            probeLifecycle: false);
        rig.Strava.SetRateLimit(1000, 10000);
        return rig;
    }

    public static async Task<SyncStartResult> StartSyncAsync(this ImportRig rig, bool allowRevoked = false, DateTimeOffset? connectionEventAt = null)
    {
        await using var scope = rig.Harness.NewScope();
        return await scope.ServiceProvider.GetRequiredService<StravaSyncStarter>().StartAsync(rig.UserId, allowRevoked, connectionEventAt);
    }

    public static async Task<StravaSyncResponse> ReadSyncAsync(this ImportRig rig)
    {
        await using var scope = rig.Harness.NewScope();
        return await scope.ServiceProvider.GetRequiredService<StravaSyncReader>().ReadAsync(rig.UserId);
    }

    public static async Task<List<SyncJob>> UserJobsAsync(this ImportRig rig) =>
        (await rig.Harness.AllJobsAsync()).Where(j => j.UserId == rig.UserId).ToList();

    public static async Task<int> PendingJobsAsync(this ImportRig rig) =>
        (await rig.UserJobsAsync()).Count(j => j.State is SyncJobStates.Queued or SyncJobStates.Running);

    /// <summary>
    /// Esegue i lavori uno alla volta finche' ce ne sono di pronti; con <paramref name="advanceWhenIdle"/> fa avanzare l'orologio quando restano
    /// lavori in coda non ancora pronti (backoff, pausa). Si ferma prima di un passo se <paramref name="stopWhen"/> e' vera.
    /// </summary>
    public static async Task DrainAsync(
        this ImportRig rig,
        TimeSpan? advanceWhenIdle = null,
        Func<Task<bool>>? stopWhen = null,
        Func<Task>? afterEachStep = null,
        int maxSteps = 600)
    {
        for (var step = 0; step < maxSteps; step++)
        {
            if (stopWhen is not null && await stopWhen())
            {
                return;
            }

            if (await rig.Worker.RunOnceAsync())
            {
                if (afterEachStep is not null)
                {
                    await afterEachStep();
                }

                continue;
            }

            if (advanceWhenIdle is null || await rig.PendingJobsAsync() == 0)
            {
                return;
            }

            rig.Harness.Clock.Advance(advanceWhenIdle.Value);
        }

        throw new InvalidOperationException("Il recupero non si e' fermato entro il numero massimo di passi.");
    }

    public static async Task<List<string>> ImportedIdsAsync(this ImportRig rig) =>
        (await rig.PublishedAsync<ActivityImported>(EventNames.ActivityImported)).Select(e => e.Data.ExternalId).ToList();

    /// <summary>Attivita' del finto Strava con inizio <paramref name="daysAgo"/> giorni prima dell'orologio del banco.</summary>
    public static StravaActivityScript ActivityDaysAgo(this ImportRig rig, double daysAgo) =>
        TestStravaServer.NewActivity(rig.Now.AddDays(-daysAgo), points: 3, segments: 0);

    public static StravaActivityScript ActivityMonthsAgo(this ImportRig rig, int months, int extraDays = 0) =>
        TestStravaServer.NewActivity(rig.Now.AddMonths(-months).AddDays(-extraDays), points: 3, segments: 0);

    public static Task SetStateRowAsync(this ImportRig rig, string status, Guid? syncId = null) => rig.SetSyncStateAsync(status, syncId);
}

/// <summary>
/// Recupero storico, stato e risincronizzazione (T10; REQ-011..REQ-014, DEC-006, DEC-008, DEC-013, DEC-015, DEC-018) con i finti Strava e identity, il
/// database vero e il worker pilotato a mano (orologio manuale).
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Backfill")]
public sealed class BackfillTests(TimescaleFixture db)
{
    [Fact]
    public async Task Backfill_30ActivitiesWith5OutsideTheWindow_ImportsOnlyThe25_AndCompletesOnlyWhenNothingIsLeft()
    {
        await using var rig = await RigAsync();
        var inWindow = Enumerable.Range(1, 25).Select(i => rig.ActivityDaysAgo(i)).ToList();
        var outside = Enumerable.Range(0, 5).Select(i => rig.ActivityMonthsAgo(13, i)).ToList();
        rig.Strava.SetActivities(inWindow.Concat(outside));

        var started = await rig.StartSyncAsync();
        Assert.Equal(SyncStartOutcome.Started, started.Outcome);
        var initial = await rig.SyncStateAsync();
        Assert.NotNull(initial);
        Assert.Equal(StravaSyncStatus.Running, initial.Status);
        Assert.Equal(started.SyncId, initial.SyncId);
        Assert.Equal(rig.Now, initial.WindowEnd);
        Assert.Equal(rig.Now.AddMonths(-12), initial.WindowStart);
        Assert.Equal((1, 0, 0, 0), (initial.NextPage, initial.FoundCount, initial.ImportedCount, initial.FailedCount));
        var firstJob = Assert.Single(await rig.UserJobsAsync());
        Assert.Equal("backfill_page", firstJob.Kind);
        Assert.Equal(started.SyncId, firstJob.SyncId);
        Assert.Equal(SyncJobPriority.Low, firstJob.Priority);

        // Mai «completed» tra una pagina e l'altra, ne' mentre resta un lavoro della sincronizzazione (DEC-018).
        await rig.DrainAsync(afterEachStep: async () =>
        {
            var state = await rig.SyncStateAsync();
            if (await rig.PendingJobsAsync() > 0)
            {
                Assert.Equal(StravaSyncStatus.Running, state!.Status);
            }
        });

        var final = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Completed, final!.Status);
        Assert.Equal((25, 25, 0), (final.FoundCount, final.ImportedCount, final.FailedCount));
        Assert.Null(final.ErrorCode);
        Assert.Equal(rig.Now, final.LastSyncedAt);
        Assert.Equal(inWindow.Select(a => a.Id.ToString()).Order(), (await rig.ImportedIdsAsync()).Order());

        var lists = rig.Strava.ApiRequestsEndingWith("/athlete/activities");
        Assert.Equal([1, 2, 3], lists.Select(r => int.Parse(r.Query["page"], CultureInfo.InvariantCulture)));
        Assert.All(lists, r =>
        {
            Assert.Equal(initial.WindowEnd.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), r.Query["before"]);   // before fisso
            Assert.Equal("10", r.Query["per_page"]);
        });
        foreach (var old in outside)
        {
            Assert.DoesNotContain(rig.Strava.ApiRequests, r => r.Path.Contains("/activities/" + old.Id, StringComparison.Ordinal));
        }

        Assert.All(await rig.UserJobsAsync(), j => Assert.Equal(SyncJobStates.Succeeded, j.State));
        Assert.Equal(3, (await rig.UserJobsAsync()).Count(j => j.Kind == "backfill_page"));   // tre pagine
        Assert.Equal(25, (await rig.UserJobsAsync()).Count(j => j.Kind == "activity_fetch"));

        // Privacy (REQ-026): nei log nessun utente, token, id di atleta o di attivita'.
        var texts = rig.Logs.AllText.ToList();
        LeakCheck.AssertNoSecrets(
            texts,
            [rig.UserId.ToString(), rig.Athlete.AccessToken, rig.Athlete.RefreshToken, rig.Athlete.AthleteId.ToString(CultureInfo.InvariantCulture), .. inWindow.Select(a => a.Id.ToString())],
            "recupero storico");
    }

    [Fact]
    public async Task Backfill_WithEveryActivityInTheWindow_ReadsOneMoreEmptyPageAndThenFinishes()
    {
        await using var rig = await RigAsync();
        rig.Strava.SetActivities(Enumerable.Range(1, 20).Select(i => rig.ActivityDaysAgo(i)));   // due pagine piene da 10

        await rig.StartSyncAsync();
        await rig.DrainAsync();

        var state = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Completed, state!.Status);
        Assert.Equal((20, 20), (state.FoundCount, state.ImportedCount));
        Assert.Equal(3, rig.Strava.ApiRequestsEndingWith("/athlete/activities").Count);   // la terza e' vuota
    }

    [Fact]
    public async Task Backfill_WithNoActivities_CompletesRightAway()
    {
        await using var rig = await RigAsync();
        rig.Strava.SetActivities([]);

        await rig.StartSyncAsync();
        await rig.DrainAsync();

        var state = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Completed, state!.Status);
        Assert.Equal((0, 0, 0), (state.FoundCount, state.ImportedCount, state.FailedCount));
        Assert.NotNull(state.LastSyncedAt);
    }

    [Fact]
    public async Task Backfill_AfterACrashBetweenTheCommitAndTheClosureOfAPage_ResumesWithoutDuplicates()
    {
        await using var rig = await RigAsync();
        var activities = Enumerable.Range(1, 25).Select(i => rig.ActivityDaysAgo(i)).ToList();
        rig.Strava.SetActivities(activities);
        await rig.StartSyncAsync();
        await rig.DrainAsync(stopWhen: async () => (await rig.SyncStateAsync())!.NextPage == 2);   // pagina 1 elaborata

        // Il lavoro della pagina 2 viene eseguito e confermato, ma il processo cade prima di chiuderlo.
        var page2 = Assert.Single(await rig.UserJobsAsync(), j => j.Kind == "backfill_page" && j.State == SyncJobStates.Queued);
        await using (var scope = rig.Harness.NewScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<IngestionDbContext>();
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE ingestion.sync_jobs SET state = 'running', attempts = 1, locked_until = {rig.Now.AddSeconds(120)} WHERE id = {page2.Id}");
            var leased = await rig.Harness.JobAsync(page2.Id);
            var handler = scope.ServiceProvider.GetServices<ISyncJobHandler>().Single(h => h.Kind == "backfill_page");
            Assert.Equal(JobOutcome.Succeeded, (await handler.HandleAsync(leased, CancellationToken.None)).Outcome);
        }

        var afterCrash = await rig.SyncStateAsync();
        Assert.Equal(3, afterCrash!.NextPage);
        var foundAfterCrash = afterCrash.FoundCount;

        // Riavvio: il lease scade, il lavoro riparte, vede la pagina gia' elaborata e non la ripete.
        rig.Harness.Clock.Advance(TimeSpan.FromSeconds(200));
        await rig.DrainAsync();

        var final = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Completed, final!.Status);
        Assert.Equal(25, final.FoundCount);
        Assert.True(foundAfterCrash < 25);
        var ids = await rig.ImportedIdsAsync();
        Assert.Equal(25, ids.Count);
        Assert.Equal(25, ids.Distinct().Count());
        Assert.Equal(1, rig.Strava.ApiRequestsEndingWith("/athlete/activities").Count(r => r.Query["page"] == "2"));   // la pagina 2 non si rilegge
        Assert.Equal(SyncJobStates.Succeeded, (await rig.Harness.JobAsync(page2.Id)).State);
    }

    [Fact]
    public async Task Backfill_AReplayedPageJob_IsSkippedAndChangesNothing()
    {
        await using var rig = await RigAsync();
        rig.Strava.SetActivities(Enumerable.Range(1, 25).Select(i => rig.ActivityDaysAgo(i)));
        var started = await rig.StartSyncAsync();
        await rig.DrainAsync(stopWhen: async () => (await rig.SyncStateAsync())!.NextPage == 2);
        var before = await rig.SyncStateAsync();
        var listsBefore = rig.Strava.ApiRequestsEndingWith("/athlete/activities").Count;

        // Un secondo lavoro per la pagina 1 (ad esempio ripreso dopo un riavvio): nulla da fare.
        var replay = await rig.EnqueueAsync(new NewSyncJob("backfill_page", "{\"page\":1}", SyncJobPriority.High, rig.UserId, started.SyncId));
        Assert.True(await rig.Worker.RunOnceAsync());

        Assert.Equal(SyncJobStates.Succeeded, (await rig.Harness.JobAsync(replay)).State);
        var after = await rig.SyncStateAsync();
        Assert.Equal((before!.NextPage, before.FoundCount), (after!.NextPage, after.FoundCount));
        Assert.Equal(listsBefore, rig.Strava.ApiRequestsEndingWith("/athlete/activities").Count);
    }

    [Fact]
    public async Task Backfill_WhenStravaAnswers429InTheMiddle_PausesWithoutLosingWork_ThenResumes()
    {
        await using var rig = await RigAsync();
        var activities = Enumerable.Range(1, 25).Select(i => rig.ActivityDaysAgo(i)).ToList();
        rig.Strava.SetActivities(activities);
        await rig.StartSyncAsync();
        await rig.DrainAsync(stopWhen: async () => (await rig.SyncStateAsync())!.NextPage == 2);

        var beforePause = await rig.SyncStateAsync();
        rig.Strava.EnqueueApiFault(StravaApiFault.TooManyRequests);
        await rig.DrainAsync();   // il primo 429 mette in pausa; i lavori successivi vengono rinviati al reset

        var paused = await rig.ReadSyncAsync();
        Assert.Equal(StravaSyncStatus.Running, paused.Status);   // «in pausa» non e' uno stato salvato (DEC-018)
        Assert.NotNull(paused.PausedUntil);
        Assert.True(paused.PausedUntil > rig.Now);
        var duringPause = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Running, duringPause!.Status);
        Assert.Equal((beforePause!.NextPage, beforePause.FoundCount), (duringPause.NextPage, duringPause.FoundCount));   // la pausa non salva alcun avanzamento
        var jobs = await rig.UserJobsAsync();
        Assert.DoesNotContain(jobs, j => j.State == SyncJobStates.Failed);
        Assert.All(jobs.Where(j => j.State == SyncJobStates.Queued), j => Assert.True(j.NextAttemptAt >= paused.PausedUntil, "rinviato al reset"));
        Assert.All(jobs, j => Assert.True(j.Attempts <= 1, "una pausa non consuma tentativi"));

        rig.Harness.Clock.Advance(paused.PausedUntil.Value - rig.Now + TimeSpan.FromSeconds(1));
        Assert.Null((await rig.ReadSyncAsync()).PausedUntil);
        await rig.DrainAsync();

        var final = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Completed, final!.Status);
        Assert.Equal((25, 25, 0), (final.FoundCount, final.ImportedCount, final.FailedCount));
        var ids = await rig.ImportedIdsAsync();
        Assert.Equal(25, ids.Distinct().Count());
        Assert.Equal(25, ids.Count);
    }

    [Fact]
    public async Task Resync_AfterCompletion_StartsANewSyncWithResetCounters_AndRepublishesNothingUnchanged()
    {
        await using var rig = await RigAsync();
        rig.Strava.SetActivities(Enumerable.Range(1, 12).Select(i => rig.ActivityDaysAgo(i)));
        var first = await rig.StartSyncAsync();
        await rig.DrainAsync();
        Assert.Equal(12, (await rig.ImportedIdsAsync()).Count);
        rig.Harness.Clock.Advance(TimeSpan.FromHours(2));

        var second = await rig.StartSyncAsync();

        Assert.Equal(SyncStartOutcome.Started, second.Outcome);
        Assert.NotEqual(first.SyncId, second.SyncId);
        var restarted = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Running, restarted!.Status);
        Assert.Equal(second.SyncId, restarted.SyncId);
        Assert.Equal((1, 0, 0, 0), (restarted.NextPage, restarted.FoundCount, restarted.ImportedCount, restarted.FailedCount));
        Assert.Equal(rig.Now, restarted.WindowEnd);

        await rig.DrainAsync();

        var final = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Completed, final!.Status);
        Assert.Equal(12, final.FoundCount);
        Assert.Equal(0, final.ImportedCount);   // contenuto invariato: tutti `skipped`, nessun doppione
        Assert.Equal(12, (await rig.ImportedIdsAsync()).Count);
    }

    [Fact]
    public async Task Start_WhileRunning_DoesNotCreateAnotherSync()
    {
        await using var rig = await RigAsync();
        rig.Strava.SetActivities([rig.ActivityDaysAgo(1)]);
        var first = await rig.StartSyncAsync();

        var second = await rig.StartSyncAsync();
        var third = await Task.WhenAll(rig.StartSyncAsync(), rig.StartSyncAsync());

        Assert.Equal(SyncStartOutcome.AlreadyRunning, second.Outcome);
        Assert.All(third, r => Assert.Equal(SyncStartOutcome.AlreadyRunning, r.Outcome));
        Assert.Equal(first.SyncId, (await rig.SyncStateAsync())!.SyncId);
        Assert.Single(await rig.UserJobsAsync());
    }

    [Fact]
    public async Task Start_ConcurrentFirstStarts_CreateExactlyOneSync()
    {
        await using var rig = await RigAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => rig.StartSyncAsync()));

        Assert.Equal(1, results.Count(r => r.Outcome == SyncStartOutcome.Started));
        Assert.Equal(3, results.Count(r => r.Outcome == SyncStartOutcome.AlreadyRunning));
        Assert.Single(await rig.UserJobsAsync());
    }

    [Fact]
    public async Task Start_ForARevokedUser_IsRefusedUnlessTheCallerAllowsIt()
    {
        await using var rig = await RigAsync();
        await rig.SetStateRowAsync(StravaSyncStatus.Revoked);

        var refused = await rig.StartSyncAsync();
        Assert.Equal(SyncStartOutcome.Revoked, refused.Outcome);
        Assert.Equal(StravaSyncStatus.Revoked, (await rig.SyncStateAsync())!.Status);
        Assert.Empty(await rig.UserJobsAsync());

        var eventAt = rig.Now.AddMinutes(5);
        var allowed = await rig.StartSyncAsync(allowRevoked: true, connectionEventAt: eventAt);
        var state = await rig.SyncStateAsync();
        Assert.Equal(SyncStartOutcome.Started, allowed.Outcome);
        Assert.Equal(StravaSyncStatus.Running, state!.Status);
        Assert.Equal(eventAt, state.LastConnectionEventAt);
        Assert.Single(await rig.UserJobsAsync());
    }

    [Fact]
    public async Task Start_FromAnErrorState_ClearsTheErrorAndCancelsLeftoverSyncJobs()
    {
        await using var rig = await RigAsync();
        rig.Strava.SetActivities([rig.ActivityDaysAgo(1)]);
        var oldSync = Guid.NewGuid();
        await rig.SetStateRowAsync(StravaSyncStatus.Error, oldSync);
        await using (var scope = rig.Harness.NewScope())
        {
            await scope.ServiceProvider.GetRequiredService<IngestionDbContext>().Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE ingestion.strava_sync_state SET error_code = 'reauth-required' WHERE user_id = {rig.UserId}");
        }

        var stale = await rig.EnqueueAsync(StravaImportJobs.Fetch(rig.UserId, 42, oldSync, SyncJobPriority.Low));
        var webhook = await rig.EnqueueAsync(StravaImportJobs.Fetch(rig.UserId, 43, null, SyncJobPriority.High));

        var started = await rig.StartSyncAsync();

        Assert.Equal(SyncStartOutcome.Started, started.Outcome);
        Assert.Equal(SyncJobStates.Cancelled, (await rig.Harness.JobAsync(stale)).State);   // non occupa la chiave di deduplica del nuovo recupero
        Assert.Equal(SyncJobStates.Queued, (await rig.Harness.JobAsync(webhook)).State);    // i lavori del webhook non si toccano
        var state = await rig.SyncStateAsync();
        Assert.Null(state!.ErrorCode);
        Assert.Equal(StravaSyncStatus.Running, state.Status);
    }

    [Theory]
    [InlineData(IdentityTokenOutcome.ReauthRequired)]
    [InlineData(IdentityTokenOutcome.NotLinked)]
    public async Task ReauthRequired_OnTheFirstPage_TurnsTheStateToError_AndCancelsTheUsersJobs(IdentityTokenOutcome outcome)
    {
        await using var rig = await RigAsync();
        rig.Strava.SetActivities([rig.ActivityDaysAgo(1)]);
        rig.Identity.SetUser(rig.UserId, outcome);
        await rig.StartSyncAsync();
        var later = await rig.EnqueueAsync(StravaImportJobs.Fetch(rig.UserId, 77, null, SyncJobPriority.High) with { NotBefore = rig.Now.AddHours(1) });

        Assert.True(await rig.Worker.RunOnceAsync());

        var state = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Error, state!.Status);
        Assert.Equal("reauth-required", state.ErrorCode);
        Assert.Equal(SyncJobStates.Cancelled, (await rig.Harness.JobAsync(later)).State);
        Assert.All(await rig.UserJobsAsync(), j => Assert.Equal(SyncJobStates.Cancelled, j.State));
        Assert.Equal(0, rig.Strava.ApiRequestCount);
        Assert.Empty(await rig.PublishedAsync<ActivityImported>(EventNames.ActivityImported));
        var shown = await rig.ReadSyncAsync();
        Assert.Equal((StravaSyncStatus.Error, "reauth-required"), (shown.Status, shown.ErrorCode));
        Assert.Null(shown.PausedUntil);
    }

    [Fact]
    public async Task ReauthRequired_InTheMiddleOfTheSync_ErrorsTheStateAndStopsEverything()
    {
        await using var rig = await RigAsync();
        rig.Strava.SetActivities(Enumerable.Range(1, 25).Select(i => rig.ActivityDaysAgo(i)));
        await rig.StartSyncAsync();
        await rig.DrainAsync(stopWhen: async () => (await rig.SyncStateAsync())!.NextPage == 2);
        Assert.True(await rig.PendingJobsAsync() > 0);

        rig.Identity.SetUser(rig.UserId, IdentityTokenOutcome.ReauthRequired);
        await rig.DrainAsync();

        var state = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Error, state!.Status);
        Assert.Equal("reauth-required", state.ErrorCode);
        Assert.Equal(0, await rig.PendingJobsAsync());
        Assert.True((await rig.ImportedIdsAsync()).Count < 25);
        Assert.NotEqual(StravaSyncStatus.Completed, (await rig.SyncStateAsync())!.Status);
    }

    [Theory]
    [InlineData("read,activity:read_all", false)]
    [InlineData("read activity:read_all", false)]
    [InlineData("activity:read_all", false)]
    [InlineData("read,activity:read_all,profile:read_all", false)]
    [InlineData("read,activity:read", true)]
    [InlineData("read", true)]
    [InlineData("", true)]
    [InlineData("activity:read_all_extra", true)]
    public async Task Scope_IsComparedTokenByToken_AndAMissingActivityReadAllIsAnError(string scope, bool missing)
    {
        await using var rig = await RigAsync();
        rig.Strava.SetActivities([rig.ActivityDaysAgo(1)]);
        rig.Identity.LinkUser(rig.UserId, rig.Athlete with { Scope = scope });
        await rig.StartSyncAsync();

        await rig.DrainAsync();

        var state = await rig.SyncStateAsync();
        if (missing)
        {
            Assert.Equal(StravaSyncStatus.Error, state!.Status);
            Assert.Equal("missing-scope", state.ErrorCode);
            Assert.Equal(0, rig.Strava.ApiRequestCount);
            Assert.Equal(0, await rig.PendingJobsAsync());
        }
        else
        {
            Assert.Equal(StravaSyncStatus.Completed, state!.Status);
            Assert.Equal(1, state.ImportedCount);
        }
    }

    [Fact]
    public async Task ForbiddenOnTheList_IsAMissingScopeError()
    {
        await using var rig = await RigAsync();
        rig.Strava.SetActivities([rig.ActivityDaysAgo(1)]);
        rig.Strava.EnqueueApiFault(StravaApiFault.Forbidden);
        await rig.StartSyncAsync();

        await rig.DrainAsync();

        var state = await rig.SyncStateAsync();
        Assert.Equal((StravaSyncStatus.Error, "missing-scope"), (state!.Status, state.ErrorCode));
    }

    [Fact]
    public async Task FailedFetchJobs_AreCountedInFailedCount_AndDoNotBlockCompletion()
    {
        await using var rig = await RigAsync(scripted: true);
        var script = rig.Scripted!;
        script.ListPage = page => page == 1
            ? [new StravaActivitySummary(101, rig.Now.AddDays(-1)), new StravaActivitySummary(102, rig.Now.AddDays(-2)), new StravaActivitySummary(103, rig.Now.AddDays(-3))]
            : [];
        var baseDetail = script.Detail;
        script.Detail = id => id == 102 ? throw new StravaApiException(StravaApiError.Unavailable) : baseDetail(id);
        await rig.StartSyncAsync();

        await rig.DrainAsync(advanceWhenIdle: TimeSpan.FromMinutes(2));

        var state = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Completed, state!.Status);
        Assert.Equal((3, 2, 1), (state.FoundCount, state.ImportedCount, state.FailedCount));
        var failed = Assert.Single(await rig.UserJobsAsync(), j => j.State == SyncJobStates.Failed);
        Assert.Equal(3, failed.Attempts);
    }

    [Fact]
    public async Task OnlyJobsOfTheCurrentSync_AreCounted_AndTheLastOneCompletesIt()
    {
        await using var rig = await RigAsync();
        var activities = new[] { rig.ActivityDaysAgo(1), rig.ActivityDaysAgo(2), rig.ActivityDaysAgo(3) };
        rig.Strava.SetActivities(activities);
        var current = Guid.NewGuid();
        await rig.SetStateRowAsync(StravaSyncStatus.Running, current);

        // Lavoro del webhook (senza sync_id) e lavoro di una sincronizzazione vecchia: non entrano nei conteggi.
        await rig.RunFetchAsync(activities[0].Id, syncId: null);
        await rig.RunFetchAsync(activities[1].Id, syncId: Guid.NewGuid());
        var untouched = await rig.SyncStateAsync();
        Assert.Equal((StravaSyncStatus.Running, 0, 0, 0), (untouched!.Status, untouched.FoundCount, untouched.ImportedCount, untouched.FailedCount));

        // Un lavoro della sincronizzazione corrente, ultimo rimasto: conta e chiude la sincronizzazione.
        await rig.RunFetchAsync(activities[2].Id, current);

        var state = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Completed, state!.Status);
        Assert.Equal(1, state.ImportedCount);
        Assert.NotNull(state.LastSyncedAt);
    }

    [Fact]
    public async Task ClosingAJob_TakesTheStateLockBeforeTouchingTheJobs_SoARevocationInProgressDoesNotDeadlock()
    {
        await using var rig = await RigAsync(extra: services => services.AddScoped<ISyncJobHandler, ProbeHandler>());
        var sync = Guid.NewGuid();
        await rig.SetStateRowAsync(StravaSyncStatus.Running, sync);
        var jobId = await rig.EnqueueAsync(new NewSyncJob(ProbeHandler.TestKind, "{}", SyncJobPriority.Low, rig.UserId, sync));

        // La «revoca»: prende il lock di riga dello stato e solo dopo annulla i lavori (vincolo di ordine dei lock).
        await using var revokeScope = rig.Harness.NewScope();
        var revoke = revokeScope.ServiceProvider.GetRequiredService<IngestionDbContext>();
        await using var transaction = await revoke.Database.BeginTransactionAsync();
        await revoke.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM ingestion.strava_sync_state WHERE user_id = {rig.UserId} FOR UPDATE");

        var closing = rig.Worker.RunOnceAsync();   // il gestore di prova finisce subito; la chiusura deve aspettare il lock dello stato
        await Task.Delay(1500);   // piu' del tempo di rilevamento dei deadlock di PostgreSQL (1 s)
        Assert.False(closing.IsCompleted);
        await revoke.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE ingestion.sync_jobs SET state = 'cancelled', locked_until = NULL WHERE user_id = {rig.UserId} AND state IN ('queued', 'running')");
        await revoke.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE ingestion.strava_sync_state SET status = 'revoked' WHERE user_id = {rig.UserId}");
        await transaction.CommitAsync();

        Assert.True(await closing.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(SyncJobStates.Cancelled, (await rig.Harness.JobAsync(jobId)).State);
        var state = await rig.SyncStateAsync();
        Assert.Equal((StravaSyncStatus.Revoked, 0), (state!.Status, state.ImportedCount));   // il lavoro perso non aggiorna nulla
    }

    [Fact]
    public async Task Reader_ForAUserWithoutAState_ReportsNotStartedWithZeros()
    {
        await using var rig = await RigAsync();

        var shown = await rig.ReadSyncAsync();

        Assert.Equal(new StravaSyncResponse(StravaSyncStatus.NotStarted, 0, 0, 0, null, null, null), shown);
    }

    [Fact]
    public async Task Reader_ShowsThePauseOnlyForARunningSyncWithWorkLeft()
    {
        await using var rig = await RigAsync();
        await rig.SetStateRowAsync(StravaSyncStatus.Running, Guid.NewGuid());
        await using (var scope = rig.Harness.NewScope())
        {
            await scope.Limiter().RecordResponseAsync(null, tooManyRequests: true);   // pausa globale fino al prossimo quarto d'ora
        }

        Assert.Null((await rig.ReadSyncAsync()).PausedUntil);   // nessun lavoro in coda: nulla e' in attesa

        await rig.EnqueueAsync(StravaImportJobs.Fetch(rig.UserId, 5, null, SyncJobPriority.Low));
        var paused = (await rig.ReadSyncAsync()).PausedUntil;
        Assert.NotNull(paused);
        Assert.True(paused > rig.Now);

        rig.Harness.Clock.Advance(TimeSpan.FromMinutes(16));
        Assert.Null((await rig.ReadSyncAsync()).PausedUntil);
    }

    [Fact]
    public async Task BackfillPage_FailingForeverOnTheFirstPage_TurnsTheStateToBackfillFailed_NotCompleted()
    {
        await using var rig = await RigAsync(scripted: true);
        rig.Scripted!.ListPage = _ => throw new StravaApiException(StravaApiError.Unavailable);
        await rig.StartSyncAsync();

        await rig.DrainAsync(advanceWhenIdle: TimeSpan.FromMinutes(2));

        var state = await rig.SyncStateAsync();
        Assert.Equal((StravaSyncStatus.Error, "backfill-failed", 1), (state!.Status, state.ErrorCode, state.FailedCount));
        Assert.Equal(0, await rig.PendingJobsAsync());
        Assert.Equal(SyncJobStates.Failed, Assert.Single(await rig.UserJobsAsync()).State);
        Assert.Equal("backfill-failed", (await rig.ReadSyncAsync()).ErrorCode);
    }

    [Fact]
    public async Task BackfillPage_FailingForeverInTheMiddle_StopsTheSyncWithBackfillFailed()
    {
        await using var rig = await RigAsync(scripted: true);
        rig.Scripted!.ListPage = page => page == 1
            ? Enumerable.Range(0, 10).Select(i => new StravaActivitySummary(200 + i, rig.Now.AddDays(-1 - i))).ToList()
            : throw new StravaApiException(StravaApiError.Unavailable);
        await rig.StartSyncAsync();

        await rig.DrainAsync(advanceWhenIdle: TimeSpan.FromMinutes(2));

        var state = await rig.SyncStateAsync();
        Assert.Equal((StravaSyncStatus.Error, "backfill-failed"), (state!.Status, state.ErrorCode));
        Assert.Equal(0, await rig.PendingJobsAsync());
        Assert.NotEqual(StravaSyncStatus.Completed, state.Status);
    }

    [Fact]
    public async Task ACancelledBackfillPage_NeverCompletesTheSync_EvenWithNothingElseLeft()
    {
        await using var rig = await RigAsync();
        var sync = Guid.NewGuid();
        await rig.SetStateRowAsync(StravaSyncStatus.Running, sync);
        var job = new SyncJob { Id = Guid.NewGuid(), Kind = "backfill_page", Payload = "{\"page\":1}", State = SyncJobStates.Running, UserId = rig.UserId, SyncId = sync };

        await using (var scope = rig.Harness.NewScope())
        {
            await scope.ServiceProvider.GetRequiredService<IJobLifecycle>().OnFinishedAsync(job, new JobFinish.Cancelled(), CancellationToken.None);
        }

        Assert.Equal(StravaSyncStatus.Running, (await rig.SyncStateAsync())!.Status);
    }

    [Fact]
    public async Task BackfillPage_ForARevokedUser_IsCancelledWithoutCallingStrava()
    {
        await using var rig = await RigAsync();
        var sync = Guid.NewGuid();
        await rig.SetStateRowAsync(StravaSyncStatus.Revoked, sync);
        var id = await rig.EnqueueAsync(StravaBackfillJobs.Page(rig.UserId, sync, 1));

        Assert.True(await rig.Worker.RunOnceAsync());

        Assert.Equal(SyncJobStates.Cancelled, (await rig.Harness.JobAsync(id)).State);
        Assert.Equal(0, rig.Strava.ApiRequestCount);
        Assert.Equal(StravaSyncStatus.Revoked, (await rig.SyncStateAsync())!.Status);
    }

    [Fact]
    public async Task ListEntriesWithoutAStartDate_AreNotExcludedFromTheWindow()
    {
        await using var rig = await RigAsync(scripted: true);
        rig.Scripted!.ListPage = page => page == 1
            ? [new StravaActivitySummary(101, null), new StravaActivitySummary(102, rig.Now.AddDays(-1))]
            : [];
        await rig.StartSyncAsync();

        await rig.DrainAsync();

        var state = await rig.SyncStateAsync();
        Assert.Equal((StravaSyncStatus.Completed, 2, 2), (state!.Status, state.FoundCount, state.ImportedCount));
    }

    [Theory]
    [InlineData(StravaSyncStatus.Completed, IdentityTokenOutcome.ReauthRequired)]
    [InlineData(StravaSyncStatus.Completed, IdentityTokenOutcome.NotLinked)]
    [InlineData(StravaSyncStatus.NotStarted, IdentityTokenOutcome.ReauthRequired)]
    [InlineData(StravaSyncStatus.NotStarted, IdentityTokenOutcome.NotLinked)]
    public async Task AWebhookFetch_WithoutAUsableLink_TurnsACompletedOrNotStartedStateToError(string status, IdentityTokenOutcome outcome)
    {
        await using var rig = await RigAsync();
        await rig.SetStateRowAsync(status);
        rig.Identity.SetUser(rig.UserId, outcome);

        await rig.RunFetchAsync(4242, syncId: null);

        var state = await rig.SyncStateAsync();
        Assert.Equal((StravaSyncStatus.Error, "reauth-required"), (state!.Status, state.ErrorCode));
    }

    [Fact]
    public async Task AWebhookFetch_WithoutAUsableLink_DoesNotTouchARunningSyncOrItsJobs()
    {
        await using var rig = await RigAsync();
        var sync = Guid.NewGuid();
        await rig.SetStateRowAsync(StravaSyncStatus.Running, sync);
        var syncJob = await rig.EnqueueAsync(StravaImportJobs.Fetch(rig.UserId, 9, sync, SyncJobPriority.Low) with { NotBefore = rig.Now.AddHours(1) });
        rig.Identity.SetUser(rig.UserId, IdentityTokenOutcome.ReauthRequired);

        var webhookJob = await rig.RunFetchAsync(4242, syncId: null);

        Assert.Equal(SyncJobStates.Cancelled, (await rig.Harness.JobAsync(webhookJob)).State);
        Assert.Equal(StravaSyncStatus.Running, (await rig.SyncStateAsync())!.Status);
        Assert.Equal(SyncJobStates.Queued, (await rig.Harness.JobAsync(syncJob)).State);
    }

    [Fact]
    public async Task AnErrorOfTheSync_CancelsTheUsersJobs_ButNeverTheWebhookDeletions()
    {
        await using var rig = await RigAsync();
        rig.Identity.SetUser(rig.UserId, IdentityTokenOutcome.ReauthRequired);
        await rig.StartSyncAsync();
        var delete = await rig.EnqueueAsync(StravaImportJobs.Delete(rig.UserId, 55, rig.Now) with { NotBefore = rig.Now.AddHours(1) });
        var fetch = await rig.EnqueueAsync(StravaImportJobs.Fetch(rig.UserId, 56, null, SyncJobPriority.High) with { NotBefore = rig.Now.AddHours(1) });

        Assert.True(await rig.Worker.RunOnceAsync());

        Assert.Equal(StravaSyncStatus.Error, (await rig.SyncStateAsync())!.Status);
        Assert.Equal(SyncJobStates.Queued, (await rig.Harness.JobAsync(delete)).State);
        Assert.Equal(SyncJobStates.Cancelled, (await rig.Harness.JobAsync(fetch)).State);
    }

    [Fact]
    public async Task JobLifecycle_AfterAddStravaBackfill_IsTheSyncLifecycle()
    {
        await using var rig = await RigAsync();

        await using var scope = rig.Harness.NewScope();
        Assert.Equal("SyncLifecycle", scope.ServiceProvider.GetRequiredService<IJobLifecycle>().GetType().Name);
    }

    private Task<ImportRig> RigAsync(bool scripted = false, Action<IServiceCollection>? extra = null) =>
        BackfillRigExtensions.CreateBackfillRigAsync(db, scripted, extra: extra);
}
