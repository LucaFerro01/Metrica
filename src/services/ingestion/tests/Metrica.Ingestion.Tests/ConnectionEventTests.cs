using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Metrica.Contracts;
using Metrica.Ingestion.Jobs;
using Metrica.Ingestion.Strava;
using Metrica.Messaging;
using Metrica.TestInfrastructure;

namespace Metrica.Ingestion.Tests;

/// <summary>Costruttori di eventi e gestori eseguiti come fa il consumatore (una transazione, commit finale) sul banco <see cref="ImportRig"/>.</summary>
internal static class ConnectionRigExtensions
{
    /// <summary>Istante di base dei test: prima dell'orologio del banco (2026-03-10 10:07:30).</summary>
    public static readonly DateTimeOffset T0 = new(2026, 3, 10, 9, 0, 0, TimeSpan.Zero);

    public static EventEnvelope<ConnectionLinked> Linked(
        this ImportRig rig, DateTimeOffset at, string provider = "strava", Guid? userId = null, Guid? id = null) =>
        new(id ?? Guid.NewGuid(), EventNames.ConnectionLinked, 1, at, userId ?? rig.UserId, Guid.NewGuid(), new ConnectionLinked(provider));

    public static EventEnvelope<ConnectionRevoked> Revoked(
        this ImportRig rig, DateTimeOffset at, string provider = "strava", Guid? userId = null, Guid? id = null) =>
        new(id ?? Guid.NewGuid(), EventNames.ConnectionRevoked, 1, at, userId ?? rig.UserId, Guid.NewGuid(), new ConnectionRevoked(provider));

    /// <summary>Banco del recupero storico con i gestori degli eventi di collegamento (nessun NATS: i gestori si chiamano direttamente).</summary>
    public static Task<ImportRig> CreateConnectionRigAsync(
        TimescaleFixture db, bool scripted = false, IReadOnlyDictionary<string, string?>? settings = null) =>
        BackfillRigExtensions.CreateBackfillRigAsync(
            db,
            scripted,
            settings,
            services => services.AddStravaConnectionEvents(new ConfigurationBuilder().Build()));

    public static Task LinkAsync(this ImportRig rig, EventEnvelope<ConnectionLinked> envelope) =>
        RunAsync<ConnectionLinked, ConnectionLinkedHandler>(rig, envelope);

    public static Task RevokeAsync(this ImportRig rig, EventEnvelope<ConnectionRevoked> envelope) =>
        RunAsync<ConnectionRevoked, ConnectionRevokedHandler>(rig, envelope);

    private static async Task RunAsync<TData, THandler>(ImportRig rig, EventEnvelope<TData> envelope)
        where THandler : class, IEventHandler<TData>
    {
        await using var scope = rig.Harness.NewScope();
        var context = scope.ServiceProvider.GetRequiredService<IngestionDbContext>();
        await using var transaction = await context.Database.BeginTransactionAsync();
        await scope.ServiceProvider.GetRequiredService<THandler>().HandleAsync(envelope, CancellationToken.None);
        await context.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    public static Task<List<EventEnvelope<ActivitySourceRevoked>>> RevocationsAsync(this ImportRig rig) =>
        rig.PublishedAsync<ActivitySourceRevoked>(EventNames.ActivitySourceRevoked);

    public static async Task<List<EventEnvelope<ActivityImported>>> ImportsAsync(this ImportRig rig) =>
        await rig.PublishedAsync<ActivityImported>(EventNames.ActivityImported);
}

/// <summary>
/// Collegamento, scollegamento e revoca (T11; REQ-011, REQ-020; DEC-014, DEC-017, DEC-018, DEC-019): gestori di <c>ConnectionLinked</c> e
/// <c>ConnectionRevoked</c> e funzione condivisa di revoca, con finti Strava e identity, database vero e worker pilotato a mano.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Backfill")]
public sealed class ConnectionEventTests(TimescaleFixture db)
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private static readonly DateTimeOffset T0 = ConnectionRigExtensions.T0;

    [Fact]
    public async Task ARepeatedConnectionLinked_StartsOneBackfill_AndTheActivitiesAreImportedOnce()
    {
        await using var rig = await NewRigAsync();
        var activities = Enumerable.Range(1, 3).Select(i => rig.ActivityDaysAgo(i)).ToList();
        rig.Strava.SetActivities(activities);
        var linked = rig.Linked(T0);

        await rig.LinkAsync(linked);
        await rig.LinkAsync(linked);                  // stessa busta riconsegnata (anche senza inbox)
        await rig.LinkAsync(rig.Linked(T0));          // altra busta, stesso istante: non e' piu' recente

        var started = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Running, started!.Status);
        Assert.Equal(T0, started.LastConnectionEventAt);
        var firstSync = started.SyncId;
        var page = Assert.Single(await rig.UserJobsAsync());
        Assert.Equal("backfill_page", page.Kind);

        // Un evento piu' recente mentre la sincronizzazione e' in corso: l'istante avanza, ma non parte un secondo recupero.
        await rig.LinkAsync(rig.Linked(T0.AddMinutes(5)));
        var whileRunning = await rig.SyncStateAsync();
        Assert.Equal(firstSync, whileRunning!.SyncId);
        Assert.Equal(T0.AddMinutes(5), whileRunning.LastConnectionEventAt);
        Assert.Single(await rig.UserJobsAsync());

        await rig.DrainAsync();

        var done = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Completed, done!.Status);
        Assert.Equal(activities.Select(a => a.Id.ToString()).Order(), (await rig.ImportedIdsAsync()).Order());
        Assert.Single((await rig.UserJobsAsync()).Select(j => j.SyncId).Distinct());

        // Evento ripetuto (stesso istante) o piu' vecchio dopo il completamento: nessun nuovo recupero.
        await rig.LinkAsync(rig.Linked(T0.AddMinutes(5)));
        await rig.LinkAsync(rig.Linked(T0.AddMinutes(2)));
        var after = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Completed, after!.Status);
        Assert.Equal(firstSync, after.SyncId);
        Assert.Equal(0, await rig.PendingJobsAsync());
    }

    [Fact]
    public async Task EventsThatDifferOnlyBelowTheMicrosecond_AreNotMoreRecent()
    {
        await using var rig = await NewRigAsync();
        rig.Strava.SetActivities([]);
        var precise = T0.AddTicks(7);   // 100 ns: la colonna timestamptz ne conserva solo i microsecondi

        await rig.LinkAsync(rig.Linked(precise));
        var first = await rig.SyncStateAsync();
        await rig.DrainAsync();
        await rig.LinkAsync(rig.Linked(precise));                 // stesso istante
        await rig.LinkAsync(rig.Linked(precise.AddTicks(2)));     // stesso microsecondo
        await rig.RevokeAsync(rig.Revoked(precise.AddTicks(1)));  // idem: non piu' recente del collegamento

        var state = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Completed, state!.Status);
        Assert.Equal(first!.SyncId, state.SyncId);
        Assert.Empty(await rig.RevocationsAsync());
    }

    [Fact]
    public async Task RevokedThenAnOlderLinked_TheMostRecentWins_AndNothingStarts()
    {
        await using var rig = await NewRigAsync();
        rig.Strava.SetActivities([rig.ActivityDaysAgo(1)]);

        await rig.RevokeAsync(rig.Revoked(T0.AddMinutes(2)));   // arriva prima, ma e' successivo
        await rig.LinkAsync(rig.Linked(T0.AddMinutes(1)));

        var state = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Revoked, state!.Status);
        Assert.Equal(T0.AddMinutes(2), state.LastConnectionEventAt);
        Assert.Empty(await rig.UserJobsAsync());
        Assert.Single(await rig.RevocationsAsync());
    }

    [Fact]
    public async Task LinkedThenAnOlderRevoked_TheMostRecentWins_AndTheRevocationHasNoEffect()
    {
        await using var rig = await NewRigAsync();
        rig.Strava.SetActivities([rig.ActivityDaysAgo(1)]);
        await rig.LinkAsync(rig.Linked(T0.AddMinutes(2)));
        await rig.DrainAsync();
        await rig.SeedActivityStateAsync(42);   // uno stato per attivita' che una revoca vera cancellerebbe
        var before = await rig.SyncStateAsync();

        await rig.RevokeAsync(rig.Revoked(T0.AddMinutes(1)));

        var state = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Completed, state!.Status);
        Assert.Equal(before!.SyncId, state.SyncId);
        Assert.Empty(await rig.RevocationsAsync());
        Assert.Contains(await rig.StatesAsync(), s => s.ExternalId == "42");
    }

    [Fact]
    public async Task ARevokedWithoutAnyState_CreatesTheRevokedRow_AndBlocksAnOlderLinked()
    {
        await using var rig = await NewRigAsync();
        Assert.Null(await rig.SyncStateAsync());

        await rig.RevokeAsync(rig.Revoked(T0.AddMinutes(3)));

        var state = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Revoked, state!.Status);
        Assert.Equal(T0.AddMinutes(3), state.LastConnectionEventAt);
        Assert.Single(await rig.RevocationsAsync());

        await rig.LinkAsync(rig.Linked(T0.AddMinutes(1)));
        Assert.Equal(StravaSyncStatus.Revoked, (await rig.SyncStateAsync())!.Status);
    }

    [Fact]
    public async Task ALinkedWithNoStateRow_IsNotDiscardedAsOld_EvenWithAVeryOldInstant()
    {
        await using var rig = await NewRigAsync();
        rig.Strava.SetActivities([]);

        await rig.LinkAsync(rig.Linked(new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero)));

        Assert.Equal(StravaSyncStatus.Running, (await rig.SyncStateAsync())!.Status);   // la riga mancante vale l'epoca Unix, non adesso
    }

    [Fact]
    public async Task ARevocationDuringABackfill_CancelsTheJobs_PublishesNothingAfterwards_AndAnnouncesOnePurge()
    {
        await using var rig = await NewRigAsync();
        rig.Strava.SetActivities(Enumerable.Range(1, 25).Select(i => rig.ActivityDaysAgo(i)));
        await rig.LinkAsync(rig.Linked(T0));
        await rig.DrainAsync(stopWhen: async () => (await rig.ImportedIdsAsync()).Count >= 4);
        var importedBefore = (await rig.ImportedIdsAsync()).Count;
        Assert.InRange(importedBefore, 4, 24);
        Assert.True(await rig.PendingJobsAsync() > 0);
        Assert.NotEmpty(await rig.StatesAsync());
        var revoked = rig.Revoked(T0.AddMinutes(1));
        var revokedAt = rig.Now;

        await rig.RevokeAsync(revoked);
        await rig.RevokeAsync(revoked);   // riconsegna: nessun secondo evento

        var state = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Revoked, state!.Status);
        Assert.Equal(T0.AddMinutes(1), state.LastConnectionEventAt);
        Assert.Equal(0, await rig.PendingJobsAsync());
        Assert.All(await rig.UserJobsAsync(), j => Assert.DoesNotContain(j.State, new[] { SyncJobStates.Queued, SyncJobStates.Running }));
        Assert.Empty(await rig.StatesAsync());   // strava_activity_state cancellato

        await rig.DrainAsync(advanceWhenIdle: TimeSpan.FromMinutes(1));
        Assert.Equal(importedBefore, (await rig.ImportedIdsAsync()).Count);   // nulla di nuovo dopo la revoca

        var purge = Assert.Single(await rig.RevocationsAsync());
        Assert.Equal(EnvelopeIds.ForRevocation(rig.UserId, "strava", revoked.Id.ToString("D")), purge.Id);
        Assert.Equal("strava", purge.Data.Source);
        Assert.Equal(revokedAt, purge.OccurredAt);   // orologio di ingestion (DEC-017)
        Assert.Equal(rig.UserId, purge.UserId);
        Assert.Equal(revoked.CorrelationId, purge.CorrelationId);
    }

    [Fact]
    public async Task ARevocationBetweenTheFetchAndThePublication_PublishesNoActivityImported()
    {
        await using var rig = await NewRigAsync(scripted: true);
        var revoked = rig.Revoked(T0.AddMinutes(1));
        rig.Scripted!.OnCall = () => rig.RevokeAsync(revoked);   // la revoca arriva mentre l'attivita' e' in volo

        var jobId = await rig.RunFetchAsync(777);

        Assert.Empty(await rig.ImportsAsync());
        Assert.Equal(SyncJobStates.Cancelled, (await rig.Harness.JobAsync(jobId)).State);
        Assert.Empty(await rig.StatesAsync());
        Assert.Single(await rig.RevocationsAsync());
    }

    [Fact]
    public async Task ARelinkAfterTheRevocation_StartsFromScratch_WithTheSameDataAndNewIds()
    {
        await using var rig = await NewRigAsync();
        var activities = Enumerable.Range(1, 3).Select(i => rig.ActivityDaysAgo(i)).ToList();
        rig.Strava.SetActivities(activities);
        await rig.LinkAsync(rig.Linked(T0));
        await rig.DrainAsync();
        var first = await rig.ImportsAsync();
        Assert.Equal(3, first.Count);
        var firstSync = (await rig.SyncStateAsync())!.SyncId;

        await rig.RevokeAsync(rig.Revoked(T0.AddMinutes(1)));
        Assert.Empty(await rig.StatesAsync());
        rig.Harness.Clock.Advance(TimeSpan.FromHours(1));
        await rig.LinkAsync(rig.Linked(T0.AddMinutes(2)));
        var restarted = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Running, restarted!.Status);
        Assert.NotEqual(firstSync, restarted.SyncId);
        Assert.Equal((1, 0, 0, 0), (restarted.NextPage, restarted.FoundCount, restarted.ImportedCount, restarted.FailedCount));
        await rig.DrainAsync();

        var all = await rig.ImportsAsync();
        Assert.Equal(6, all.Count);
        Assert.Equal(6, all.Select(e => e.Id).Distinct().Count());
        var second = all.Skip(3).ToList();
        Assert.Equal(first.Select(e => e.Data.ExternalId).Order(), second.Select(e => e.Data.ExternalId).Order());
        Assert.Equal(first.OrderBy(e => e.Data.ExternalId).Select(e => e.Data.StartTime), second.OrderBy(e => e.Data.ExternalId).Select(e => e.Data.StartTime));
        var purge = Assert.Single(await rig.RevocationsAsync());
        Assert.All(second, e => Assert.True(e.Data.SourceUpdatedAt > first.Max(f => f.Data.SourceUpdatedAt)));
        Assert.All(second, e => Assert.True(e.Data.SourceUpdatedAt > purge.OccurredAt, "il nuovo recupero supera il marcatore di revoca di activities"));
        Assert.Equal(3, (await rig.StatesAsync()).Count);
        Assert.Equal(StravaSyncStatus.Completed, (await rig.SyncStateAsync())!.Status);
    }

    [Fact]
    public async Task ASecondRevocationAfterARelink_IsNotDiscarded_ButARepeatedOneIs()
    {
        await using var rig = await NewRigAsync();
        rig.Strava.SetActivities([rig.ActivityDaysAgo(1)]);
        var firstRevoked = rig.Revoked(T0.AddMinutes(1));
        await rig.RevokeAsync(firstRevoked);
        await rig.LinkAsync(rig.Linked(T0.AddMinutes(2)));
        await rig.DrainAsync();
        rig.Harness.Clock.Advance(TimeSpan.FromMinutes(10));
        var secondRevoked = rig.Revoked(T0.AddMinutes(3));

        await rig.RevokeAsync(secondRevoked);
        await rig.RevokeAsync(firstRevoked);    // vecchia e gia' applicata
        await rig.RevokeAsync(secondRevoked);   // ripetuta

        var purges = await rig.RevocationsAsync();
        Assert.Equal(2, purges.Count);
        Assert.Equal(
            [EnvelopeIds.ForRevocation(rig.UserId, "strava", firstRevoked.Id.ToString("D")), EnvelopeIds.ForRevocation(rig.UserId, "strava", secondRevoked.Id.ToString("D"))],
            purges.Select(p => p.Id));
        Assert.True(purges[1].OccurredAt > purges[0].OccurredAt);
    }

    [Fact]
    public async Task TheSharedRevocation_WithAWebhookTrigger_AppliesWithoutAnEventInstant_AndIsIdempotent()
    {
        await using var rig = await NewRigAsync();
        rig.Strava.SetActivities([rig.ActivityDaysAgo(1)]);
        await rig.LinkAsync(rig.Linked(T0.AddMinutes(5)));
        await rig.DrainAsync();
        Assert.NotEmpty(await rig.StatesAsync());

        RevokeResult first;
        RevokeResult second;
        await using (var scope = rig.Harness.NewScope())
        {
            var revoker = scope.ServiceProvider.GetRequiredService<StravaSyncRevoker>();   // senza transazione del chiamante: ne usa una propria
            first = await revoker.RevokeAsync(rig.UserId, "webhook-evento-1", null, Guid.NewGuid());
        }

        await using (var scope = rig.Harness.NewScope())
        {
            second = await scope.ServiceProvider.GetRequiredService<StravaSyncRevoker>().RevokeAsync(rig.UserId, "webhook-evento-1", null, Guid.NewGuid());
        }

        Assert.Equal(new RevokeResult(RevokeOutcome.Revoked, true), first);
        Assert.Equal(new RevokeResult(RevokeOutcome.Revoked, false), second);   // stesso trigger: AddIfAbsent
        var state = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Revoked, state!.Status);
        Assert.Equal(T0.AddMinutes(5), state.LastConnectionEventAt);   // il webhook non muove l'istante degli eventi di collegamento
        Assert.Empty(await rig.StatesAsync());
        var purge = Assert.Single(await rig.RevocationsAsync());
        Assert.Equal(EnvelopeIds.ForRevocation(rig.UserId, "strava", "webhook-evento-1"), purge.Id);
    }

    [Fact]
    public async Task TheRevocation_DoesNotTouchOtherUsers_NorTheirJobsOrStates()
    {
        await using var rig = await NewRigAsync();
        var other = Guid.NewGuid();
        await rig.EnqueueAsync(StravaImportJobs.Fetch(other, 9001, null, SyncJobPriority.Low));
        await using (var scope = rig.Harness.NewScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<IngestionDbContext>();
            context.StravaActivityStates.Add(new StravaActivityState { UserId = other, ExternalId = "9001", ContentHash = "ab", PublishedAt = rig.Now });
            await context.SaveChangesAsync();
        }

        await rig.EnqueueFetchAsync(1);
        await rig.RevokeAsync(rig.Revoked(T0.AddMinutes(1)));

        await using var check = rig.Harness.NewScope();
        var verify = check.ServiceProvider.GetRequiredService<IngestionDbContext>();
        Assert.Equal(SyncJobStates.Queued, (await verify.SyncJobs.AsNoTracking().SingleAsync(j => j.UserId == other)).State);
        Assert.Single(await verify.StravaActivityStates.AsNoTracking().Where(s => s.UserId == other).ToListAsync());
        Assert.Equal(SyncJobStates.Cancelled, Assert.Single(await rig.UserJobsAsync()).State);
        Assert.Null(await verify.StravaSyncStates.AsNoTracking().SingleOrDefaultAsync(s => s.UserId == other));
    }

    [Fact]
    public async Task TheRevocationInstant_IsTheClockAtTheMomentTheLockIsTaken_NotBeforeTheWait()
    {
        await using var rig = await NewRigAsync();
        await rig.RevokeAsync(rig.Revoked(T0));   // crea la riga di stato
        await using var holder = rig.Harness.NewScope();
        var holderDb = holder.ServiceProvider.GetRequiredService<IngestionDbContext>();
        await using var holding = await holderDb.Database.BeginTransactionAsync();
        await holderDb.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM ingestion.strava_sync_state WHERE user_id = {rig.UserId} FOR UPDATE");
        var revoked = rig.Revoked(T0.AddMinutes(1));
        var started = rig.Now;

        var pending = rig.RevokeAsync(revoked);   // resta in attesa del lock tenuto dalla transazione esterna
        await Task.Delay(500);
        Assert.False(pending.IsCompleted, "la revoca deve attendere il lock di riga");
        rig.Harness.Clock.Advance(TimeSpan.FromHours(1));
        var atLock = rig.Now;
        await holding.CommitAsync();
        await pending;

        var purge = Assert.Single(
            await rig.RevocationsAsync(), p => p.Id == EnvelopeIds.ForRevocation(rig.UserId, "strava", revoked.Id.ToString("D")));
        Assert.Equal(atLock, purge.OccurredAt);
        Assert.NotEqual(started, purge.OccurredAt);
        Assert.Equal(atLock, (await rig.SyncStateAsync())!.UpdatedAt);
    }

    [Fact]
    public async Task TheRevocation_CancelsQueuedActivityDeletes_AndWebhookJobsWithoutSyncId_ByDesign()
    {
        await using var rig = await NewRigAsync();
        var delete = await rig.EnqueueAsync(StravaImportJobs.Delete(rig.UserId, 5, rig.Now));
        var webhookFetch = await rig.EnqueueAsync(StravaImportJobs.Fetch(rig.UserId, 7, null, SyncJobPriority.High));

        await rig.RevokeAsync(rig.Revoked(T0.AddMinutes(1)));

        // L'utente e' purgato per intero: nemmeno una cancellazione in coda sopravvive (a differenza di FailSyncAsync, che non e' una revoca).
        Assert.Equal(SyncJobStates.Cancelled, (await rig.Harness.JobAsync(delete)).State);
        var webhook = await rig.Harness.JobAsync(webhookFetch);
        Assert.Equal(SyncJobStates.Cancelled, webhook.State);
        Assert.Null(webhook.SyncId);
    }

    [Fact]
    public async Task AnOldActivityFetchStillInFlight_WhenTheUserRevokesAndRelinks_PublishesNothing()
    {
        await using var rig = await NewRigAsync(scripted: true);
        var oldSync = Guid.NewGuid();
        await rig.SetSyncStateAsync(StravaSyncStatus.Running, oldSync);   // sincronizzazione in corso, senza la sua backfill_page in coda
        var start = rig.Now;
        rig.Scripted!.OnCall = async () =>
        {
            await rig.RevokeAsync(rig.Revoked(start.AddMinutes(1)));
            await rig.LinkAsync(rig.Linked(start.AddMinutes(2)));
        };

        var jobId = await rig.RunFetchAsync(777, oldSync);   // l'attivita' era in volo quando e' arrivato scollega + ricollega

        Assert.Empty(await rig.ImportsAsync());
        Assert.Equal(SyncJobStates.Cancelled, (await rig.Harness.JobAsync(jobId)).State);   // annullato dalla revoca prima ancora del controllo del sync_id
        var state = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Running, state!.Status);
        Assert.NotEqual(oldSync, state.SyncId);
        Assert.Equal(0, state.ImportedCount);
        Assert.Empty(await rig.StatesAsync());
        Assert.Single(await rig.UserJobsAsync(), j => j.State == SyncJobStates.Queued && j.Kind == "backfill_page" && j.SyncId == state.SyncId);
    }

    [Theory]
    [InlineData(StravaSyncStatus.Error)]
    [InlineData(StravaSyncStatus.Completed)]
    public async Task ALinked_WhenTheStateIsErrorOrCompleted_StartsAFullBackfillAgain(string status)
    {
        await using var rig = await NewRigAsync();
        rig.Strava.SetActivities([rig.ActivityDaysAgo(1), rig.ActivityDaysAgo(2)]);
        var oldSync = Guid.NewGuid();
        await rig.SetSyncStateAsync(status, oldSync);

        await rig.LinkAsync(rig.Linked(rig.Now.AddMinutes(1)));

        var state = await rig.SyncStateAsync();
        Assert.Equal(StravaSyncStatus.Running, state!.Status);
        Assert.NotEqual(oldSync, state.SyncId);
        Assert.Null(state.ErrorCode);
        Assert.Equal("backfill_page", Assert.Single(await rig.UserJobsAsync()).Kind);
        await rig.DrainAsync();
        Assert.Equal(StravaSyncStatus.Completed, (await rig.SyncStateAsync())!.Status);
        Assert.Equal(2, (await rig.ImportedIdsAsync()).Count);
    }

    [Theory]
    [InlineData("garmin")]
    [InlineData("STRAVA")]
    public async Task AnotherProvider_IsIgnored_ByBothHandlers(string provider)
    {
        await using var rig = await NewRigAsync();

        await rig.LinkAsync(rig.Linked(T0, provider));
        await rig.RevokeAsync(rig.Revoked(T0.AddMinutes(1), provider));

        Assert.Null(await rig.SyncStateAsync());
        Assert.Empty(await rig.UserJobsAsync());
        Assert.Empty(await rig.RevocationsAsync());
    }

    public static IEnumerable<object[]> MalformedReasons() =>
        new[] { "utente vuoto", "id vuoto", "tipo sbagliato", "versione 2", "data nulla", "provider vuoto", "provider nullo", "istante assente", "istante all'epoca", "istante estremo" }
            .Select(r => new object[] { r });

    private static EventEnvelope<T> Break<T>(string reason, EventEnvelope<T> ok, Func<string?, T> data) => reason switch
    {
        "utente vuoto" => ok with { UserId = Guid.Empty },
        "id vuoto" => ok with { Id = Guid.Empty },
        "tipo sbagliato" => ok with { Type = "Altro" },
        "versione 2" => ok with { Version = 2 },
        "data nulla" => ok with { Data = default! },
        "provider vuoto" => ok with { Data = data("  ") },
        "provider nullo" => ok with { Data = data(null) },
        "istante assente" => ok with { OccurredAt = default },
        "istante all'epoca" => ok with { OccurredAt = DateTimeOffset.UnixEpoch },
        "istante estremo" => ok with { OccurredAt = DateTimeOffset.MaxValue },
        _ => throw new ArgumentOutOfRangeException(nameof(reason)),
    };

    [Theory]
    [MemberData(nameof(MalformedReasons))]
    public async Task AMalformedEvent_IsRejectedWithAValidationError_BeforeTouchingTheDatabase(string reason)
    {
        await using var rig = await NewRigAsync();
        var linked = Break(reason, rig.Linked(T0), p => new ConnectionLinked(p!));
        var revoked = Break(reason, rig.Revoked(T0), p => new ConnectionRevoked(p!));

        await Assert.ThrowsAsync<EventValidationException>(() => rig.LinkAsync(linked));
        await Assert.ThrowsAsync<EventValidationException>(() => rig.RevokeAsync(revoked));

        Assert.Null(await rig.SyncStateAsync());
        Assert.Empty(await rig.RevocationsAsync());
    }

    [Fact]
    public async Task TheHandlers_RefuseToRunWithoutTheConsumersTransaction()
    {
        await using var rig = await NewRigAsync();
        await using var scope = rig.Harness.NewScope();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<ConnectionLinkedHandler>().HandleAsync(rig.Linked(T0), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<ConnectionRevokedHandler>().HandleAsync(rig.Revoked(T0), CancellationToken.None));

        Assert.Null(await rig.SyncStateAsync());
    }

    [Fact]
    public async Task NoLogLine_CarriesTheUserOrTheTokens_DuringLinkAndRevoke()
    {
        await using var rig = await NewRigAsync();
        rig.Strava.SetActivities([rig.ActivityDaysAgo(1)]);

        await rig.LinkAsync(rig.Linked(T0));
        await rig.DrainAsync();
        await rig.RevokeAsync(rig.Revoked(T0.AddMinutes(1)));

        LeakCheck.AssertNoSecrets(
            rig.Logs.AllText.ToList(),
            [rig.UserId.ToString(), rig.Athlete.AccessToken, rig.Athlete.RefreshToken],
            "collegamento e revoca");
    }

    private Task<ImportRig> NewRigAsync(bool scripted = false) => ConnectionRigExtensions.CreateConnectionRigAsync(db, scripted);
}
