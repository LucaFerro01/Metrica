using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Npgsql;
using Metrica.Contracts;
using Metrica.Ingestion.Strava;
using Metrica.Messaging;
using Metrica.TestInfrastructure;

namespace Metrica.Ingestion.Tests;

/// <summary>Opzioni dei consumatori <c>ingestion-connection-linked</c> e <c>ingestion-connection-revoked</c> (T11, REQ-012): nessun container.</summary>
[Trait("Category", "Backfill")]
public sealed class ConnectionConsumerSettingsTests
{
    public static IEnumerable<object[]> Consumers =>
    [
        ["Consumers:ConnectionLinked", "ingestion-connection-linked", "identity.connection.linked"],
        ["Consumers:ConnectionRevoked", "ingestion-connection-revoked", "identity.connection.revoked"],
    ];

    private static IConfiguration Config(string section, params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => $"{section}:{v.Key}", v => v.Value)).Build();

    private static ConsumerOptions Create(string section, IConfiguration configuration) => section switch
    {
        "Consumers:ConnectionLinked" => ConnectionLinkedConsumer.CreateOptions(configuration),
        "Consumers:ConnectionRevoked" => ConnectionRevokedConsumer.CreateOptions(configuration),
        _ => throw new ArgumentOutOfRangeException(nameof(section)),
    };

    [Fact]
    public void TheNames_AreWithoutDots_AndTheFixedOnes()
    {
        Assert.Equal("ingestion-connection-linked", ConnectionLinkedConsumer.DurableName);
        Assert.Equal("Consumers:ConnectionLinked", ConnectionLinkedConsumer.SectionName);
        Assert.Equal("ingestion-connection-revoked", ConnectionRevokedConsumer.DurableName);
        Assert.Equal("Consumers:ConnectionRevoked", ConnectionRevokedConsumer.SectionName);
        Assert.DoesNotContain('.', ConnectionLinkedConsumer.DurableName);
        Assert.DoesNotContain('.', ConnectionRevokedConsumer.DurableName);
    }

    [Theory]
    [MemberData(nameof(Consumers))]
    public void Defaults_AreTheDocumentedOnes(string section, string durable, string subject)
    {
        var options = Create(section, new ConfigurationBuilder().Build());

        Assert.Equal(durable, options.DurableName);
        Assert.Equal(subject, options.FilterSubject);
        Assert.Equal(EventNames.EventsStream, options.Stream);
        Assert.Equal((5, TimeSpan.FromSeconds(60), 1), (options.MaxDeliver, options.AckWait, options.MaxConcurrency));
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)], options.Backoff);
    }

    [Theory]
    [MemberData(nameof(Consumers))]
    public void Overrides_AreApplied_AndTheOtherSectionDoesNotLeakIn(string section, string durable, string subject)
    {
        var options = Create(section, Config(section, ("MaxDeliver", "2"), ("AckWaitSeconds", "7"), ("BackoffMilliseconds:0", "50"), ("BackoffMilliseconds:1", "150")));
        var other = section == "Consumers:ConnectionLinked" ? "Consumers:ConnectionRevoked" : "Consumers:ConnectionLinked";

        Assert.Equal((2, TimeSpan.FromSeconds(7)), (options.MaxDeliver, options.AckWait));
        Assert.Equal([TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(150)], options.Backoff);
        Assert.Equal((durable, subject), (options.DurableName, options.FilterSubject));
        Assert.Equal(5, Create(section, Config(other, ("MaxDeliver", "2"))).MaxDeliver);
    }

    [Theory]
    [MemberData(nameof(Consumers))]
    public void InvalidValuesAndUnknownKeys_Fail_WithAMessageNamingTheKey(string section, string durable, string subject)
    {
        _ = (durable, subject);
        foreach (var (key, value) in new[]
        {
            ("MaxDeliver", "0"), ("MaxDeliver", "101"), ("MaxDeliver", "abc"), ("AckWaitSeconds", "0"), ("AckWaitSeconds", "86401"),
            ("BackoffMilliseconds:0", "0"), ("BackoffMilliseconds:0", "3600001"), ("BackoffMillis", "50"), ("DurableName", "altro"),
            ("MaxConcurrency", "4"), ("FilterSubject", "x.y"),
        })
        {
            var error = Assert.Throws<InvalidOperationException>(() => Create(section, Config(section, (key, value))));

            Assert.Contains(section, error.Message, StringComparison.Ordinal);
            Assert.Contains(key.Split(':')[0], error.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(Consumers))]
    public void ExtremeValidOptions_AreAcceptedByTheMessagingValidation(string section, string durable, string subject)
    {
        _ = (durable, subject);
        var options = Create(section, Config(section, ("MaxDeliver", "100"), ("AckWaitSeconds", "86400"), ("BackoffMilliseconds:0", "1"), ("BackoffMilliseconds:1", "3600000")));

        var services = new ServiceCollection();
        if (section == "Consumers:ConnectionLinked")
        {
            services.AddEventConsumer<IngestionDbContext, ConnectionLinked, ConnectionLinkedHandler>(options);
        }
        else
        {
            services.AddEventConsumer<IngestionDbContext, ConnectionRevoked, ConnectionRevokedHandler>(options);
        }
    }
}

/// <summary>
/// I consumatori nell'host reale con NATS e database veri (T11; REQ-011, REQ-020): durevoli creati solo con <c>Sync:Enabled=true</c>, elaborazione
/// dei messaggi, inbox (duplicati) e DLQ.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Backfill")]
public sealed class ConnectionConsumerHostTests(TimescaleFixture db, NatsFixture nats)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(40);

    private static readonly string[] Durables = [ConnectionLinkedConsumer.DurableName, ConnectionRevokedConsumer.DurableName];

    private static readonly string[] Subjects = [EventNames.ConnectionLinkedSubject, EventNames.ConnectionRevokedSubject];

    private static readonly Dictionary<string, string?> SyncOn = new() { ["Sync:Enabled"] = "true" };

    /// <summary>Connessione a NATS di prova: parte e finisce da durevoli cancellati e subject vuoti (i messaggi restano nello stream condiviso).</summary>
    private sealed class Bus : IAsyncDisposable
    {
        private readonly NatsConnection _connection;

        private Bus(NatsConnection connection)
        {
            _connection = connection;
            Js = new NatsJSContext(connection);
        }

        public INatsJSContext Js { get; }

        public static async Task<Bus> CreateAsync(NatsFixture nats)
        {
            var bus = new Bus(new NatsConnection(new NatsOpts { Url = nats.Url, MaxReconnectRetry = -1 }));
            await nats.EnsureRunningAsync();
            await new NatsStreamsInitializer(bus.Js, NullLogger<NatsStreamsInitializer>.Instance).EnsureStreamsAsync(CancellationToken.None);
            await bus.ResetAsync();
            return bus;
        }

        public Task PublishAsync<T>(string subject, EventEnvelope<T> envelope) =>
            PublishRawAsync(subject, JsonSerializer.SerializeToUtf8Bytes(envelope, ContractJson.Options));

        public async Task PublishRawAsync(string subject, byte[] payload) =>
            (await Js.PublishAsync(subject, payload, NatsRawSerializer<byte[]>.Default)).EnsureSuccess();

        public async Task<ConsumerInfo?> ConsumerInfoAsync(string durable)
        {
            try
            {
                return (await Js.GetConsumerAsync(EventNames.EventsStream, durable)).Info;
            }
            catch (NatsJSApiException)
            {
                return null;
            }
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

                await Js.PurgeStreamAsync(EventNames.DlqStream, new StreamPurgeRequest { Filter = $"dlq.{durable}" });
            }

            foreach (var subject in Subjects)
            {
                await Js.PurgeStreamAsync(EventNames.EventsStream, new StreamPurgeRequest { Filter = subject });
            }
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

    private async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? default! : (T)result;
    }

    private Task<string?> StatusAsync(Guid userId) =>
        ScalarAsync<string?>("SELECT status FROM ingestion.strava_sync_state WHERE user_id = @u", ("u", userId));

    /// <summary>
    /// Sincronizzazione avviata: <c>sync_id</c> valorizzato. Non si guarda lo stato <c>running</c>: con <c>Sync:Enabled=true</c> il worker dell'host
    /// puo' gia' aver eseguito la <c>backfill_page</c> (e portato lo stato altrove) prima che il test lo osservi.
    /// </summary>
    private async Task<bool> SyncStartedAsync(Guid userId) =>
        await ScalarAsync<Guid?>("SELECT sync_id FROM ingestion.strava_sync_state WHERE user_id = @u", ("u", userId)) is not null;

    private Task<long> InboxCountAsync(string consumer, Guid messageId) =>
        ScalarAsync<long>("SELECT count(*) FROM ingestion.inbox WHERE consumer = @c AND message_id = @m", ("c", consumer), ("m", messageId));

    private async Task<IngestionHost> StartHostAsync(Dictionary<string, string?>? extra = null, Dictionary<string, string?>? startup = null)
    {
        // Sicuro perche' tutti i test di questo progetto stanno nella stessa collezione `InfrastructureCollection` (esecuzione seriale sul database
        // condiviso; lo fa anche SyncStartupTests): il worker acceso non deve trovare lavori lasciati da altri test.
        await ScalarAsync<object?>("DELETE FROM ingestion.sync_jobs");
        var host = IngestionHost.Development(db, nats, extra, startupSettings: startup);
        _ = host.Services;
        return host;
    }

    [Fact]
    public async Task WithSyncOff_NoDurableIsCreated_AndNothingIsConsumed()
    {
        await using var bus = await Bus.CreateAsync(nats);
        await using var host = await StartHostAsync();
        var user = Guid.NewGuid();
        var linked = new EventEnvelope<ConnectionLinked>(Guid.NewGuid(), EventNames.ConnectionLinked, 1, ConnectionRigExtensions.T0, user, Guid.NewGuid(), new ConnectionLinked("strava"));
        await bus.PublishAsync(EventNames.ConnectionLinkedSubject, linked);

        await Task.Delay(TimeSpan.FromSeconds(2));   // a consumatori accesi bastano pochi decimi

        foreach (var durable in Durables)
        {
            Assert.Null(await bus.ConsumerInfoAsync(durable));
        }

        Assert.Null(await StatusAsync(user));
    }

    [Fact]
    public async Task WithSyncOn_BothDurablesAreCreated_WithTheDocumentedConfiguration()
    {
        await using var bus = await Bus.CreateAsync(nats);
        await using var host = await StartHostAsync(SyncOn);

        foreach (var (durable, subject) in new[]
        {
            (ConnectionLinkedConsumer.DurableName, EventNames.ConnectionLinkedSubject),
            (ConnectionRevokedConsumer.DurableName, EventNames.ConnectionRevokedSubject),
        })
        {
            ConsumerInfo? info = null;
            await Eventually.AssertAsync(async () => (info = await bus.ConsumerInfoAsync(durable)) is not null, Patience, $"durevole {durable} creato");

            Assert.Equal(subject, info!.Config.FilterSubject);
            Assert.Equal(TimeSpan.FromSeconds(60), info.Config.AckWait);
            Assert.Equal(1, info.Config.MaxAckPending);
            Assert.Equal(-1, info.Config.MaxDeliver);
        }
    }

    [Fact]
    public async Task UseSettingOverrides_ReachTheRightConsumer()
    {
        await using var bus = await Bus.CreateAsync(nats);
        await using var host = await StartHostAsync(
            SyncOn,
            new Dictionary<string, string?> { ["Consumers:ConnectionLinked:AckWaitSeconds"] = "7", ["Consumers:ConnectionRevoked:AckWaitSeconds"] = "9" });

        ConsumerInfo? linked = null;
        ConsumerInfo? revoked = null;
        await Eventually.AssertAsync(
            async () => (linked = await bus.ConsumerInfoAsync(ConnectionLinkedConsumer.DurableName)) is not null
                && (revoked = await bus.ConsumerInfoAsync(ConnectionRevokedConsumer.DurableName)) is not null,
            Patience,
            "durevoli creati");

        Assert.Equal(TimeSpan.FromSeconds(7), linked!.Config.AckWait);
        Assert.Equal(TimeSpan.FromSeconds(9), revoked!.Config.AckWait);
    }

    [Fact]
    public async Task LinkedThenRevoked_ThroughNats_StartsTheSyncThenRevokesIt_OnceEvenIfDelivered_Twice()
    {
        await using var bus = await Bus.CreateAsync(nats);
        await using var host = await StartHostAsync(SyncOn);
        var user = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        var linked = new EventEnvelope<ConnectionLinked>(Guid.NewGuid(), EventNames.ConnectionLinked, 1, at, user, Guid.NewGuid(), new ConnectionLinked("strava"));

        await bus.PublishAsync(EventNames.ConnectionLinkedSubject, linked);
        await bus.PublishAsync(EventNames.ConnectionLinkedSubject, linked);   // stesso Id: l'inbox lo scarta

        await Eventually.AssertAsync(
            async () => await SyncStartedAsync(user) && await InboxCountAsync(ConnectionLinkedConsumer.DurableName, linked.Id) == 1,
            Patience,
            "sincronizzazione avviata e messaggio registrato nell'inbox");
        Assert.Equal(1, await ScalarAsync<long>("SELECT count(*) FROM ingestion.sync_jobs WHERE user_id = @u AND kind = 'backfill_page'", ("u", user)));

        var revoked = new EventEnvelope<ConnectionRevoked>(Guid.NewGuid(), EventNames.ConnectionRevoked, 1, at.AddMinutes(1), user, Guid.NewGuid(), new ConnectionRevoked("strava"));
        await bus.PublishAsync(EventNames.ConnectionRevokedSubject, revoked);

        await Eventually.AssertAsync(
            async () => await StatusAsync(user) == StravaSyncStatus.Revoked && await InboxCountAsync(ConnectionRevokedConsumer.DurableName, revoked.Id) == 1,
            Patience,
            "sincronizzazione revocata");
        var purgeId = EnvelopeIds.ForRevocation(user, "strava", revoked.Id.ToString("D"));
        Assert.Equal(1, await ScalarAsync<long>("SELECT count(*) FROM ingestion.outbox WHERE id = @i AND type = 'ActivitySourceRevoked'", ("i", purgeId)));
        Assert.Equal(0, await ScalarAsync<long>("SELECT count(*) FROM ingestion.sync_jobs WHERE user_id = @u AND state IN ('queued', 'running')", ("u", user)));
        Assert.Equal(0, await bus.DlqCountAsync(ConnectionLinkedConsumer.DurableName));
        Assert.Equal(0, await bus.DlqCountAsync(ConnectionRevokedConsumer.DurableName));
    }

    [Fact]
    public async Task AMalformedOrInvalidMessage_GoesStraightToTheDlq_AndDoesNotBlockTheNext()
    {
        await using var bus = await Bus.CreateAsync(nats);
        await using var host = await StartHostAsync(SyncOn);
        var user = Guid.NewGuid();

        await bus.PublishRawAsync(EventNames.ConnectionLinkedSubject, "non e' json"u8.ToArray());
        await bus.PublishRawAsync(EventNames.ConnectionRevokedSubject, "{\"id\":"u8.ToArray());
        await bus.PublishAsync(
            EventNames.ConnectionLinkedSubject,
            new EventEnvelope<ConnectionLinked>(Guid.NewGuid(), EventNames.ConnectionLinked, 1, ConnectionRigExtensions.T0, Guid.Empty, Guid.NewGuid(), new ConnectionLinked("strava")));
        var good = new EventEnvelope<ConnectionLinked>(
            Guid.NewGuid(), EventNames.ConnectionLinked, 1, DateTimeOffset.UtcNow.AddMinutes(-5), user, Guid.NewGuid(), new ConnectionLinked("strava"));
        await bus.PublishAsync(EventNames.ConnectionLinkedSubject, good);

        await Eventually.AssertAsync(
            async () => await bus.DlqCountAsync(ConnectionLinkedConsumer.DurableName) == 2
                && await bus.DlqCountAsync(ConnectionRevokedConsumer.DurableName) == 1
                && await SyncStartedAsync(user),
            Patience,
            "messaggi non validi in DLQ e messaggio valido elaborato");
    }

    [Fact]
    public async Task AMessageOfAnotherProvider_IsConsumedAndIgnored()
    {
        await using var bus = await Bus.CreateAsync(nats);
        await using var host = await StartHostAsync(SyncOn);
        var user = Guid.NewGuid();
        var other = new EventEnvelope<ConnectionLinked>(Guid.NewGuid(), EventNames.ConnectionLinked, 1, DateTimeOffset.UtcNow.AddMinutes(-5), user, Guid.NewGuid(), new ConnectionLinked("garmin"));

        await bus.PublishAsync(EventNames.ConnectionLinkedSubject, other);

        await Eventually.AssertAsync(
            async () => await InboxCountAsync(ConnectionLinkedConsumer.DurableName, other.Id) == 1, Patience, "messaggio confermato");
        Assert.Null(await StatusAsync(user));
        Assert.Equal(0, await bus.DlqCountAsync(ConnectionLinkedConsumer.DurableName));
    }
}
