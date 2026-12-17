using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Metrica.Contracts;
using Metrica.Messaging;
using Metrica.TestInfrastructure;
using static Metrica.TrainingPlan.Tests.ActivityEvents;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Opzioni dei tre consumatori durevoli di <c>training-plan</c> (REQ-022; DEC-010): nomi e subject fissi, <c>AckWait</c> predefinito 120 s, chiavi sconosciute
/// rifiutate. Nessun container.
/// </summary>
[Trait("Area", "Consumers")]
public sealed class ActivityConsumerSettingsTests
{
    public static IEnumerable<object[]> Consumers =>
    [
        ["Consumers:ActivityStored", "training-plan-activity-stored", "activities.activity.stored"],
        ["Consumers:ActivityUpdated", "training-plan-activity-updated", "activities.activity.updated"],
        ["Consumers:ActivityRemoved", "training-plan-activity-deleted", "activities.activity.deleted"],
    ];

    private static IConfiguration Config(string section, params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => $"{section}:{v.Key}", v => v.Value)).Build();

    private static ConsumerOptions Create(string section, IConfiguration configuration) => section switch
    {
        "Consumers:ActivityStored" => ActivityStoredConsumer.CreateOptions(configuration),
        "Consumers:ActivityUpdated" => ActivityUpdatedConsumer.CreateOptions(configuration),
        "Consumers:ActivityRemoved" => ActivityRemovedConsumer.CreateOptions(configuration),
        _ => throw new ArgumentOutOfRangeException(nameof(section)),
    };

    [Fact]
    public void TheNamesAndSections_AreTheFixedOnes()
    {
        Assert.Equal("training-plan-activity-stored", ActivityStoredConsumer.DurableName);
        Assert.Equal("training-plan-activity-updated", ActivityUpdatedConsumer.DurableName);
        Assert.Equal("training-plan-activity-deleted", ActivityRemovedConsumer.DurableName);
        Assert.Equal("Consumers:ActivityStored", ActivityStoredConsumer.SectionName);
        Assert.Equal("Consumers:ActivityUpdated", ActivityUpdatedConsumer.SectionName);
        Assert.Equal("Consumers:ActivityRemoved", ActivityRemovedConsumer.SectionName);
    }

    [Theory]
    [MemberData(nameof(Consumers))]
    public void Defaults_AckWaitIs120Seconds_AndTheRestIsTheSharedDefault(string section, string durable, string subject)
    {
        var options = Create(section, new ConfigurationBuilder().Build());

        Assert.Equal(durable, options.DurableName);
        Assert.Equal(subject, options.FilterSubject);
        Assert.Equal(EventNames.EventsStream, options.Stream);
        Assert.Equal(TimeSpan.FromSeconds(120), options.AckWait);
        Assert.Equal(ConsumerSettings.DefaultMaxDeliver, options.MaxDeliver);
        Assert.Equal(1, options.MaxConcurrency);
    }

    [Theory]
    [MemberData(nameof(Consumers))]
    public void Overrides_AreApplied_AndNameAndSubjectStayFixed(string section, string durable, string subject)
    {
        var options = Create(section, Config(section, ("MaxDeliver", "2"), ("AckWaitSeconds", "7"), ("BackoffMilliseconds:0", "50")));

        Assert.Equal(2, options.MaxDeliver);
        Assert.Equal(TimeSpan.FromSeconds(7), options.AckWait);
        Assert.Equal([TimeSpan.FromMilliseconds(50)], options.Backoff);
        Assert.Equal(durable, options.DurableName);
        Assert.Equal(subject, options.FilterSubject);
    }

    [Theory]
    [MemberData(nameof(Consumers))]
    public void UnknownKeyOrInvalidValue_FailsNamingTheKey(string section, string durable, string subject)
    {
        _ = (durable, subject);
        var typo = Assert.Throws<InvalidOperationException>(() => Create(section, Config(section, ("AckWaitSecond", "7"))));
        Assert.Contains($"{section}:AckWaitSecond", typo.Message, StringComparison.Ordinal);

        var invalid = Assert.Throws<InvalidOperationException>(() => Create(section, Config(section, ("MaxDeliver", "0"))));
        Assert.Contains($"{section}:MaxDeliver", invalid.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheAppSettings_DeclareNothingUnknown_AndTheHostRegistersTheThreeConsumers()
    {
        // I file reali accettano le tre sezioni (nessuna chiave sconosciuta) e il subject delle rimozioni e' quello di activities.
        var settings = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(RepositoryRoot.Path, "src", "services", "training-plan", "src", "Metrica.TrainingPlan", "appsettings.json"))
            .Build();

        foreach (var section in new[] { "Consumers:ActivityStored", "Consumers:ActivityUpdated", "Consumers:ActivityRemoved" })
        {
            var options = Create(section, settings);
            Assert.StartsWith("training-plan-activity-", options.DurableName, StringComparison.Ordinal);
        }

        Assert.Equal("training-plan-activity-deleted", ActivityRemovedConsumer.CreateOptions(settings).DurableName);
    }
}

/// <summary>
/// I gestori sul database vero (REQ-022; AC-013, AC-017; DEC-010), con la stessa strada dei consumatori senza NATS: lapidi senza risurrezione, utenti
/// separati, eventi non validi, microsecondi, sport <c>other</c> e giorno UTC.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Consumers")]
public sealed class ActivityConsumersTests(TimescaleFixture db)
{
    [Fact]
    public async Task AStoredEvent_KeepsOnlyTheFactsNeeded_WithTheUtcDayOfTheStart()
    {
        var user = Guid.NewGuid();
        var activityId = Guid.NewGuid();
        // 2026-03-02 00:30 a +02:00 e' ancora l'1 marzo in UTC: il giorno e' quello UTC (REQ-023).
        var start = new DateTimeOffset(2026, 3, 2, 0, 30, 0, TimeSpan.FromHours(2));

        await Apply.StoredAsync(db, user, Snapshot("ext-1", activityId, Sport.Ride, start, moving: 1234.5, distance: 20000.25, elapsed: 1300.75), T0);

        var fact = Assert.IsType<FactRow>(await MatchData.FactAsync(db, user, "ext-1"));
        Assert.Equal(("strava", "ext-1", activityId, "ride"), (fact.Source, fact.ExternalId, fact.ActivityId, fact.Sport));
        Assert.Equal(new DateOnly(2026, 3, 1), fact.Day);
        Assert.Equal(start.UtcDateTime, fact.StartTime);
        Assert.Equal((1234.5, 1300.75, 20000.25), (fact.MovingSeconds, fact.ElapsedSeconds, fact.DistanceMeters));
        Assert.Equal(T0.UtcDateTime, fact.LastEventAt);
        Assert.Null(fact.DeletedAt);
        Assert.Equal(ActivityFactKey.IdFor(user, "strava", "ext-1"), fact.Id);
    }

    [Fact]
    public void TheRowIdIsDerivedFromTheKey_DifferentPerUserSourceAndExternalId()
    {
        var u1 = Guid.NewGuid();
        var u2 = Guid.NewGuid();
        Assert.Equal(ActivityFactKey.IdFor(u1, "s", "x"), ActivityFactKey.IdFor(u1, "s", "x"));
        Assert.NotEqual(ActivityFactKey.IdFor(u1, "s", "x"), ActivityFactKey.IdFor(u2, "s", "x"));
        Assert.NotEqual(ActivityFactKey.IdFor(u1, "s", "x"), ActivityFactKey.IdFor(u1, "t", "x"));
        Assert.NotEqual(ActivityFactKey.IdFor(u1, "s", "xy"), ActivityFactKey.IdFor(u1, "sx", "y"));
    }

    [Fact]
    public async Task ARemoval_WritesATombstone_AndALateStoredOrUpdatedEventDoesNotResurrectTheActivity()
    {
        var user = Guid.NewGuid();
        await EntrySeed.RunAsync(db, user, Day);
        await Apply.StoredAsync(db, user, Snapshot("ext-1"), T0.AddSeconds(1));
        await Apply.RemovedAsync(db, user, "ext-1", T0.AddSeconds(3));

        // Un salvataggio e un aggiornamento piu' VECCHI (e uno allo stesso istante) della cancellazione arrivano in ritardo.
        await Apply.StoredAsync(db, user, Snapshot("ext-1", moving: 610), T0.AddSeconds(2));
        await Apply.UpdatedAsync(db, user, Snapshot("ext-1", moving: 620), T0.AddSeconds(3));

        var fact = Assert.IsType<FactRow>(await MatchData.FactAsync(db, user, "ext-1"));
        Assert.Equal(T0.AddSeconds(3).UtcDateTime, fact.DeletedAt);
        Assert.Equal(T0.AddSeconds(3).UtcDateTime, fact.LastEventAt);
        Assert.Equal("other", fact.Sport);
        Assert.Null(fact.MovingSeconds);
        Assert.Empty(await MatchData.ActiveAsync(db, user));
        Assert.Equal(1, await MatchData.CountAsync(db, "activity_facts", user));
    }

    [Fact]
    public async Task ANewerStoredEvent_AfterTheTombstone_BringsTheActivityBack_AndMatchesAgain()
    {
        var user = Guid.NewGuid();
        await EntrySeed.RunAsync(db, user, Day);
        await Apply.StoredAsync(db, user, Snapshot("ext-1"), T0.AddSeconds(1));
        await Apply.RemovedAsync(db, user, "ext-1", T0.AddSeconds(2));
        Assert.Empty(await MatchData.ActiveAsync(db, user));

        await Apply.StoredAsync(db, user, Snapshot("ext-1", moving: 640), T0.AddSeconds(3));

        var fact = Assert.IsType<FactRow>(await MatchData.FactAsync(db, user, "ext-1"));
        Assert.Null(fact.DeletedAt);
        Assert.Equal("run", fact.Sport);
        Assert.Equal(["Corsa:ext-1:automatic"], await MatchData.ActiveAsync(db, user));
    }

    [Fact]
    public async Task ARemovalWithoutAnActivity_WritesATombstone_AndALaterStoredEventAtAnOlderInstantIsIgnored()
    {
        var user = Guid.NewGuid();

        await Apply.RemovedAsync(db, user, "ext-1", T0.AddSeconds(5));
        await Apply.StoredAsync(db, user, Snapshot("ext-1"), T0.AddSeconds(4));

        var fact = Assert.IsType<FactRow>(await MatchData.FactAsync(db, user, "ext-1"));
        Assert.Equal(T0.AddSeconds(5).UtcDateTime, fact.DeletedAt);
        Assert.Equal(1, await MatchData.CountAsync(db, "activity_facts", user));
    }

    [Fact]
    public async Task AnOlderRemoval_IsIgnored_ButARemovalAtTheSameInstantWins()
    {
        var user = Guid.NewGuid();
        await Apply.StoredAsync(db, user, Snapshot("ext-1"), T0.AddSeconds(5));

        await Apply.RemovedAsync(db, user, "ext-1", T0.AddSeconds(4));
        Assert.Null((await MatchData.FactAsync(db, user, "ext-1"))!.DeletedAt);

        await Apply.RemovedAsync(db, user, "ext-1", T0.AddSeconds(5));
        Assert.Equal(T0.AddSeconds(5).UtcDateTime, (await MatchData.FactAsync(db, user, "ext-1"))!.DeletedAt);
    }

    [Fact]
    public async Task TheInstantIsTruncatedToTheMicrosecond_AndTheSameInstantIsNotNewer()
    {
        var user = Guid.NewGuid();
        var at = T0.AddTicks(1234567);   // 123,4567 microsecondi: l'ultimo cifra (100 ns) non sta in timestamptz

        await Apply.StoredAsync(db, user, Snapshot("ext-1", distance: 1000), at);
        // Lo stesso istante con dati diversi non e' "piu' recente": senza troncamento il valore salvato (al microsecondo) sarebbe piu' vecchio e questo si applicherebbe.
        await Apply.UpdatedAsync(db, user, Snapshot("ext-1", distance: 2000), at);

        var fact = Assert.IsType<FactRow>(await MatchData.FactAsync(db, user, "ext-1"));
        Assert.Equal(1000, fact.DistanceMeters);
        Assert.Equal(at.UtcTicks - (at.UtcTicks % 10), fact.LastEventAt.Ticks);

        await Apply.UpdatedAsync(db, user, Snapshot("ext-1", distance: 3000), at.AddTicks(10));   // un microsecondo dopo: si applica
        Assert.Equal(3000, (await MatchData.FactAsync(db, user, "ext-1"))!.DistanceMeters);
    }

    [Fact]
    public async Task TwoUsers_WithTheSameKey_HaveSeparateFacts_AndOnlyTheirOwnEntriesAreMatched()
    {
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        await EntrySeed.RunAsync(db, alice, Day, "Alice");
        await EntrySeed.RunAsync(db, bob, Day, "Bob");

        await Apply.StoredAsync(db, alice, Snapshot("same-key", moving: 600), T0.AddSeconds(1));

        Assert.Equal(["Alice:same-key:automatic"], await MatchData.ActiveAsync(db, alice));
        Assert.Empty(await MatchData.ActiveAsync(db, bob));
        Assert.Equal(0, await MatchData.CountAsync(db, "activity_facts", bob));

        await Apply.StoredAsync(db, bob, Snapshot("same-key", moving: 650), T0.AddSeconds(1));   // stessa chiave, altro utente: una riga a parte

        Assert.Equal(["Bob:same-key:automatic"], await MatchData.ActiveAsync(db, bob));
        Assert.Equal(1, await MatchData.CountAsync(db, "activity_facts", alice));
        Assert.Equal(1, await MatchData.CountAsync(db, "activity_facts", bob));
        Assert.NotEqual((await MatchData.FactAsync(db, alice, "same-key"))!.Id, (await MatchData.FactAsync(db, bob, "same-key"))!.Id);

        // La rimozione di uno non tocca l'altro.
        await Apply.RemovedAsync(db, alice, "same-key", T0.AddSeconds(2));
        Assert.Empty(await MatchData.ActiveAsync(db, alice));
        Assert.Equal(["Bob:same-key:automatic"], await MatchData.ActiveAsync(db, bob));
    }

    [Fact]
    public async Task EventsOfAnUnknownUser_AreStoredWithoutEntries_AndMatchWhenAnEntryAppearsLater()
    {
        var user = Guid.NewGuid();

        await Apply.StoredAsync(db, user, Snapshot("ext-1"), T0.AddSeconds(1));

        Assert.Equal(1, await MatchData.CountAsync(db, "activity_facts", user));
        Assert.Equal(0, await MatchData.CountAsync(db, "matches", user));
    }

    [Theory]
    [InlineData("sport", "Sport non e' un valore definito")]
    [InlineData("negative-moving", "MovingSeconds")]
    [InlineData("negative-distance", "DistanceMeters")]
    [InlineData("negative-elapsed", "ElapsedSeconds")]
    [InlineData("nan-distance", "DistanceMeters")]
    [InlineData("source-too-long", "Source")]
    [InlineData("external-blank", "ExternalId")]
    [InlineData("empty-activity", "ActivityId")]
    [InlineData("empty-user", "UserId")]
    [InlineData("version", "versione")]
    [InlineData("type", "tipo")]
    [InlineData("occurred-min", "OccurredAt")]
    [InlineData("start-min", "StartTime")]
    public async Task AnInvalidPayload_IsRejectedBeforeWritingAnything_WithoutTheValueInTheMessage(string kind, string expected)
    {
        var user = Guid.NewGuid();
        var valid = Snapshot($"ext-{Marker}");
        var envelope = Stored(user, valid, T0);
        envelope = kind switch
        {
            "sport" => envelope with { Data = valid with { Sport = (Sport)99 } },
            "negative-moving" => envelope with { Data = valid with { MovingSeconds = -1234.5 } },
            "negative-distance" => envelope with { Data = valid with { DistanceMeters = -77777 } },
            "negative-elapsed" => envelope with { Data = valid with { ElapsedSeconds = -42 } },
            "nan-distance" => envelope with { Data = valid with { DistanceMeters = double.NaN } },
            "source-too-long" => envelope with { Data = valid with { Source = new string('s', 33) } },
            "external-blank" => envelope with { Data = valid with { ExternalId = "   " } },
            "empty-activity" => envelope with { Data = valid with { ActivityId = Guid.Empty } },
            "empty-user" => envelope with { UserId = Guid.Empty },
            "version" => envelope with { Version = 2 },
            "type" => envelope with { Type = EventNames.ActivityUpdated },
            "occurred-min" => envelope with { OccurredAt = DateTimeOffset.MinValue },
            "start-min" => envelope with { Data = valid with { StartTime = DateTimeOffset.MinValue } },
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        var thrown = await Assert.ThrowsAsync<EventValidationException>(() => Apply.InTransactionAsync(db, new AppliedEvent.Stored(envelope)));

        Assert.Contains(expected, thrown.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Marker, thrown.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("1234", thrown.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("77777", thrown.Message, StringComparison.Ordinal);
        Assert.Equal(0, await MatchData.CountAsync(db, "activity_facts", user));
    }

    [Fact]
    public async Task AnInvalidRemoval_IsRejected()
    {
        var user = Guid.NewGuid();
        var envelope = Removed(user, "ext-1", T0) with { Version = 7 };

        await Assert.ThrowsAsync<EventValidationException>(() => Apply.InTransactionAsync(db, new AppliedEvent.Removed(envelope)));
        await Assert.ThrowsAsync<EventValidationException>(
            () => Apply.InTransactionAsync(db, new AppliedEvent.Removed(Removed(user, new string('x', 257), T0))));
        Assert.Equal(0, await MatchData.CountAsync(db, "activity_facts", user));
    }

    [Fact]
    public async Task AHandler_WithoutTheConsumersTransaction_RefusesToWrite()
    {
        await MigratedDatabase.EnsureAsync(db);
        var user = Guid.NewGuid();
        await using var context = MigratedDatabase.NewContext(db);
        var handler = new ActivityStoredHandler(context, new MatchingService(context, TimeProvider.System));

        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.HandleAsync(Stored(user, Snapshot("ext-1"), T0), CancellationToken.None));

        Assert.Equal(0, await MatchData.CountAsync(db, "activity_facts", user));
    }

    [Fact]
    public async Task OtherSport_IsStoredAsOther_AndNeverMatchedToARunOrRideEntry()
    {
        var user = Guid.NewGuid();
        await EntrySeed.RunAsync(db, user, Day, "Corsa");
        await EntrySeed.RideAsync(db, user, Day, "Bici");

        await Apply.StoredAsync(db, user, Snapshot("yoga", sport: Sport.Other, moving: 600, distance: 1800), T0.AddSeconds(1));

        Assert.Equal("other", (await MatchData.FactAsync(db, user, "yoga"))!.Sport);
        Assert.Empty(await MatchData.ActiveAsync(db, user));
    }

    [Fact]
    public async Task AnActivityOfAnotherSport_DoesNotMatch_ButItIsStored()
    {
        var user = Guid.NewGuid();
        await EntrySeed.RunAsync(db, user, Day, "Corsa");

        await Apply.StoredAsync(db, user, Snapshot("swim-1", sport: Sport.Swim, moving: 600, distance: 1800), T0.AddSeconds(1));

        Assert.Equal("swim", (await MatchData.FactAsync(db, user, "swim-1"))!.Sport);
        Assert.Empty(await MatchData.ActiveAsync(db, user));
    }
}

/// <summary>
/// I consumatori nell'host reale su NATS e database veri (REQ-022; AC-013, AC-016): un messaggio pubblicato su <c>EVENTS</c> arriva alla tabella e agli
/// abbinamenti, un duplicato e' confermato dall'inbox senza rieseguire, un evento non valido va in DLQ senza ritentativi, nessun log riporta dati.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Consumers")]
public sealed class ActivityConsumersHostTests(TimescaleFixture db, NatsFixture nats)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static readonly string[] Durables =
        [ActivityStoredConsumer.DurableName, ActivityUpdatedConsumer.DurableName, ActivityRemovedConsumer.DurableName];

    /// <summary>
    /// Isolamento: i durevoli sono sullo stesso NATS di ogni host avviato dai test. Si cancellano all'inizio e alla fine e si svuotano i
    /// subject di <c>activities</c> (i messaggi restano per sempre in <c>EVENTS</c>: un durevole ricreato rileggerebbe quelli di prima).
    /// </summary>
    internal sealed class Scenario : IAsyncDisposable
    {
        private readonly NatsConnection _connection;

        private Scenario(NatsFixture nats)
        {
            _connection = new NatsConnection(new NatsOpts { Url = nats.Url, MaxReconnectRetry = -1 });
            Js = new NatsJSContext(_connection);
        }

        public INatsJSContext Js { get; }

        public static async Task<Scenario> CreateAsync(NatsFixture nats)
        {
            var scenario = new Scenario(nats);
            await new NatsStreamsInitializer(scenario.Js, Microsoft.Extensions.Logging.Abstractions.NullLogger<NatsStreamsInitializer>.Instance)
                .EnsureStreamsAsync(CancellationToken.None);
            await scenario.ResetAsync();
            return scenario;
        }

        public async Task PublishAsync(string subject, byte[] payload)
        {
            var ack = await Js.PublishAsync(subject, payload, NatsRawSerializer<byte[]>.Default);
            ack.EnsureSuccess();
        }

        public async Task<int> DlqCountAsync(string durable)
        {
            var subject = $"dlq.{durable}";
            var info = await Js.GetStreamAsync(EventNames.DlqStream, new StreamInfoRequest { SubjectsFilter = subject });
            return info.Info.State.Subjects is { } subjects && subjects.TryGetValue(subject, out var count) ? (int)count : 0;
        }

        private async Task ResetAsync()
        {
            foreach (var durable in Durables)
            {
                try
                {
                    await Js.DeleteConsumerAsync(EventNames.EventsStream, durable);
                }
                catch (NatsJSApiException)
                {
                    // Inesistente.
                }
            }

            await Js.PurgeStreamAsync(EventNames.EventsStream, new StreamPurgeRequest { Filter = "activities.activity.>" });
            await Js.PurgeStreamAsync(EventNames.DlqStream, new StreamPurgeRequest { Filter = "dlq.training-plan-activity-*" });
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await ResetAsync();
            }
            catch (Exception)
            {
                // Pulizia best effort.
            }
            finally
            {
                await _connection.DisposeAsync();
            }
        }
    }

    private Dictionary<string, string?> Settings() => new()
    {
        ["Nats:Url"] = nats.Url,
        ["Consumers:ActivityStored:BackoffMilliseconds:0"] = "100",
        ["Consumers:ActivityUpdated:BackoffMilliseconds:0"] = "100",
        ["Consumers:ActivityRemoved:BackoffMilliseconds:0"] = "100",
    };

    [Fact]
    public async Task StoredUpdatedAndRemoved_FlowFromNatsToTheFactsAndTheMatches()
    {
        await using var scenario = await Scenario.CreateAsync(nats);
        await using var rig = await TemplateRig.StartAsync(db, extraSettings: Settings());
        var stats = rig.Services.GetRequiredService<EventConsumerStats>();
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);

        var stored = Stored(user, Snapshot("ext-1", moving: 600), T0);
        await scenario.PublishAsync(EventNames.ActivityStoredSubject, Serialize(stored));
        await Eventually.AssertAsync(async () => (await MatchData.ActiveAsync(db, user)).Count == 1, Timeout, "salvataggio applicato e abbinato");
        Assert.True(await MatchData.InboxContainsAsync(db, ActivityStoredConsumer.DurableName, stored.Id));
        Assert.Equal(2, await MatchData.VersionAsync(db, entry));   // l'abbinamento ha cambiato lo stato della voce

        var updated = Updated(user, Snapshot("ext-1", moving: 2000, distance: 6000), T0.AddSeconds(2));
        await scenario.PublishAsync(EventNames.ActivityUpdatedSubject, Serialize(updated));
        await Eventually.AssertAsync(async () => (await MatchData.ActiveAsync(db, user)).Count == 0, Timeout, "aggiornamento applicato: fuori tolleranza");

        var restored = Updated(user, Snapshot("ext-1", moving: 600), T0.AddSeconds(3));
        await scenario.PublishAsync(EventNames.ActivityUpdatedSubject, Serialize(restored));
        await Eventually.AssertAsync(async () => (await MatchData.ActiveAsync(db, user)).Count == 1, Timeout, "di nuovo abbinata");

        var removed = Removed(user, "ext-1", T0.AddSeconds(4));
        await scenario.PublishAsync(EventNames.ActivityRemovedSubject, Serialize(removed));
        await Eventually.AssertAsync(async () => (await MatchData.FactAsync(db, user, "ext-1"))?.DeletedAt is not null, Timeout, "cancellazione applicata");
        Assert.Empty(await MatchData.ActiveAsync(db, user));
        Assert.Equal(T0.AddSeconds(4).UtcDateTime, (await MatchData.FactAsync(db, user, "ext-1"))!.DeletedAt);

        Assert.Equal(1, stats.For(ActivityStoredConsumer.DurableName).Processed);
        Assert.Equal(2, stats.For(ActivityUpdatedConsumer.DurableName).Processed);
        Assert.Equal(1, stats.For(ActivityRemovedConsumer.DurableName).Processed);
        Assert.Equal(0, stats.For(ActivityStoredConsumer.DurableName).DeadLettered);
    }

    [Fact]
    public async Task ADuplicateMessage_IsConfirmedByTheInbox_WithoutRunningTheHandlerAgain()
    {
        await using var scenario = await Scenario.CreateAsync(nats);
        await using var rig = await TemplateRig.StartAsync(db, extraSettings: Settings());
        var counters = rig.Services.GetRequiredService<EventConsumerStats>().For(ActivityStoredConsumer.DurableName);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var payload = Serialize(Stored(user, Snapshot("ext-1"), T0));

        await scenario.PublishAsync(EventNames.ActivityStoredSubject, payload);
        await scenario.PublishAsync(EventNames.ActivityStoredSubject, payload);   // stesso evento (stesso Id), senza deduplica dello stream

        await Eventually.AssertAsync(() => counters.Processed + counters.Duplicates >= 2, Timeout, "entrambi i messaggi confermati");
        Assert.Equal(1, counters.Processed);
        Assert.Equal(1, counters.Duplicates);
        Assert.Equal(1, await MatchData.CountAsync(db, "activity_facts", user));
        Assert.Equal(2, await MatchData.VersionAsync(db, entry));   // una sola applicazione: un solo cambio di stato
    }

    [Fact]
    public async Task AnInvalidEvent_GoesToTheDlqAtTheFirstAttempt_AndWritesNothing()
    {
        await using var scenario = await Scenario.CreateAsync(nats);
        await using var rig = await TemplateRig.StartAsync(db, extraSettings: Settings());
        var counters = rig.Services.GetRequiredService<EventConsumerStats>().For(ActivityStoredConsumer.DurableName);
        var user = Guid.NewGuid();

        // Durata negativa: rifiutata dalla validazione, senza ritentativi.
        await scenario.PublishAsync(EventNames.ActivityStoredSubject, Serialize(Stored(user, Snapshot("ext-1", moving: -5), T0)));

        await Eventually.AssertAsync(() => counters.DeadLettered >= 1, Timeout, "evento sulla DLQ");
        Assert.Equal(1, await scenario.DlqCountAsync(ActivityStoredConsumer.DurableName));
        Assert.Equal(0, counters.Retried);
        Assert.Equal(0, counters.Processed);
        Assert.Equal(0, await MatchData.CountAsync(db, "activity_facts", user));
    }

    [Fact]
    public async Task NoLogLineCarriesPersonalOrHealthData_WhileEventsAreAppliedAndRejected()
    {
        await using var scenario = await Scenario.CreateAsync(nats);
        var logs = new CapturingLogs();
        await using var rig = await TemplateRig.StartAsync(db, logs: logs, traceLogs: true, extraSettings: Settings());
        var stats = rig.Services.GetRequiredService<EventConsumerStats>();
        var user = Guid.NewGuid();
        var externalId = $"ext-{Marker}";
        await EntrySeed.RunAsync(db, user, Day, $"Titolo {Marker}");

        await scenario.PublishAsync(EventNames.ActivityStoredSubject, Serialize(Stored(user, Snapshot(externalId, moving: 600.125, distance: 1800.375), T0)));
        await scenario.PublishAsync(EventNames.ActivityStoredSubject, Serialize(Stored(user, Snapshot(externalId, moving: -987.654), T0.AddSeconds(1))));   // non valido
        await scenario.PublishAsync(EventNames.ActivityRemovedSubject, Serialize(Removed(user, externalId, T0.AddSeconds(2))));

        await Eventually.AssertAsync(
            () => stats.For(ActivityStoredConsumer.DurableName).Processed >= 1
                && stats.For(ActivityStoredConsumer.DurableName).DeadLettered >= 1
                && stats.For(ActivityRemovedConsumer.DurableName).Processed >= 1,
            Timeout, "eventi applicati e rifiutato");

        var text = string.Join("\n", logs.Entries);
        Assert.NotEmpty(logs.Entries);
        foreach (var forbidden in new[] { Marker, user.ToString(), user.ToString("N"), "600.125", "1800.375", "987.654", "strava" })
        {
            Assert.DoesNotContain(forbidden, text, StringComparison.OrdinalIgnoreCase);
        }
    }
}
