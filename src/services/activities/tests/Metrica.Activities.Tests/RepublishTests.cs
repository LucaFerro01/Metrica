using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Metrica.Contracts;
using Metrica.TestInfrastructure;

namespace Metrica.Activities.Tests;

/// <summary>
/// Ripubblicazione dello storico (REQ-004; AC-005; DEC-005): ogni attivita' esistente e' pubblicata una sola volta per giro come
/// <c>ActivityStored</c> con id <c>ForActivityRepublished</c>, il cursore in <c>republish_state</c> permette di riprendere, le attivita'
/// cancellate nel frattempo si saltano, l'istante e' strettamente crescente per (utente, fonte) e il lavoro e' spento di default.
/// Database reale (il runner e' chiamato direttamente, ciascun lotto in una transazione); NATS serve solo ai test dell'host.
/// </summary>
/// <remarks>
/// <b>Isolamento.</b> La ripubblicazione scorre TUTTE le attivita' del database e lo stato e' una riga unica: ogni test parte da
/// attivita' e stato vuoti (le classi della collection non girano in parallelo e ogni test crea i propri dati).
/// </remarks>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Republish")]
public sealed class RepublishTests(TimescaleFixture db, NatsFixture nats)
{
    private static readonly DateTimeOffset Clock0 = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero).AddTicks(1_234_567);

    private static readonly DateTimeOffset Clock0Micro = Clock0.AddTicks(-7);

    private static readonly TimeSpan Microsecond = TimeSpan.FromTicks(10);

    private static readonly DateTimeOffset T1 = SourceEvents.T0.AddHours(1);

    private static RepublishRunner NewRunner(
        SourceEventsRig rig, int round = 1, int batchSize = 20, long maxBatchBytes = RepublishOptions.DefaultMaxBatchBytes, ILogger<RepublishRunner>? logger = null) =>
        new(
            rig.Db,
            rig.Publisher,
            rig.Clock,
            Options.Create(new RepublishOptions { Enabled = true, Round = round, BatchSize = batchSize, MaxBatchBytes = maxBatchBytes }),
            logger ?? new ListLogger<RepublishRunner>());

    private async Task<SourceEventsRig> NewRigAsync(ManualTimeProvider? clock = null)
    {
        var rig = await SourceEventsRig.CreateAsync(db, clock ?? new ManualTimeProvider(Clock0));
        await ResetAsync();
        return rig;
    }

    private async Task ResetAsync()
    {
        await MigratedDatabase.EnsureAsync(db);
        await SourceEventsData.ExecuteAsync(
            db,
            "DELETE FROM activities.activity_stream; DELETE FROM activities.activities; DELETE FROM activities.republish_state");
    }

    /// <summary>Inserisce attivita' con createdAt lontano nel passato (l'orologio del test domina l'istante pubblicato).</summary>
    private async Task<List<SeedActivity>> SeedAsync(
        Guid user, int count, string source = "strava", int points = 0, DateTimeOffset? createdAt = null)
    {
        var seeds = Enumerable.Range(0, count)
            .Select(i => SeedActivity.New(user, Sport.Run, ImportedEvents.Start.AddDays(i), points > 0 ? StreamTestData.Build(points) : null) with { Source = source })
            .ToList();
        await ApiData.InsertAsync(db, [.. seeds]);
        await SourceEventsData.ExecuteAsync(
            db,
            "UPDATE activities.activities SET created_at = @c WHERE user_id = @u",
            ("c", createdAt ?? Clock0.AddDays(-30)), ("u", user));
        return seeds;
    }

    private static async Task<List<RepublishBatchResult>> RunToCompletionAsync(RepublishRunner runner)
    {
        var results = new List<RepublishBatchResult>();
        for (var i = 0; i < 1000; i++)
        {
            var result = await runner.RunBatchAsync(CancellationToken.None);
            results.Add(result);
            if (result.Completed)
            {
                return results;
            }
        }

        throw new InvalidOperationException("La ripubblicazione non si e' conclusa.");
    }

    /// <summary>Ordine di (user_id, id) di PostgreSQL: i byte, cioe' il testo esadecimale minuscolo.</summary>
    private static List<SeedActivity> InKeyOrder(IEnumerable<SeedActivity> seeds) =>
        [.. seeds.OrderBy(s => s.UserId.ToString("D"), StringComparer.Ordinal).ThenBy(s => s.Id.ToString("D"), StringComparer.Ordinal)];

    private static IEnumerable<OutboxEvent> Stored(IEnumerable<OutboxEvent> events) =>
        events.Where(e => e.Type == EventNames.ActivityStored);

    private async Task<(int Round, string Status, Guid? UserId, Guid? ActivityId)?> StateAsync()
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT round, status, last_user_id, last_activity_id FROM activities.republish_state", connection);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        return (reader.GetInt32(0), reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetGuid(2), reader.IsDBNull(3) ? null : reader.GetGuid(3));
    }

    // ---- Un evento per attivita' e per giro -----------------------------------------------------------------------------

    [Fact]
    public async Task EveryExistingActivity_IsPublishedExactlyOnce_PerRound_WithTheRepublishedId()
    {
        await using var rig = await NewRigAsync();
        var (u1, u2) = (Guid.NewGuid(), Guid.NewGuid());
        var seeds = (await SeedAsync(u1, 3, points: 15)).Concat(await SeedAsync(u1, 1, source: "file")).Concat(await SeedAsync(u2, 2)).ToList();

        var results = await RunToCompletionAsync(NewRunner(rig, batchSize: 2));

        Assert.True(results.Count > 1);
        Assert.Equal(6, results.Sum(r => r.Published));
        foreach (var user in new[] { u1, u2 })
        {
            var events = await EventsData.OutboxAsync(db, user);
            var expected = seeds.Where(s => s.UserId == user).ToList();
            Assert.Equal(expected.Count, events.Count);
            Assert.All(events, e =>
            {
                Assert.Equal(EventNames.ActivityStoredSubject, e.Subject);
                Assert.Equal(EventNames.ActivityStored, e.Type);
                var envelope = e.Snapshot();
                Assert.Equal(user, envelope.UserId);
                Assert.Equal(1, envelope.Version);
                Assert.Equal(EnvelopeIds.ForActivityRepublished(user, envelope.Data.Source, envelope.Data.ExternalId, envelope.OccurredAt, 1), e.Id);
                Assert.Equal(0, envelope.OccurredAt.Ticks % 10);
            });
            Assert.Equal(
                expected.Select(s => s.Id).Order(),
                events.Select(e => e.Snapshot().Data.ActivityId).Order());
        }

        var withStream = (await EventsData.OutboxAsync(db, u1)).Where(e => e.Snapshot().Data.Stream.TimeOffsetSeconds.Count == 15).ToList();
        Assert.Equal(3, withStream.Count);   // lo stream di ciascuna attivita' e' nella fotografia
        Assert.All(withStream, e => Assert.Equal(Sport.Run, e.Snapshot().Data.Sport));

        var last = InKeyOrder(seeds)[^1];
        Assert.Equal((1, "completed", (Guid?)last.UserId, (Guid?)last.Id), await StateAsync());

        // Lo stesso giro, rilanciato, non pubblica nulla di nuovo.
        var again = await NewRunner(rig, batchSize: 2).RunBatchAsync(CancellationToken.None);
        Assert.True(again.Completed);
        Assert.Equal(0, again.Published);
        Assert.Equal(2, (await EventsData.OutboxAsync(db, u2)).Count);
    }

    [Fact]
    public async Task EventsOfOneSourceAndUser_HaveStrictlyIncreasingInstants_EvenWithAFrozenClock()
    {
        await using var rig = await NewRigAsync();
        var user = Guid.NewGuid();
        await SeedAsync(user, 6);

        await RunToCompletionAsync(NewRunner(rig, batchSize: 4));

        var instants = (await EventsData.OutboxAsync(db, user)).Select(e => e.OccurredAt).ToList();
        Assert.Equal(6, instants.Count);
        Assert.Equal(Clock0Micro, instants[0]);
        Assert.Equal(instants.Select((_, i) => Clock0Micro + i * Microsecond), instants);
        Assert.Equal(instants[^1], await EventsData.ClockAsync(db, user, "strava"));
    }

    [Fact]
    public async Task ANewRound_RepublishesEverythingWithDifferentIds()
    {
        await using var rig = await NewRigAsync();
        var user = Guid.NewGuid();
        var seeds = await SeedAsync(user, 3);
        await RunToCompletionAsync(NewRunner(rig, round: 1));

        await RunToCompletionAsync(NewRunner(rig, round: 2));

        var events = await EventsData.OutboxAsync(db, user);
        Assert.Equal(6, events.Count);
        Assert.Equal(6, events.Select(e => e.Id).Distinct().Count());
        foreach (var seed in seeds)
        {
            var own = events.Where(e => e.Snapshot().Data.ActivityId == seed.Id).ToList();
            Assert.Equal(2, own.Count);
            Assert.Contains(own, e => e.Id == EnvelopeIds.ForActivityRepublished(user, "strava", seed.ExternalId, e.OccurredAt, 1));
            Assert.Contains(own, e => e.Id == EnvelopeIds.ForActivityRepublished(user, "strava", seed.ExternalId, e.OccurredAt, 2));
        }

        Assert.Equal(2, (await StateAsync())!.Value.Round);
        await RunToCompletionAsync(NewRunner(rig, round: 2));   // il giro 2 e' concluso: nulla di nuovo
        Assert.Equal(6, (await EventsData.OutboxAsync(db, user)).Count);
    }

    [Fact]
    public async Task Restart_ResumesFromTheCursor_WithoutRepublishingWhatIsDone()
    {
        var user = Guid.NewGuid();
        List<SeedActivity> ordered;
        await using (var first = await NewRigAsync())
        {
            ordered = InKeyOrder(await SeedAsync(user, 5));

            var one = await NewRunner(first, batchSize: 2).RunBatchAsync(CancellationToken.None);

            Assert.Equal(2, one.Published);
            Assert.False(one.Completed);
            var state = (await StateAsync())!.Value;
            Assert.Equal("running", state.Status);
            Assert.Equal(ordered[1].Id, state.ActivityId);
            Assert.Equal(user, state.UserId);
            Assert.Equal(
                ordered.Take(2).Select(s => s.Id).Order(),
                (await EventsData.OutboxAsync(db, user)).Select(e => e.Snapshot().Data.ActivityId).Order());
        }

        // "Riavvio": un nuovo contesto e un nuovo runner, stesso giro.
        await using var second = await SourceEventsRig.CreateAsync(db, new ManualTimeProvider(Clock0));
        var results = await RunToCompletionAsync(NewRunner(second, batchSize: 2));

        Assert.Equal(3, results.Sum(r => r.Published));
        var events = await EventsData.OutboxAsync(db, user);
        Assert.Equal(5, events.Count);
        Assert.Equal(ordered.Select(s => s.Id).Order(), events.Select(e => e.Snapshot().Data.ActivityId).Order());
    }

    // ---- Cancellazioni --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ActivityDeletedMidway_IsNotPublished_AndTheCursorAdvances_EvenWhenTheDeletionCommitsAfterTheCandidatesAreRead()
    {
        var clock = new ManualTimeProvider(Clock0);
        await using var republisher = await NewRigAsync(clock);
        await using var deleter = await SourceEventsRig.CreateAsync(db, clock);
        var user = Guid.NewGuid();
        var seeds = await SeedAsync(user, 3);
        var victim = seeds[1];

        // La cancellazione tiene il blocco della coppia (utente, fonte) finche' non conferma.
        await using var transaction = await deleter.Db.Database.BeginTransactionAsync();
        await deleter.Deleted.HandleAsync(SourceEvents.Deleted(user, victim.ExternalId, T1), CancellationToken.None);
        var batch = NewRunner(republisher).RunBatchAsync(CancellationToken.None);
        await Task.Delay(500);
        Assert.False(batch.IsCompleted, "la ripubblicazione deve attendere il blocco della coppia");
        await transaction.CommitAsync();
        deleter.Db.ChangeTracker.Clear();
        var result = await batch.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(result.Completed);
        Assert.Equal(2, result.Published);
        Assert.Equal(1, result.SkippedDeleted);
        var events = await EventsData.OutboxAsync(db, user);
        Assert.Equal(3, events.Count);
        Assert.DoesNotContain(Stored(events), e => e.Snapshot().Data.ActivityId == victim.Id);
        var removed = Assert.Single(events, e => e.Type == EventNames.ActivityRemoved);
        Assert.Equal(victim.Id, removed.Removed().Data.ActivityId);
        Assert.Equal(EventNames.ActivityRemoved, events[0].Type);   // la cancellazione ha preso il blocco per prima
        Assert.Equal(3, events.Select(e => e.OccurredAt).Distinct().Count());
        Assert.Equal("completed", (await StateAsync())!.Value.Status);
    }

    [Fact]
    public async Task DeletionAfterTheRepublication_IsPublishedAfterTheRepublishedEvent()
    {
        await using var rig = await NewRigAsync();
        var user = Guid.NewGuid();
        var seed = Assert.Single(await SeedAsync(user, 1));
        await RunToCompletionAsync(NewRunner(rig));

        await rig.DeleteAsync(SourceEvents.Deleted(user, seed.ExternalId, T1));

        var events = await EventsData.OutboxAsync(db, user);
        Assert.Equal([EventNames.ActivityStored, EventNames.ActivityRemoved], events.Select(e => e.Type));
        Assert.True(events[1].OccurredAt > events[0].OccurredAt);
    }

    // ---- Orologio e istante ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task ClockGoingBack_StillGivesStrictlyIncreasingInstants_AcrossRounds()
    {
        var clock = new ManualTimeProvider(Clock0);
        await using var rig = await NewRigAsync(clock);
        var user = Guid.NewGuid();
        await SeedAsync(user, 3);
        await RunToCompletionAsync(NewRunner(rig, round: 1));
        var afterFirst = (await EventsData.OutboxAsync(db, user)).Select(e => e.OccurredAt).ToList();

        clock.Advance(TimeSpan.FromHours(-3));
        await RunToCompletionAsync(NewRunner(rig, round: 2));

        var all = (await EventsData.OutboxAsync(db, user)).Select(e => e.OccurredAt).ToList();
        Assert.Equal(6, all.Count);
        Assert.Equal(6, all.Distinct().Count());
        Assert.True(all.Skip(3).All(i => i > afterFirst.Max()));
        Assert.Equal(afterFirst.Max() + Microsecond, all[3]);
        Assert.Equal(all[^1], await EventsData.ClockAsync(db, user, "strava"));
    }

    [Fact]
    public async Task SourceUpdatedAtInTheFuture_ThenDeletion_PublishesARemovedWithAGreaterInstant()
    {
        await using var rig = await NewRigAsync();
        var user = Guid.NewGuid();
        var seed = Assert.Single(await SeedAsync(user, 1));
        var future = Clock0Micro.AddDays(10);
        await SourceEventsData.ExecuteAsync(
            db, "UPDATE activities.activities SET source_updated_at = @s WHERE id = @a", ("s", future), ("a", seed.Id));

        await RunToCompletionAsync(NewRunner(rig));
        var stored = Assert.Single(await EventsData.OutboxAsync(db, user));
        Assert.Equal(future, stored.OccurredAt);
        Assert.Equal(future, stored.Snapshot().Data.SourceUpdatedAt);

        await rig.DeleteAsync(SourceEvents.Deleted(user, seed.ExternalId, T1));   // l'orologio di activities e' ancora Clock0

        var events = await EventsData.OutboxAsync(db, user);
        Assert.Equal(2, events.Count);
        Assert.Equal(EventNames.ActivityRemoved, events[1].Type);
        Assert.Equal(future + Microsecond, events[1].OccurredAt);
    }

    [Fact]
    public async Task OccurredAt_IsNeverBeforeCreatedAt_NorBeforeTheClock()
    {
        await using var rig = await NewRigAsync();
        var (late, early) = (Guid.NewGuid(), Guid.NewGuid());
        var createdLater = Clock0Micro.AddDays(2).AddTicks(30);
        await SeedAsync(late, 1, createdAt: createdLater);
        await SeedAsync(early, 1);

        await RunToCompletionAsync(NewRunner(rig));

        Assert.Equal(createdLater, Assert.Single(await EventsData.OutboxAsync(db, late)).OccurredAt);
        Assert.Equal(Clock0Micro, Assert.Single(await EventsData.OutboxAsync(db, early)).OccurredAt);
    }

    // ---- Concorrenza con gli eventi normali -----------------------------------------------------------------------------

    [Fact]
    public async Task ConcurrentWithNormalEvents_NoEventIsLost_AndTheInstantsAreStrictlyOrdered()
    {
        var clock = new ManualTimeProvider(Clock0);
        await using var republisher = await NewRigAsync(clock);
        await using var importer = await SourceEventsRig.CreateAsync(db, clock);
        var user = Guid.NewGuid();
        var seeds = await SeedAsync(user, 12);
        var victim = seeds[5];

        var republish = Task.Run(() => RunToCompletionAsync(NewRunner(republisher, batchSize: 3)));
        var normal = Task.Run(async () =>
        {
            for (var i = 0; i < 10; i++)
            {
                await importer.ImportAsync(SourceEvents.Imported(user, $"new-{i}", T1, points: 5, laps: 1));
                if (i == 4)
                {
                    await importer.DeleteAsync(SourceEvents.Deleted(user, victim.ExternalId, T1));
                }
            }
        });
        await Task.WhenAll(republish, normal).WaitAsync(TimeSpan.FromSeconds(120));

        var events = await EventsData.OutboxAsync(db, user);
        var instants = events.Select(e => e.OccurredAt).ToList();
        Assert.Equal(instants.Count, instants.Distinct().Count());
        Assert.Equal(instants.Max(), await EventsData.ClockAsync(db, user, "strava"));
        foreach (var seed in seeds.Where(s => s.Id != victim.Id))
        {
            Assert.Equal(1, Stored(events).Count(e => e.Snapshot().Data.ActivityId == seed.Id));
        }

        Assert.InRange(Stored(events).Count(e => e.Snapshot().Data.ActivityId == victim.Id), 0, 1);
        var removed = Assert.Single(events, e => e.Type == EventNames.ActivityRemoved);
        Assert.All(
            Stored(events).Where(e => e.Snapshot().Data.ActivityId == victim.Id),
            e => Assert.True(e.OccurredAt < removed.OccurredAt));
        for (var i = 0; i < 10; i++)
        {
            var own = Stored(events).Where(e => e.Snapshot().Data.ExternalId == $"new-{i}").ToList();
            Assert.InRange(own.Count, 1, 2);   // l'import e, se il cursore non era gia' passato, la ripubblicazione
        }

        Assert.Equal("completed", (await StateAsync())!.Value.Status);
    }

    // ---- Fonte troppo lunga, limite di byte -----------------------------------------------------------------------------

    [Fact]
    public async Task SourceLongerThanTheLimit_IsSkipped_AndLoggedWithoutValues()
    {
        await using var rig = await NewRigAsync();
        var user = Guid.NewGuid();
        var longSource = new string('x', ActivitiesDbContext.MaxSourceLength + 8);
        await SeedAsync(user, 1, source: longSource);
        await SeedAsync(user, 2);
        var logger = new ListLogger<RepublishRunner>();

        var results = await RunToCompletionAsync(NewRunner(rig, logger: logger));

        Assert.Equal(2, results.Sum(r => r.Published));
        Assert.Equal(1, results.Sum(r => r.SkippedLongSource));
        var events = await EventsData.OutboxAsync(db, user);
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal("strava", e.Snapshot().Data.Source));
        Assert.Contains(logger.Messages, m => m.Contains("1 attivita", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, m => m.Contains("xxxx", StringComparison.Ordinal) || m.Contains(user.ToString(), StringComparison.OrdinalIgnoreCase));
        Assert.Equal("completed", (await StateAsync())!.Value.Status);
    }

    [Fact]
    public async Task ByteLimit_EndsTheBatch_ButAlwaysPublishesAtLeastOneActivity()
    {
        await using var rig = await NewRigAsync();
        var user = Guid.NewGuid();
        await SeedAsync(user, 4, points: 200);

        // Limite minimo: ogni lotto avanza comunque di una attivita'.
        var results = await RunToCompletionAsync(NewRunner(rig, round: 1, batchSize: 100, maxBatchBytes: 1));
        Assert.Equal([1, 1, 1, 1], results.Select(r => r.Published));
        Assert.All(results.Take(3), r => Assert.False(r.Completed));
        var size = (await EventsData.OutboxAsync(db, user)).Max(e => e.Payload.Length);

        // Un limite di una volta e mezza il payload: due attivita' per lotto (il lotto termina quando la somma lo supera).
        var results2 = await RunToCompletionAsync(NewRunner(rig, round: 2, batchSize: 100, maxBatchBytes: size + size / 2));
        Assert.Equal([2, 2], results2.Select(r => r.Published));
        Assert.True(results2[0].PayloadBytes > size + size / 2);

        // Il limite di attivita' per lotto vale anche con un limite di byte alto.
        var results3 = await RunToCompletionAsync(NewRunner(rig, round: 3, batchSize: 3));
        Assert.Equal([3, 1], results3.Select(r => r.Published));
        Assert.Equal(12, (await EventsData.OutboxAsync(db, user)).Count);
    }

    // ---- Host: spento di default, acceso da Republish:Enabled -----------------------------------------------------------

    [Fact]
    public async Task Host_ByDefault_DoesNotStartTheRepublication()
    {
        await ResetAsync();
        var user = Guid.NewGuid();
        await SeedAsync(user, 2);
        await using var host = ActivitiesHost.Development(db, nats, userId: Guid.NewGuid());
        using var client = host.Start();

        await Task.Delay(1500);

        Assert.Empty(await EventsData.OutboxAsync(db, user));
        Assert.Null(await StateAsync());
    }

    [Fact]
    public async Task Host_WithRepublishEnabled_PublishesEveryActivityOnce_AndStops()
    {
        await ResetAsync();
        var user = Guid.NewGuid();
        var seeds = await SeedAsync(user, 5);
        var settings = new Dictionary<string, string?>
        {
            ["Republish:Enabled"] = "true",
            ["Republish:Round"] = "3",
            ["Republish:BatchSize"] = "2",
        };
        await using var host = ActivitiesHost.Development(db, nats, userId: Guid.NewGuid(), startupSettings: settings);
        using var client = host.Start();

        await Eventually.AssertAsync(
            async () => (await StateAsync())?.Status == "completed", TimeSpan.FromSeconds(60), "ripubblicazione conclusa");

        var events = await EventsData.OutboxAsync(db, user);
        Assert.Equal(5, events.Count);
        Assert.Equal(seeds.Select(s => s.Id).Order(), events.Select(e => e.Snapshot().Data.ActivityId).Order());
        Assert.Equal(3, (await StateAsync())!.Value.Round);
        await Task.Delay(500);
        Assert.Equal(5, (await EventsData.OutboxAsync(db, user)).Count);   // si e' fermato
    }

    // ---- Opzioni --------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("Republish:Round", "0")]
    [InlineData("Republish:Round", "-1")]
    [InlineData("Republish:Round", "abc")]
    [InlineData("Republish:BatchSize", "0")]
    [InlineData("Republish:BatchSize", "101")]
    [InlineData("Republish:BatchSize", "abc")]
    [InlineData("Republish:MaxBatchBytes", "0")]
    [InlineData("Republish:MaxBatchBytes", "-5")]
    [InlineData("Republish:Enabled", "forse")]
    [InlineData("Republish:BatchSiz", "10")]
    [InlineData("Republish:Unknown", "1")]
    public async Task InvalidOrUnknownConfiguration_FailsAtStartup_NamingTheKey(string key, string value)
    {
        await MigratedDatabase.EnsureAsync(db);
        await using var host = ActivitiesHost.Development(
            db, nats, userId: Guid.NewGuid(), startupSettings: new Dictionary<string, string?> { [key] = value });

        var error = Record.Exception(() => host.Start());

        Assert.NotNull(error);
        var messages = string.Join(" | ", Chain(error));
        Assert.Contains(key.Split(':')[1], messages, StringComparison.Ordinal);
    }

    private static IEnumerable<string> Chain(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            yield return exception.Message;
        }
    }
}

/// <summary>Valori predefiniti, limiti e validazione delle opzioni, e servizio spento: nessun database.</summary>
[Trait("Category", "Republish")]
public sealed class RepublishOptionsTests
{
    private static string[] Failures(RepublishOptions options) =>
        [.. new RepublishOptionsValidator().Validate(null, options).Failures ?? []];

    [Fact]
    public void Defaults_AreOffWithTheDocumentedLimits()
    {
        var options = new RepublishOptions();

        Assert.False(options.Enabled);
        Assert.Equal(1, options.Round);
        Assert.Equal(20, options.BatchSize);
        Assert.Equal(100, RepublishOptions.MaxBatchSize);
        Assert.Equal(16L * 1024 * 1024, options.MaxBatchBytes);
        Assert.Empty(Failures(options));
    }

    [Theory]
    [InlineData(1, 1, 1, true)]
    [InlineData(7, 100, long.MaxValue, true)]
    [InlineData(0, 20, 1, false)]
    [InlineData(1, 0, 1, false)]
    [InlineData(1, 101, 1, false)]
    [InlineData(1, 20, 0, false)]
    public void Validation_AcceptsOnlyTheDocumentedRanges(int round, int batchSize, long maxBatchBytes, bool valid)
    {
        var failures = Failures(new RepublishOptions { Round = round, BatchSize = batchSize, MaxBatchBytes = maxBatchBytes });

        Assert.Equal(valid, failures.Length == 0);
        Assert.All(failures, f => Assert.Contains("Republish:", f, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Service_WhenDisabled_NeverTouchesTheDatabase_AndEndsAtOnce()
    {
        var service = new RepublishService(new ThrowingScopeFactory(), Options.Create(new RepublishOptions()), new ListLogger<RepublishService>());

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        Assert.True(service.ExecuteTask.IsCompletedSuccessfully);
    }

    private sealed class ThrowingScopeFactory : Microsoft.Extensions.DependencyInjection.IServiceScopeFactory
    {
        public Microsoft.Extensions.DependencyInjection.IServiceScope CreateScope() =>
            throw new InvalidOperationException("Il servizio spento non deve creare scope.");
    }
}

/// <summary>Logger di prova che conserva i messaggi gia' formattati.</summary>
internal sealed class ListLogger<T> : ILogger<T>
{
    private readonly List<string> _messages = [];

    public IReadOnlyList<string> Messages
    {
        get
        {
            lock (_messages)
            {
                return [.. _messages];
            }
        }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_messages)
        {
            _messages.Add(formatter(state, exception));
        }
    }
}
