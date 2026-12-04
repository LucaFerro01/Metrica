using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Metrica.Contracts;
using Metrica.Ingestion.Jobs;
using Metrica.Ingestion.Strava;
using Metrica.Messaging;
using Metrica.TestInfrastructure;

namespace Metrica.Ingestion.Tests;

/// <summary>
/// Client di Strava a copione (nessuna rete): restituisce i documenti impostati, fa avanzare l'orologio a ogni chiamata e puo' eseguire un
/// effetto collaterale (per provare le corse con una revoca o un annullamento).
/// </summary>
internal sealed class ScriptedStravaApi(ManualTimeProvider clock) : IStravaApiClient
{
    public Func<long, JsonDocument?> Detail { get; set; } = _ => StravaJson.Detail();

    public Func<long, JsonDocument?> Streams { get; set; } = _ => StravaJson.Streams();

    public TimeSpan AdvanceOnCall { get; set; }

    public Func<Task>? OnCall { get; set; }

    public List<DateTimeOffset> CallTimes { get; } = [];

    private async Task BeforeCallAsync()
    {
        CallTimes.Add(clock.GetUtcNow());
        clock.Advance(AdvanceOnCall);
        if (OnCall is { } hook)
        {
            await hook();
        }
    }

    /// <summary>Elenco restituito per numero di pagina (T10); di default il client a copione non lo supporta.</summary>
    public Func<int, IReadOnlyList<StravaActivitySummary>> ListPage { get; set; } = _ => throw new NotSupportedException();

    public Task<IReadOnlyList<StravaActivitySummary>> ListActivitiesAsync(Guid userId, DateTimeOffset before, int page, int perPage, CancellationToken cancellationToken = default) =>
        Task.FromResult(ListPage(page));

    public async Task<JsonDocument?> GetActivityAsync(Guid userId, long activityId, CancellationToken cancellationToken = default)
    {
        await BeforeCallAsync();
        return Detail(activityId);
    }

    public async Task<JsonDocument?> GetStreamsAsync(Guid userId, long activityId, CancellationToken cancellationToken = default)
    {
        await BeforeCallAsync();
        return Streams(activityId);
    }
}

/// <summary>Banco dei test dei lavori di importazione: finti Strava e identity (o client a copione), database vero, outbox, gestori e worker.</summary>
internal sealed class ImportRig : IAsyncDisposable
{
    private ImportRig(TestStravaServer strava, TestIdentityServer identity, SyncHarness harness, LogCapture logs, WorkerProbe probe, Guid userId, StravaAthleteScript athlete, ScriptedStravaApi? scripted)
    {
        Strava = strava;
        Identity = identity;
        Harness = harness;
        Logs = logs;
        Probe = probe;
        UserId = userId;
        Athlete = athlete;
        Scripted = scripted;
        Worker = ActivatorUtilities.CreateInstance<JobWorker>(harness.Services);
    }

    public TestStravaServer Strava { get; }

    public TestIdentityServer Identity { get; }

    public SyncHarness Harness { get; }

    public LogCapture Logs { get; }

    public WorkerProbe Probe { get; }

    public Guid UserId { get; }

    public StravaAthleteScript Athlete { get; }

    public ScriptedStravaApi? Scripted { get; }

    public JobWorker Worker { get; }

    public static async Task<ImportRig> CreateAsync(
        TimescaleFixture db,
        bool scripted = false,
        Action<IServiceCollection>? extra = null,
        IReadOnlyDictionary<string, string?>? settingsOverride = null,
        bool probeLifecycle = true)
    {
        var strava = await TestStravaServer.StartAsync();
        var identity = await TestIdentityServer.StartAsync();
        var userId = Guid.NewGuid();
        var athlete = strava.NextAthlete;
        identity.LinkUser(userId, athlete);

        var settings = new Dictionary<string, string?>(IdentityRig.SettingsFor(identity))
        {
            ["Sync:Enabled"] = "true",
            ["Sync:MaxAttempts"] = "3",
            ["Sync:BackoffBaseSeconds"] = "10",
            ["Sync:BackoffMaxSeconds"] = "100",
            ["Strava:ApiBaseUrl"] = strava.ApiBaseUrl,
            ["Strava:RateLimit:Per15Minutes"] = "1000",
            ["Strava:RateLimit:PerDay"] = "10000",
        };
        foreach (var (key, value) in settingsOverride ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        var logs = new LogCapture();
        var probe = new WorkerProbe();
        ScriptedStravaApi? script = null;
        var harness = await SyncHarness.CreateAsync(
            db,
            settings,
            services =>
            {
                services.AddSingleton<IHostEnvironment>(new TestHostEnvironment("Development"));
                if (scripted)
                {
                    services.AddScoped<IStravaApiClient>(sp => script!);
                }

                services.AddStravaClients();
                services.AddOutbox<IngestionDbContext>();
                extra?.Invoke(services);
                services.AddStravaImportJobs();
                services.AddSingleton(probe);
                if (probeLifecycle)
                {
                    services.AddScoped<IJobLifecycle, ProbeLifecycle>();
                }
            },
            logs);
        if (scripted)
        {
            script = new ScriptedStravaApi(harness.Clock);
        }

        return new ImportRig(strava, identity, harness, logs, probe, userId, athlete, script);
    }

    public DateTimeOffset Now => Harness.Clock.GetUtcNow();

    public async Task<Guid> EnqueueAsync(NewSyncJob job)
    {
        await using var scope = Harness.NewScope();
        return (await scope.Queue().EnqueueAsync(job))!.Value;
    }

    public Task<Guid> EnqueueFetchAsync(long activityId, Guid? syncId = null) =>
        EnqueueAsync(StravaImportJobs.Fetch(UserId, activityId, syncId, SyncJobPriority.Low));

    public async Task<Guid> RunFetchAsync(long activityId, Guid? syncId = null)
    {
        var id = await EnqueueFetchAsync(activityId, syncId);
        Assert.True(await Worker.RunOnceAsync());
        return id;
    }

    /// <summary>Eventi dell'utente nell'outbox con quel tipo, nell'ordine di scrittura.</summary>
    public async Task<List<EventEnvelope<T>>> PublishedAsync<T>(string type)
    {
        await using var scope = Harness.NewScope();
        var rows = await scope.ServiceProvider.GetRequiredService<IngestionDbContext>().Outbox
            .AsNoTracking().Where(m => m.Type == type).OrderBy(m => m.CreatedAt).ToListAsync();
        return rows
            .Select(r => JsonSerializer.Deserialize<EventEnvelope<T>>(r.Payload, ContractJson.Options)!)
            .Where(e => e.UserId == UserId)
            .ToList();
    }

    public async Task<List<StravaActivityState>> StatesAsync()
    {
        await using var scope = Harness.NewScope();
        return await scope.ServiceProvider.GetRequiredService<IngestionDbContext>().StravaActivityStates
            .AsNoTracking().Where(s => s.UserId == UserId).ToListAsync();
    }

    public async Task<StravaSyncState?> SyncStateAsync()
    {
        await using var scope = Harness.NewScope();
        return await scope.ServiceProvider.GetRequiredService<IngestionDbContext>().StravaSyncStates
            .AsNoTracking().SingleOrDefaultAsync(s => s.UserId == UserId);
    }

    public async Task SetSyncStateAsync(string status, Guid? syncId = null)
    {
        await using var scope = Harness.NewScope();
        var context = scope.ServiceProvider.GetRequiredService<IngestionDbContext>();
        context.StravaSyncStates.Add(new StravaSyncState
        {
            UserId = UserId,
            SyncId = syncId,
            Status = status,
            WindowStart = Now.AddMonths(-12),
            WindowEnd = Now,
            LastConnectionEventAt = Now,
            UpdatedAt = Now,
        });
        await context.SaveChangesAsync();
    }

    public async Task SeedActivityStateAsync(long activityId, string hash = "0123")
    {
        await using var scope = Harness.NewScope();
        var context = scope.ServiceProvider.GetRequiredService<IngestionDbContext>();
        context.StravaActivityStates.Add(new StravaActivityState { UserId = UserId, ExternalId = activityId.ToString(), ContentHash = hash, PublishedAt = Now });
        await context.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Harness.DisposeAsync();
        await Strava.DisposeAsync();
        await Identity.DisposeAsync();
    }
}

/// <summary>
/// Lavori <c>activity_fetch</c> e <c>activity_delete</c> (T09; REQ-009, REQ-015, REQ-016, DEC-009, DEC-013, DEC-017, DEC-018): pubblicazione
/// idempotente, stato per attivita', cancellazione, revoca, sincronizzazione, errori di Strava e di identity, privacy dei log.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Sync")]
public sealed class ActivityJobTests(TimescaleFixture db)
{
    private static StravaActivityScript NewActivity(int points = 5, int segments = 2, bool withStreams = true) =>
        TestStravaServer.NewActivity(StravaJson.Start, points, segments, withStreams);

    private static string Hash(ActivityImported activity) => ActivityContentHash.Compute(activity);

    [Fact]
    public async Task Fetch_PublishesOneCorrectActivityImported_InTheSameTransactionAsTheState()
    {
        await using var rig = await ImportRig.CreateAsync(db);
        var activity = NewActivity();
        rig.Strava.SetActivities([activity]);
        var fetchedAt = rig.Now;

        var jobId = await rig.RunFetchAsync(activity.Id);

        Assert.Equal(SyncJobStates.Succeeded, (await rig.Harness.JobAsync(jobId)).State);
        Assert.Equal(new JobFinish.Succeeded(JobDetails.Published), Assert.Single(rig.Probe.Finished).Finish);
        var envelope = Assert.Single(await rig.PublishedAsync<ActivityImported>(EventNames.ActivityImported));
        Assert.Equal(EnvelopeIds.ForActivity(rig.UserId, "strava", activity.Id.ToString(), fetchedAt), envelope.Id);
        Assert.Equal(1, envelope.Version);
        Assert.Equal(fetchedAt, envelope.OccurredAt);
        Assert.Equal(jobId, envelope.CorrelationId);
        var data = envelope.Data;
        Assert.Equal("strava", data.Source);
        Assert.Equal(activity.Id.ToString(), data.ExternalId);
        Assert.Equal(Sport.Run, data.Sport);
        Assert.Equal(StravaJson.Start, data.StartTime);
        Assert.Equal(fetchedAt, data.SourceUpdatedAt);
        Assert.Equal([0.0, 10, 20, 30, 40], data.Stream.TimeOffsetSeconds);
        Assert.Equal(activity.Streams!.HeartRate.Select(h => (double?)h), data.Stream.HeartRate);
        Assert.Equal(2, data.Segments!.Count);
        Assert.Equal(activity.Segments[0].SegmentName, data.Segments[0].Name);

        var state = Assert.Single(await rig.StatesAsync());
        Assert.Equal(activity.Id.ToString(), state.ExternalId);
        Assert.Equal(Hash(data), state.ContentHash);
        Assert.Equal(fetchedAt, state.PublishedAt);

        await using var scope = rig.Harness.NewScope();
        var row = await scope.ServiceProvider.GetRequiredService<IngestionDbContext>().Outbox.AsNoTracking().SingleAsync(m => m.Id == envelope.Id);
        Assert.Equal(EventNames.ActivityImportedSubject, row.Subject);
    }

    [Fact]
    public async Task Fetch_CreatesTheNotStartedSyncStateOfAUserWithoutOne_WithoutBlockingOlderLinkEvents()
    {
        await using var rig = await ImportRig.CreateAsync(db);
        var activity = NewActivity();
        rig.Strava.SetActivities([activity]);

        await rig.RunFetchAsync(activity.Id);

        var state = await rig.SyncStateAsync();
        Assert.NotNull(state);
        Assert.Equal(StravaSyncStatus.NotStarted, state.Status);
        Assert.Null(state.SyncId);
        Assert.True(state.LastConnectionEventAt <= DateTimeOffset.UnixEpoch);   // un ConnectionLinked di qualunque data si applichera' (DEC-018)
    }

    [Fact]
    public async Task Fetch_TwiceWithTheSameContent_PublishesOnce_AndTheSecondRunIsSkipped()
    {
        await using var rig = await ImportRig.CreateAsync(db);
        var activity = NewActivity();
        rig.Strava.SetActivities([activity]);
        await rig.RunFetchAsync(activity.Id);
        var firstState = Assert.Single(await rig.StatesAsync());
        rig.Harness.Clock.Advance(TimeSpan.FromMinutes(5));

        await rig.RunFetchAsync(activity.Id);

        Assert.Single(await rig.PublishedAsync<ActivityImported>(EventNames.ActivityImported));
        Assert.Equal(new JobFinish.Succeeded(JobDetails.Skipped), rig.Probe.Finished.Last().Finish);
        Assert.Equal(firstState.PublishedAt, Assert.Single(await rig.StatesAsync()).PublishedAt);   // lo stato non cambia
    }

    [Fact]
    public async Task Fetch_WithChangedContent_PublishesANewEventWithALaterSourceUpdatedAt()
    {
        await using var rig = await ImportRig.CreateAsync(db);
        var activity = NewActivity();
        rig.Strava.SetActivities([activity]);
        await rig.RunFetchAsync(activity.Id);
        rig.Harness.Clock.Advance(TimeSpan.FromMinutes(5));
        rig.Strava.UpsertActivity(activity with { Distance = activity.Distance + 250 });

        await rig.RunFetchAsync(activity.Id);

        var events = await rig.PublishedAsync<ActivityImported>(EventNames.ActivityImported);
        Assert.Equal(2, events.Count);
        Assert.NotEqual(events[0].Id, events[1].Id);
        Assert.True(events[1].Data.SourceUpdatedAt > events[0].Data.SourceUpdatedAt);
        Assert.Equal(activity.Distance + 250, events[1].Data.DistanceMeters);
        Assert.Equal(Hash(events[1].Data), Assert.Single(await rig.StatesAsync()).ContentHash);
    }

    [Fact]
    public async Task Fetch_ReturningToAnAlreadyPublishedContent_PublishesAgainWithANewId()
    {
        await using var rig = await ImportRig.CreateAsync(db);
        var a = NewActivity();
        var b = a with { Distance = a.Distance + 100 };
        rig.Strava.SetActivities([a]);
        await rig.RunFetchAsync(a.Id);
        rig.Harness.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.Strava.UpsertActivity(b);
        await rig.RunFetchAsync(a.Id);
        rig.Harness.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.Strava.UpsertActivity(a);

        await rig.RunFetchAsync(a.Id);

        var events = await rig.PublishedAsync<ActivityImported>(EventNames.ActivityImported);
        Assert.Equal(3, events.Count);
        Assert.Equal(3, events.Select(e => e.Id).Distinct().Count());
        Assert.Equal(Hash(events[0].Data), Hash(events[2].Data));   // stesso contenuto, id e versione nuovi
        Assert.True(events[2].Data.SourceUpdatedAt > events[1].Data.SourceUpdatedAt);
    }

    [Fact]
    public async Task Fetch_TakesSourceUpdatedAtBeforeTheFirstCall_AndUsesItForTheEnvelopeId()
    {
        await using var rig = await ImportRig.CreateAsync(db, scripted: true);
        var scripted = rig.Scripted!;
        scripted.AdvanceOnCall = TimeSpan.FromSeconds(7);
        var started = rig.Now;

        await rig.RunFetchAsync(4242);

        Assert.Equal([started, started.AddSeconds(7)], scripted.CallTimes);   // dettaglio e stream: due chiamate, avanzando il tempo
        var envelope = Assert.Single(await rig.PublishedAsync<ActivityImported>(EventNames.ActivityImported));
        Assert.Equal(started, envelope.Data.SourceUpdatedAt);
        Assert.Equal(EnvelopeIds.ForActivity(rig.UserId, "strava", "4242", started), envelope.Id);
    }

    [Fact]
    public async Task Fetch_WithoutStreams_PublishesTheSummaryOnly()
    {
        await using var rig = await ImportRig.CreateAsync(db);
        var activity = NewActivity(withStreams: false);
        rig.Strava.SetActivities([activity]);

        await rig.RunFetchAsync(activity.Id);

        var data = Assert.Single(await rig.PublishedAsync<ActivityImported>(EventNames.ActivityImported)).Data;
        Assert.Empty(data.Stream.TimeOffsetSeconds);
        Assert.Null(data.Stream.Latitude);
        Assert.Equal(activity.Distance, data.DistanceMeters);
        Assert.Single(rig.Strava.ApiRequestsEndingWith("/streams"));   // la richiesta c'e' stata, la risposta e' 404
    }

    [Fact]
    public async Task Fetch_OfADetailThatNoLongerExists_BehavesLikeADeletion()
    {
        await using var rig = await ImportRig.CreateAsync(db);
        var activity = NewActivity();
        rig.Strava.SetActivities([activity]);
        await rig.RunFetchAsync(activity.Id);
        rig.Harness.Clock.Advance(TimeSpan.FromMinutes(2));
        rig.Strava.RemoveActivity(activity.Id);
        var deletedAt = rig.Now;

        await rig.RunFetchAsync(activity.Id);

        var deletion = Assert.Single(await rig.PublishedAsync<ActivityDeleted>(EventNames.ActivityDeleted));
        Assert.Equal(EnvelopeIds.ForDeletion(rig.UserId, "strava", activity.Id.ToString(), deletedAt), deletion.Id);
        Assert.Equal(deletedAt, deletion.OccurredAt);
        Assert.Equal(new ActivityDeleted("strava", activity.Id.ToString()), deletion.Data);
        Assert.Empty(await rig.StatesAsync());
        Assert.Equal(new JobFinish.Succeeded(JobDetails.Published), rig.Probe.Finished.Last().Finish);
        Assert.Single(rig.Strava.ApiRequestsEndingWith("/streams"));   // nessuna richiesta di stream dopo il 404 del dettaglio
    }

    [Fact]
    public async Task Fetch_OfAnActivityNeverPublishedThatNoLongerExists_PublishesNothing()
    {
        await using var rig = await ImportRig.CreateAsync(db);

        await rig.RunFetchAsync(987654321);

        Assert.Empty(await rig.PublishedAsync<ActivityDeleted>(EventNames.ActivityDeleted));
        Assert.Equal(new JobFinish.Succeeded(JobDetails.Skipped), Assert.Single(rig.Probe.Finished).Finish);
    }

    [Fact]
    public async Task Delete_PublishesActivityDeleted_RemovesTheState_AndRunningItAgainAddsNoSecondRow()
    {
        await using var rig = await ImportRig.CreateAsync(db);
        const long activityId = 555001;
        await rig.SeedActivityStateAsync(activityId);
        var occurredAt = rig.Now.AddSeconds(-30);
        var job = StravaImportJobs.Delete(rig.UserId, activityId, occurredAt);

        var first = await rig.EnqueueAsync(job);
        Assert.True(await rig.Worker.RunOnceAsync());
        var second = await rig.EnqueueAsync(job);   // lo stesso lavoro (stesso istante nel payload), come un retry dopo il commit
        Assert.True(await rig.Worker.RunOnceAsync());

        var deletion = Assert.Single(await rig.PublishedAsync<ActivityDeleted>(EventNames.ActivityDeleted));
        Assert.Equal(EnvelopeIds.ForDeletion(rig.UserId, "strava", activityId.ToString(), occurredAt), deletion.Id);
        Assert.Equal(occurredAt, deletion.OccurredAt);
        Assert.Empty(await rig.StatesAsync());
        Assert.Equal(SyncJobStates.Succeeded, (await rig.Harness.JobAsync(first)).State);
        Assert.Equal(SyncJobStates.Succeeded, (await rig.Harness.JobAsync(second)).State);
        Assert.Equal(
            [new JobFinish.Succeeded(JobDetails.Published), new JobFinish.Succeeded(JobDetails.Skipped)],
            rig.Probe.Finished.Select(f => f.Finish));
        await using var scope = rig.Harness.NewScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<IngestionDbContext>().Outbox.CountAsync(m => m.Id == deletion.Id));
    }

    [Fact]
    public async Task Delete_OfAnUnknownActivity_StillPublishesTheDeletion()
    {
        await using var rig = await ImportRig.CreateAsync(db);
        var occurredAt = rig.Now;

        await rig.EnqueueAsync(StravaImportJobs.Delete(rig.UserId, 777002, occurredAt));
        await rig.Worker.RunOnceAsync();

        // Strava ha cancellato un'attivita' che qui non ha uno stato (per esempio importata e poi purgata): `activities` e' idempotente.
        Assert.Single(await rig.PublishedAsync<ActivityDeleted>(EventNames.ActivityDeleted));
    }

    [Fact]
    public async Task Fetch_ForARevokedUser_PublishesNothing_AndTheJobIsCancelledWithoutCallingStrava()
    {
        await using var rig = await ImportRig.CreateAsync(db);
        var activity = NewActivity();
        rig.Strava.SetActivities([activity]);
        await rig.SetSyncStateAsync(StravaSyncStatus.Revoked);

        var jobId = await rig.RunFetchAsync(activity.Id);

        Assert.Equal(SyncJobStates.Cancelled, (await rig.Harness.JobAsync(jobId)).State);
        Assert.Equal(new JobFinish.Cancelled(), Assert.Single(rig.Probe.Finished).Finish);
        Assert.Empty(await rig.PublishedAsync<ActivityImported>(EventNames.ActivityImported));
        Assert.Empty(await rig.StatesAsync());
        Assert.Equal(0, rig.Strava.ApiRequestCount);
    }

    [Fact]
    public async Task Fetch_ForAUserRevokedAfterTheStartOfTheJob_PublishesNothing()
    {
        await using var rig = await ImportRig.CreateAsync(db, scripted: true);
        rig.Scripted!.OnCall = async () =>
        {
            if (await rig.SyncStateAsync() is null)
            {
                await rig.SetSyncStateAsync(StravaSyncStatus.Revoked);   // la revoca arriva mentre il lavoro scarica
            }
        };

        var jobId = await rig.RunFetchAsync(4242);

        Assert.Equal(SyncJobStates.Cancelled, (await rig.Harness.JobAsync(jobId)).State);
        Assert.Empty(await rig.PublishedAsync<ActivityImported>(EventNames.ActivityImported));
        Assert.Empty(await rig.StatesAsync());
    }

    [Fact]
    public async Task Fetch_ForAnErrorStateUser_StillPublishes()
    {
        await using var rig = await ImportRig.CreateAsync(db);
        var activity = NewActivity();
        rig.Strava.SetActivities([activity]);
        await rig.SetSyncStateAsync(StravaSyncStatus.Error);

        await rig.RunFetchAsync(activity.Id);

        Assert.Single(await rig.PublishedAsync<ActivityImported>(EventNames.ActivityImported));
    }

    [Fact]
    public async Task Fetch_WaitsForTheRowLockOfTheSyncState_AndDoesNotPublishIfTheUserIsRevokedMeanwhile()
    {
        await using var rig = await ImportRig.CreateAsync(db);
        var activity = NewActivity();
        rig.Strava.SetActivities([activity]);
        await rig.SetSyncStateAsync(StravaSyncStatus.Running, Guid.NewGuid());   // riga esistente, il lavoro non porta sync_id
        await using var connection = new NpgsqlConnection(db.ConnectionStringFor("ingestion"));
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var lockCommand = new NpgsqlCommand("SELECT 1 FROM ingestion.strava_sync_state WHERE user_id = @u FOR UPDATE", connection, transaction))
        {
            lockCommand.Parameters.AddWithValue("u", rig.UserId);
            await lockCommand.ExecuteScalarAsync();
        }

        var jobId = await rig.EnqueueFetchAsync(activity.Id);
        var run = Task.Run(() => rig.Worker.RunOnceAsync());
        await Eventually.AssertAsync(
            async () =>
            {
                await using var probe = new NpgsqlConnection(db.ConnectionStringFor("ingestion"));
                await probe.OpenAsync();
                await using var command = new NpgsqlCommand(
                    "SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND query LIKE '%strava_sync_state%' AND query LIKE '%FOR UPDATE%' AND pid <> pg_backend_pid()",
                    probe);
                return (long)(await command.ExecuteScalarAsync())! > 0;
            },
            TimeSpan.FromSeconds(20),
            "il lavoro deve risultare in attesa del lock di riga su strava_sync_state");
        Assert.False(run.IsCompleted, "il lavoro deve attendere il lock di riga di strava_sync_state");

        await using (var revoke = new NpgsqlCommand("UPDATE ingestion.strava_sync_state SET status = 'revoked' WHERE user_id = @u", connection, transaction))
        {
            revoke.Parameters.AddWithValue("u", rig.UserId);
            await revoke.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(SyncJobStates.Cancelled, (await rig.Harness.JobAsync(jobId)).State);
        Assert.Empty(await rig.PublishedAsync<ActivityImported>(EventNames.ActivityImported));
        Assert.Empty(await rig.StatesAsync());
    }

    [Fact]
    public async Task Fetch_OfAJobCancelledWhileRunning_PublishesNothing()
    {
        await using var rig = await ImportRig.CreateAsync(db, scripted: true);
        rig.Scripted!.OnCall = async () =>
        {
            await using var scope = rig.Harness.NewScope();
            await scope.Queue().CancelForUserAsync(rig.UserId);   // come una revoca che annulla i lavori dell'utente
        };

        var jobId = await rig.RunFetchAsync(4242);

        Assert.Equal(SyncJobStates.Cancelled, (await rig.Harness.JobAsync(jobId)).State);
        Assert.Empty(await rig.PublishedAsync<ActivityImported>(EventNames.ActivityImported));
        Assert.Empty(await rig.StatesAsync());
    }

    [Fact]
    public async Task Fetch_WithADifferentSyncId_DoesNotWriteTheActivityStateNorPublish_AndWithTheSameIdItDoes()
    {
        await using var rig = await ImportRig.CreateAsync(db);
        var activity = NewActivity();
        rig.Strava.SetActivities([activity]);
        var current = Guid.NewGuid();
        await rig.SetSyncStateAsync(StravaSyncStatus.Running, current);

        var stale = await rig.RunFetchAsync(activity.Id, syncId: Guid.NewGuid());   // revoca e ricollegamento a cavallo

        Assert.Equal(SyncJobStates.Succeeded, (await rig.Harness.JobAsync(stale)).State);
        Assert.Equal(new JobFinish.Succeeded(JobDetails.Skipped), Assert.Single(rig.Probe.Finished).Finish);
        Assert.Empty(await rig.PublishedAsync<ActivityImported>(EventNames.ActivityImported));
        Assert.Empty(await rig.StatesAsync());

        await rig.RunFetchAsync(activity.Id, syncId: current);

        Assert.Single(await rig.PublishedAsync<ActivityImported>(EventNames.ActivityImported));
        Assert.Single(await rig.StatesAsync());
    }

    [Fact]
    public async Task Fetch_WhenTheEnvelopeIdIsAlreadyInTheOutbox_IsSkippedWithoutWritingTheActivityState()
    {
        await using var rig = await ImportRig.CreateAsync(db);
        var activity = NewActivity();
        rig.Strava.SetActivities([activity]);
        var existing = EnvelopeIds.ForActivity(rig.UserId, "strava", activity.Id.ToString(), rig.Now);
        await using (var scope = rig.Harness.NewScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<IngestionDbContext>();
            context.Outbox.Add(new OutboxMessage { Id = existing, Subject = EventNames.ActivityImportedSubject, Type = "Altro", Payload = [1], CreatedAt = rig.Now });
            await context.SaveChangesAsync();
        }

        await rig.RunFetchAsync(activity.Id);

        Assert.Equal(new JobFinish.Succeeded(JobDetails.Skipped), Assert.Single(rig.Probe.Finished).Finish);
        Assert.Empty(await rig.StatesAsync());   // nessuno stato senza un evento nuovo
        await using var check = rig.Harness.NewScope();
        Assert.Equal(1, await check.ServiceProvider.GetRequiredService<IngestionDbContext>().Outbox.CountAsync(m => m.Id == existing));
    }

    [Fact]
    public async Task Fetch_OfAnEventAboveTheSizeLimit_FailsTheAttemptWithoutPublishing()
    {
        await using var rig = await ImportRig.CreateAsync(db, extra: services => services.AddSingleton(new StravaImportLimits(MaxEventBytes: 1000)));
        var activity = NewActivity();
        rig.Strava.SetActivities([activity]);

        var jobId = await rig.RunFetchAsync(activity.Id);

        var job = await rig.Harness.JobAsync(jobId);
        Assert.Equal(SyncJobStates.Queued, job.State);
        Assert.Equal(nameof(StravaMappingException), job.LastErrorCode);
        Assert.Empty(await rig.PublishedAsync<ActivityImported>(EventNames.ActivityImported));
        Assert.Empty(await rig.StatesAsync());
    }

    [Fact]
    public async Task Fetch_RateLimited_IsPutBackWithoutConsumingAnAttempt()
    {
        await using var rig = await ImportRig.CreateAsync(db);
        var activity = NewActivity();
        rig.Strava.SetActivities([activity]);
        rig.Strava.EnqueueApiFault(StravaApiFault.TooManyRequests);

        var jobId = await rig.RunFetchAsync(activity.Id);

        var job = await rig.Harness.JobAsync(jobId);
        Assert.Equal(SyncJobStates.Queued, job.State);
        Assert.Equal(0, job.Attempts);
        Assert.True(job.NextAttemptAt > rig.Now);
        Assert.Empty(rig.Probe.Finished);
        Assert.Empty(await rig.PublishedAsync<ActivityImported>(EventNames.ActivityImported));
        Assert.Empty(await rig.StatesAsync());
    }

    [Theory]
    [InlineData(IdentityTokenOutcome.NotLinked)]
    [InlineData(IdentityTokenOutcome.ReauthRequired)]
    public async Task Fetch_ForAUserWithoutAUsableLink_IsCancelledWithoutRetriesAndPublishesNothing(IdentityTokenOutcome outcome)
    {
        await using var rig = await ImportRig.CreateAsync(db);
        var activity = NewActivity();
        rig.Strava.SetActivities([activity]);
        rig.Identity.SetUser(rig.UserId, outcome);

        var jobId = await rig.RunFetchAsync(activity.Id);

        var job = await rig.Harness.JobAsync(jobId);
        Assert.Equal(SyncJobStates.Cancelled, job.State);
        Assert.Equal(new JobFinish.Cancelled(), Assert.Single(rig.Probe.Finished).Finish);
        Assert.Empty(await rig.PublishedAsync<ActivityImported>(EventNames.ActivityImported));
        Assert.Empty(await rig.StatesAsync());
        Assert.Equal(0, rig.Strava.ApiRequestCount);
        Assert.DoesNotContain(rig.Logs.Entries, e => e.Text.Contains(rig.UserId.ToString(), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Fetch_WhenIdentityIsUnavailable_FailsTheAttemptWithBackoff()
    {
        await using var rig = await ImportRig.CreateAsync(db);
        var activity = NewActivity();
        rig.Strava.SetActivities([activity]);
        rig.Identity.EnqueueInternalFault(IdentityInternalFault.Unavailable);

        var jobId = await rig.RunFetchAsync(activity.Id);

        var job = await rig.Harness.JobAsync(jobId);
        Assert.Equal(SyncJobStates.Queued, job.State);
        Assert.Equal(1, job.Attempts);
        Assert.Equal(nameof(IdentityClientException), job.LastErrorCode);
        Assert.True(job.NextAttemptAt > rig.Now);
        Assert.Empty(await rig.PublishedAsync<ActivityImported>(EventNames.ActivityImported));
    }

    [Fact]
    public async Task Fetch_WhenStravaFails_FailsTheAttemptAndPublishesNothing()
    {
        await using var rig = await ImportRig.CreateAsync(db);
        var activity = NewActivity();
        rig.Strava.SetActivities([activity]);
        rig.Strava.EnqueueApiFault(StravaApiFault.ServerError);

        var jobId = await rig.RunFetchAsync(activity.Id);

        var job = await rig.Harness.JobAsync(jobId);
        Assert.Equal(SyncJobStates.Queued, job.State);
        Assert.Equal(nameof(StravaApiException), job.LastErrorCode);
        Assert.Empty(await rig.PublishedAsync<ActivityImported>(EventNames.ActivityImported));
        Assert.Empty(await rig.StatesAsync());
    }

    [Fact]
    public async Task Fetch_OfAnUnmappableActivity_FailsTheAttempt_WithoutNamesInTheLogs()
    {
        await using var rig = await ImportRig.CreateAsync(db, scripted: true);
        rig.Scripted!.Detail = _ => StravaJson.Detail(edit: d => d["start_date"] = null);

        var jobId = await rig.RunFetchAsync(4242);

        var job = await rig.Harness.JobAsync(jobId);
        Assert.Equal(nameof(StravaMappingException), job.LastErrorCode);
        Assert.Empty(await rig.PublishedAsync<ActivityImported>(EventNames.ActivityImported));
        LeakCheck.AssertNoSecrets(rig.Logs.AllText, ["Giro-segreto-del-test"], "log del lavoro non traducibile");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("non json")]
    [InlineData("{\"activityId\":\"abc\"}")]
    public async Task Fetch_WithAnInvalidPayloadOrWithoutUser_FailsTheAttempt(string? payload)
    {
        await using var rig = await ImportRig.CreateAsync(db);
        var job = payload is null
            ? new NewSyncJob(StravaImportJobs.ActivityFetchKind, "{\"activityId\":1}", SyncJobPriority.Low)   // senza utente
            : new NewSyncJob(StravaImportJobs.ActivityFetchKind, payload, SyncJobPriority.Low, rig.UserId);
        var id = await rig.EnqueueAsync(job);

        await rig.Worker.RunOnceAsync();

        var row = await rig.Harness.JobAsync(id);
        Assert.Equal(SyncJobStates.Queued, row.State);
        Assert.Equal(1, row.Attempts);
        Assert.NotNull(row.LastErrorCode);
        Assert.Equal(0, rig.Strava.ApiRequestCount);
    }

    [Fact]
    public async Task Delete_ForARevokedUser_PublishesNothing()
    {
        await using var rig = await ImportRig.CreateAsync(db);
        await rig.SetSyncStateAsync(StravaSyncStatus.Revoked);

        var id = await rig.EnqueueAsync(StravaImportJobs.Delete(rig.UserId, 31337, rig.Now));
        await rig.Worker.RunOnceAsync();

        Assert.Equal(SyncJobStates.Cancelled, (await rig.Harness.JobAsync(id)).State);
        Assert.Empty(await rig.PublishedAsync<ActivityDeleted>(EventNames.ActivityDeleted));
    }

    [Fact]
    public async Task Logs_NeverContainActivityNamesSegmentNamesCoordinatesOrTokens()
    {
        await using var rig = await ImportRig.CreateAsync(db);
        var activity = NewActivity();
        rig.Strava.SetActivities([activity]);

        await rig.RunFetchAsync(activity.Id);
        rig.Strava.UpsertActivity(activity with { Distance = activity.Distance + 1 });
        await rig.RunFetchAsync(activity.Id);
        rig.Strava.RemoveActivity(activity.Id);
        await rig.RunFetchAsync(activity.Id);
        await rig.EnqueueAsync(StravaImportJobs.Delete(rig.UserId, activity.Id, rig.Now));
        await rig.Worker.RunOnceAsync();

        var secrets = new List<string> { activity.Name, rig.Athlete.AccessToken, rig.Athlete.RefreshToken };
        secrets.AddRange(activity.Segments.SelectMany(s => new[] { s.Name, s.SegmentName }));
        secrets.AddRange(activity.Streams!.LatLng.SelectMany(p => p.Select(c => c.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        LeakCheck.AssertNoSecrets(rig.Logs.AllText, secrets, "log dei lavori di importazione");
    }

    [Fact]
    public async Task Handlers_AreRegisteredForTheirKinds_AndTheJobBuildersAreCoherent()
    {
        await using var rig = await ImportRig.CreateAsync(db);
        await using var scope = rig.Harness.NewScope();

        var kinds = scope.ServiceProvider.GetServices<ISyncJobHandler>().Select(h => h.Kind).ToList();
        var syncId = Guid.NewGuid();
        var fetch = StravaImportJobs.Fetch(rig.UserId, 42, syncId, SyncJobPriority.Low);
        var delete = StravaImportJobs.Delete(rig.UserId, 42, rig.Now);

        Assert.Contains("activity_fetch", kinds);
        Assert.Contains("activity_delete", kinds);
        Assert.Equal("activity_fetch", fetch.Kind);
        Assert.Equal(rig.UserId, fetch.UserId);
        Assert.Equal(syncId, fetch.SyncId);
        Assert.Equal("activity:42", fetch.DedupKey);
        Assert.Equal(SyncJobPriority.Low, fetch.Priority);
        Assert.Equal("activity_delete", delete.Kind);
        Assert.Null(delete.SyncId);
        Assert.Equal(SyncJobPriority.High, delete.Priority);
    }
}

/// <summary>Helper <c>AddIfAbsentAsync</c> dell'outbox (DEC-017): se l'id esiste gia' non si crea una seconda riga.</summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Sync")]
public sealed class OutboxAddIfAbsentTests(TimescaleFixture db)
{
    private sealed record Payload(string Name);

    private static EventEnvelope<Payload> Envelope(Guid id) =>
        new(id, EventNames.ActivityDeleted, 1, DateTimeOffset.UtcNow, Guid.NewGuid(), Guid.NewGuid(), new Payload("x"));

    [Fact]
    public async Task SameIdInTheSameContext_AddsOneRow()
    {
        await using var harness = await SyncHarness.CreateAsync(db, configure: s => s.AddOutbox<IngestionDbContext>());
        await using var scope = harness.NewScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IOutbox>();
        var context = scope.ServiceProvider.GetRequiredService<IngestionDbContext>();
        var envelope = Envelope(Guid.NewGuid());

        var first = await outbox.AddIfAbsentAsync(context, "ingestion.activity.deleted", envelope);
        var second = await outbox.AddIfAbsentAsync(context, "ingestion.activity.deleted", envelope);
        await context.SaveChangesAsync();

        Assert.True(first);
        Assert.False(second);
        Assert.Equal(1, await context.Outbox.CountAsync(m => m.Id == envelope.Id));
    }

    [Fact]
    public async Task IdAlreadyInTheDatabase_AddsNothing_AndSaveDoesNotFail()
    {
        await using var harness = await SyncHarness.CreateAsync(db, configure: s => s.AddOutbox<IngestionDbContext>());
        var envelope = Envelope(Guid.NewGuid());
        await using (var scope = harness.NewScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<IngestionDbContext>();
            Assert.True(await scope.ServiceProvider.GetRequiredService<IOutbox>().AddIfAbsentAsync(context, "ingestion.activity.deleted", envelope));
            await context.SaveChangesAsync();
        }

        await using var other = harness.NewScope();
        var otherContext = other.ServiceProvider.GetRequiredService<IngestionDbContext>();
        var added = await other.ServiceProvider.GetRequiredService<IOutbox>().AddIfAbsentAsync(otherContext, "ingestion.activity.deleted", envelope);
        await otherContext.SaveChangesAsync();

        Assert.False(added);
        Assert.Equal(1, await otherContext.Outbox.CountAsync(m => m.Id == envelope.Id));
    }
}
