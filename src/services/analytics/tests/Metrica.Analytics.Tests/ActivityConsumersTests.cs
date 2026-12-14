using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Metrica.Analytics.Formulas;
using Metrica.Contracts;
using Metrica.Messaging;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.SnapshotEvents;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Opzioni dei tre consumatori durevoli di <c>analytics</c> (REQ-005; DEC-002, DEC-006): nomi e subject fissi, <c>AckWait</c>
/// predefinito 120 s, chiavi sconosciute rifiutate. Nessun container.
/// </summary>
[Trait("Category", "Consumers")]
public sealed class ActivityConsumerSettingsTests
{
    public static IEnumerable<object[]> Consumers =>
    [
        ["Consumers:ActivityStored", "analytics-activity-stored", "activities.activity.stored"],
        ["Consumers:ActivityUpdated", "analytics-activity-updated", "activities.activity.updated"],
        ["Consumers:ActivityRemoved", "analytics-activity-deleted", "activities.activity.deleted"],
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
        Assert.Equal("analytics-activity-stored", ActivityStoredConsumer.DurableName);
        Assert.Equal("analytics-activity-updated", ActivityUpdatedConsumer.DurableName);
        Assert.Equal("analytics-activity-deleted", ActivityRemovedConsumer.DurableName);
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
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)], options.Backoff);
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

    [Theory]
    [MemberData(nameof(Consumers))]
    public void AnotherConsumersSection_DoesNotLeakIn(string section, string durable, string subject)
    {
        _ = (durable, subject);
        var other = section == "Consumers:ActivityStored" ? "Consumers:ActivityUpdated" : "Consumers:ActivityStored";

        var options = Create(section, Config(other, ("AckWaitSeconds", "9")));

        Assert.Equal(TimeSpan.FromSeconds(120), options.AckWait);
    }
}

/// <summary>
/// I consumatori nell'host reale su NATS e database veri (REQ-005; AC-002): un messaggio pubblicato su <c>EVENTS</c> arriva alla tabella,
/// un duplicato e' confermato dall'inbox senza rieseguire, un evento non valido va in DLQ senza ritentativi.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Consumers")]
public sealed class ActivityConsumersHostTests(TimescaleFixture db, NatsFixture nats)
{
    private const string Source = "strava";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static readonly string[] Durables =
        [ActivityStoredConsumer.DurableName, ActivityUpdatedConsumer.DurableName, ActivityRemovedConsumer.DurableName];

    /// <summary>
    /// Isolamento: i durevoli sono sullo stesso NATS di ogni host avviato dai test. Si cancellano all'inizio e alla fine e si svuotano i
    /// subject di <c>activities</c> (i messaggi restano per sempre in <c>EVENTS</c>: un durevole ricreato rileggerebbe quelli di prima).
    /// </summary>
    private sealed class Scenario : IAsyncDisposable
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
            await Js.PurgeStreamAsync(EventNames.DlqStream, new StreamPurgeRequest { Filter = "dlq.analytics-activity-*" });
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

    private static readonly Dictionary<string, string?> FastRetries = new()
    {
        ["Consumers:ActivityStored:BackoffMilliseconds:0"] = "100",
        ["Consumers:ActivityUpdated:BackoffMilliseconds:0"] = "100",
        ["Consumers:ActivityRemoved:BackoffMilliseconds:0"] = "100",
    };

    private async Task<(AnalyticsHost Host, TestTokenIssuer Issuer, TestJwksServer Jwks)> StartAsync()
    {
        await MigratedDatabase.EnsureAsync(db);
        var issuer = new TestTokenIssuer();
        var jwks = await TestJwksServer.StartAsync(issuer);
        var host = AnalyticsHost.Development(db, nats, issuer, jwks, FastRetries);
        _ = host.Services;   // costruisce e avvia l'host, e quindi i consumatori
        return (host, issuer, jwks);
    }

    [Fact]
    public async Task StoredUpdatedAndRemoved_FlowFromNatsToTheDatabase_InOrderOfTheirInstants()
    {
        await using var scenario = await Scenario.CreateAsync(nats);
        var (host, issuer, jwks) = await StartAsync();
        await using var _1 = host;
        using var _2 = issuer;
        await using var _3 = jwks;
        var stats = host.Services.GetRequiredService<EventConsumerStats>();
        var userId = Guid.NewGuid();
        var externalId = $"ext-{Guid.NewGuid():N}";
        var activityId = Guid.NewGuid();

        var stored = Stored(userId, Snapshot(Source, externalId, activityId, distance: 1000), T0);
        await scenario.PublishAsync(EventNames.ActivityStoredSubject, Serialize(stored));
        await Eventually.AssertAsync(async () => await AnalyticsData.ActivityAsync(db, userId, Source, externalId) is not null, Timeout, "salvataggio applicato");
        Assert.True(await AnalyticsData.InboxContainsAsync(db, ActivityStoredConsumer.DurableName, stored.Id));

        var updated = Updated(userId, Snapshot(Source, externalId, activityId, distance: 2000), T0.AddSeconds(2));
        await scenario.PublishAsync(EventNames.ActivityUpdatedSubject, Serialize(updated));
        await Eventually.AssertAsync(
            async () => (await AnalyticsData.ActivityAsync(db, userId, Source, externalId))?.DistanceMeters == 2000, Timeout, "aggiornamento applicato");

        var removed = Removed(userId, Source, externalId, T0.AddSeconds(4), activityId);
        await scenario.PublishAsync(EventNames.ActivityRemovedSubject, Serialize(removed));
        await Eventually.AssertAsync(async () => await AnalyticsData.ActivityAsync(db, userId, Source, externalId) is null, Timeout, "cancellazione applicata");
        Assert.Equal(T0.AddSeconds(4).UtcDateTime, await AnalyticsData.TombstoneAsync(db, userId, Source, externalId));

        Assert.Equal(1, stats.For(ActivityStoredConsumer.DurableName).Processed);
        Assert.Equal(1, stats.For(ActivityUpdatedConsumer.DurableName).Processed);
        Assert.Equal(1, stats.For(ActivityRemovedConsumer.DurableName).Processed);
        Assert.Equal(0, stats.For(ActivityStoredConsumer.DurableName).DeadLettered);
    }

    [Fact]
    public async Task ADuplicateMessage_IsConfirmedByTheInbox_WithoutRunningTheHandlerAgain()
    {
        await using var scenario = await Scenario.CreateAsync(nats);
        var (host, issuer, jwks) = await StartAsync();
        await using var _1 = host;
        using var _2 = issuer;
        await using var _3 = jwks;
        var counters = host.Services.GetRequiredService<EventConsumerStats>().For(ActivityStoredConsumer.DurableName);
        var userId = Guid.NewGuid();
        var externalId = $"ext-{Guid.NewGuid():N}";
        var payload = Serialize(Stored(userId, Snapshot(Source, externalId), T0));

        await scenario.PublishAsync(EventNames.ActivityStoredSubject, payload);
        await scenario.PublishAsync(EventNames.ActivityStoredSubject, payload);   // stesso evento (stesso Id), senza deduplica dello stream

        await Eventually.AssertAsync(() => counters.Processed + counters.Duplicates >= 2, Timeout, "entrambi i messaggi confermati");
        Assert.Equal(1, counters.Processed);
        Assert.Equal(1, counters.Duplicates);
        Assert.Equal(1, await AnalyticsData.CountAsync(db, "activities", userId));
    }

    [Fact]
    public async Task AnInvalidEvent_GoesToTheDlqAtTheFirstAttempt_AndWritesNothing()
    {
        await using var scenario = await Scenario.CreateAsync(nats);
        var (host, issuer, jwks) = await StartAsync();
        await using var _1 = host;
        using var _2 = issuer;
        await using var _3 = jwks;
        var counters = host.Services.GetRequiredService<EventConsumerStats>().For(ActivityStoredConsumer.DurableName);
        var userId = Guid.NewGuid();
        var tombstones = await AnalyticsData.CountAsync(db, "activity_tombstones");

        // Fonte oltre i 32 caratteri della colonna: rifiutata dalla validazione, senza ritentativi.
        await scenario.PublishAsync(EventNames.ActivityStoredSubject, Serialize(Stored(userId, Snapshot(new string('s', 33), "x"), T0)));

        await Eventually.AssertAsync(() => counters.DeadLettered >= 1, Timeout, "evento sulla DLQ");
        Assert.Equal(1, await scenario.DlqCountAsync(ActivityStoredConsumer.DurableName));
        Assert.Equal(0, counters.Retried);
        Assert.Equal(0, counters.Processed);
        Assert.Equal(0, await AnalyticsData.CountAsync(db, "activities", userId));
        Assert.Equal(tombstones, await AnalyticsData.CountAsync(db, "activity_tombstones"));
    }

    [Fact]
    public async Task AStoredEvent_FromNats_ProducesTheMetricsInTheSameTransaction_WithTheDefaultAlgorithmVersion()
    {
        await using var scenario = await Scenario.CreateAsync(nats);
        var (host, issuer, jwks) = await StartAsync();
        await using var _1 = host;
        using var _2 = issuer;
        await using var _3 = jwks;
        var userId = Guid.NewGuid();
        await MetricsData.SetFullProfileAsync(db, userId);
        var externalId = $"ext-{Guid.NewGuid():N}";
        var data = Streams.Activity(externalId, Sport.Ride, Streams.Build(3601, power: _ => 200.0, heartRate: _ => 150.0), moving: 3600, source: Source);

        await scenario.PublishAsync(EventNames.ActivityStoredSubject, Serialize(Stored(userId, data, T0)));

        await Eventually.AssertAsync(async () => await MetricsData.MetricsAsync(db, userId, Source, externalId) is not null, Timeout, "metriche calcolate");
        var metrics = (await MetricsData.MetricsAsync(db, userId, Source, externalId))!;
        Assert.Equal(100, metrics.Tss!.Value, 6);   // un'ora a 200 W con FTP 200 W
        Assert.Equal(AlgorithmInfo.Version, metrics.AlgorithmVersion);
        Assert.IsType<AlgorithmVersionProvider>(host.Services.GetRequiredService<IAlgorithmVersionProvider>());
        Assert.Equal(5, (await MetricsData.BestEffortsAsync(db, userId, Source, externalId)).Count);
    }

    [Fact]
    public async Task TheAlgorithmVersionProvider_CanBeReplacedInTheHost()
    {
        await using var scenario = await Scenario.CreateAsync(nats);
        await MigratedDatabase.EnsureAsync(db);
        var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        using var _1 = issuer;
        await using var baseHost = AnalyticsHost.Development(db, nats, issuer, jwks, FastRetries);
        await using var host = baseHost.WithWebHostBuilder(
            builder => builder.ConfigureTestServices(services => services.AddSingleton<IAlgorithmVersionProvider>(new ReplacedVersion())));
        _ = host.Services;   // avvia solo l'host con il provider sostituito
        var userId = Guid.NewGuid();
        var externalId = $"ext-{Guid.NewGuid():N}";

        await scenario.PublishAsync(
            EventNames.ActivityStoredSubject, Serialize(Stored(userId, Streams.Activity(externalId, Sport.Ride, Streams.Build(100, power: _ => 200.0), source: Source), T0)));

        await Eventually.AssertAsync(async () => await MetricsData.MetricsAsync(db, userId, Source, externalId) is not null, Timeout, "metriche calcolate");
        Assert.Equal(ReplacedVersion.Value, (await MetricsData.MetricsAsync(db, userId, Source, externalId))!.AlgorithmVersion);
    }

    private sealed class ReplacedVersion : IAlgorithmVersionProvider
    {
        public const int Value = 42;

        public int Version => Value;
    }
}
