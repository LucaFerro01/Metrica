using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Metrica.Contracts;
using Metrica.Messaging;
using Metrica.TestInfrastructure;

namespace Metrica.Activities.Tests;

/// <summary>
/// Opzioni dei consumatori <c>activities-activity-deleted</c> e <c>activities-activity-source-revoked</c> (REQ-020, REQ-021;
/// DEC-005, DEC-014): stessa forma di <c>Consumers:ActivityImported</c>, chiavi sconosciute rifiutate. Nessun container.
/// </summary>
[Trait("Category", "Consumer")]
[Trait("Category", "Persistence")]
public sealed class SourceEventConsumerSettingsTests
{
    public static IEnumerable<object[]> Consumers =>
    [
        ["Consumers:ActivityDeleted", "activities-activity-deleted", "ingestion.activity.deleted"],
        ["Consumers:ActivitySourceRevoked", "activities-activity-source-revoked", "ingestion.activity-source.revoked"],
    ];

    private static IConfiguration Config(string section, params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => $"{section}:{v.Key}", v => v.Value))
            .Build();

    private static ConsumerOptions Create(string section, IConfiguration configuration) => section switch
    {
        "Consumers:ActivityDeleted" => ActivityDeletedConsumer.CreateOptions(configuration),
        "Consumers:ActivitySourceRevoked" => ActivitySourceRevokedConsumer.CreateOptions(configuration),
        _ => throw new ArgumentOutOfRangeException(nameof(section)),
    };

    [Fact]
    public void TheNamesAndSubjects_AreTheFixedOnes()
    {
        Assert.Equal("activities-activity-deleted", ActivityDeletedConsumer.DurableName);
        Assert.Equal("Consumers:ActivityDeleted", ActivityDeletedConsumer.SectionName);
        Assert.Equal("activities-activity-source-revoked", ActivitySourceRevokedConsumer.DurableName);
        Assert.Equal("Consumers:ActivitySourceRevoked", ActivitySourceRevokedConsumer.SectionName);
    }

    [Theory]
    [MemberData(nameof(Consumers))]
    public void Defaults_AreTheSameAsTheImportConsumer(string section, string durable, string subject)
    {
        var options = Create(section, new ConfigurationBuilder().Build());
        var reference = ActivityImportedConsumer.CreateOptions(new ConfigurationBuilder().Build());

        Assert.Equal(durable, options.DurableName);
        Assert.Equal(subject, options.FilterSubject);
        Assert.Equal(EventNames.EventsStream, options.Stream);
        Assert.Equal(reference.MaxDeliver, options.MaxDeliver);
        Assert.Equal(reference.AckWait, options.AckWait);
        Assert.Equal(reference.Backoff, options.Backoff);
        Assert.Equal(1, options.MaxConcurrency);
    }

    [Theory]
    [MemberData(nameof(Consumers))]
    public void Overrides_AreApplied(string section, string durable, string subject)
    {
        var options = Create(section, Config(
            section, ("MaxDeliver", "2"), ("AckWaitSeconds", "7"), ("BackoffMilliseconds:0", "50"), ("BackoffMilliseconds:1", "150")));

        Assert.Equal(2, options.MaxDeliver);
        Assert.Equal(TimeSpan.FromSeconds(7), options.AckWait);
        Assert.Equal([TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(150)], options.Backoff);
        Assert.Equal(durable, options.DurableName);
        Assert.Equal(subject, options.FilterSubject);
    }

    [Theory]
    [MemberData(nameof(Consumers))]
    public void TheOtherConsumersSection_DoesNotLeakIn(string section, string durable, string subject)
    {
        _ = (durable, subject);
        var other = section == "Consumers:ActivityDeleted" ? "Consumers:ActivityImported" : "Consumers:ActivityDeleted";

        var options = Create(section, Config(other, ("MaxDeliver", "2")));

        Assert.Equal(5, options.MaxDeliver);
    }

    [Theory]
    [MemberData(nameof(Consumers))]
    public void InvalidValuesAndUnknownKeys_FailAtStartup_WithAMessageNamingTheKey(string section, string durable, string subject)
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
    public void ValidatedOptions_AreAcceptedByTheMessagingValidation(string section, string durable, string subject)
    {
        _ = (durable, subject);
        var services = new ServiceCollection();
        var options = Create(section, Config(
            section, ("MaxDeliver", "100"), ("AckWaitSeconds", "86400"), ("BackoffMilliseconds:0", "1"), ("BackoffMilliseconds:1", "3600000")));

        if (section == "Consumers:ActivityDeleted")
        {
            services.AddEventConsumer<ActivitiesDbContext, ActivityDeleted, ActivityDeletedHandler>(options);
        }
        else
        {
            services.AddEventConsumer<ActivitiesDbContext, ActivitySourceRevoked, ActivitySourceRevokedHandler>(options);
        }
    }
}

/// <summary>
/// I due consumatori nell'host reale, con NATS e database veri: durevoli creati con la configurazione attesa, override che
/// arrivano davvero, avvio rifiutato per un valore non valido, elaborazione di un messaggio, duplicato e DLQ.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Consumer")]
[Trait("Category", "Persistence")]
public sealed class SourceEventConsumersHostTests(NatsFixture nats, TimescaleFixture db)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static readonly string[] Durables = [ActivityDeletedConsumer.DurableName, ActivitySourceRevokedConsumer.DurableName];

    private static readonly string[] Subjects = [EventNames.ActivityDeletedSubject, EventNames.ActivitySourceRevokedSubject];

    /// <summary>Come <see cref="ImportScenario"/>: parte e finisce da durevoli cancellati e subject vuoti (i messaggi restano in <c>EVENTS</c>).</summary>
    private sealed class Scenario : IAsyncDisposable
    {
        private readonly ImportScenario _imports;

        private Scenario(ImportScenario imports) => _imports = imports;

        public INatsJSContext Js => _imports.Js;

        public static async Task<Scenario> CreateAsync(NatsFixture nats, TimescaleFixture db)
        {
            var scenario = new Scenario(await ImportScenario.CreateAsync(nats, db));
            await scenario.ResetAsync();
            return scenario;
        }

        public async Task PublishAsync<T>(string subject, EventEnvelope<T> envelope) =>
            (await Js.PublishAsync(
                subject,
                JsonSerializer.SerializeToUtf8Bytes(envelope, ContractJson.Options),
                NatsRawSerializer<byte[]>.Default)).EnsureSuccess();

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
                await _imports.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task WithoutOverrides_BothDurablesAreCreated_WithTheDocumentedConfiguration()
    {
        await using var s = await Scenario.CreateAsync(nats, db);
        await using var host = ActivitiesHost.Development(db, nats);
        _ = host.Services;

        foreach (var (durable, subject) in new[]
        {
            (ActivityDeletedConsumer.DurableName, "ingestion.activity.deleted"),
            (ActivitySourceRevokedConsumer.DurableName, "ingestion.activity-source.revoked"),
        })
        {
            ConsumerInfo? info = null;
            await Eventually.AssertAsync(async () => (info = await s.ConsumerInfoAsync(durable)) is not null, Timeout, $"durevole {durable} creato");

            Assert.Equal(subject, info!.Config.FilterSubject);
            Assert.Equal(TimeSpan.FromSeconds(60), info.Config.AckWait);
            Assert.Equal(1, info.Config.MaxAckPending);
            Assert.Equal(-1, info.Config.MaxDeliver);
        }
    }

    [Fact]
    public async Task UseSettingOverrides_ReachTheRightConsumer()
    {
        await using var s = await Scenario.CreateAsync(nats, db);
        await using var host = ActivitiesHost.Development(db, nats, startupSettings: new Dictionary<string, string?>
        {
            ["Consumers:ActivityDeleted:AckWaitSeconds"] = "7",
            ["Consumers:ActivitySourceRevoked:AckWaitSeconds"] = "9",
        });
        _ = host.Services;

        ConsumerInfo? deleted = null;
        ConsumerInfo? revoked = null;
        await Eventually.AssertAsync(
            async () => (deleted = await s.ConsumerInfoAsync(ActivityDeletedConsumer.DurableName)) is not null
                && (revoked = await s.ConsumerInfoAsync(ActivitySourceRevokedConsumer.DurableName)) is not null,
            Timeout,
            "durevoli creati");

        Assert.Equal(TimeSpan.FromSeconds(7), deleted!.Config.AckWait);
        Assert.Equal(TimeSpan.FromSeconds(9), revoked!.Config.AckWait);
    }

    [Theory]
    [InlineData("Consumers:ActivityDeleted:MaxDeliver", "0", "MaxDeliver")]
    [InlineData("Consumers:ActivityDeleted:Backoff", "50", "Backoff")]
    [InlineData("Consumers:ActivitySourceRevoked:AckWaitSeconds", "abc", "AckWaitSeconds")]
    [InlineData("Consumers:ActivitySourceRevoked:Typo", "1", "Typo")]
    public async Task InvalidSettings_MakeTheHostFailAtStartup_WithAClearMessage(string key, string value, string expected)
    {
        await using var host = ActivitiesHost.Development(db, nats, startupSettings: new Dictionary<string, string?> { [key] = value });

        var error = Assert.ThrowsAny<Exception>(() => host.Start());

        var messages = new List<string>();
        for (Exception? e = error; e is not null; e = e.InnerException)
        {
            messages.Add(e.Message);
        }

        var section = string.Join(':', key.Split(':').Take(2));
        Assert.Contains(messages, m => m.Contains(section, StringComparison.Ordinal) && m.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADeletedEvent_ThroughNats_RemovesTheActivityAndWritesTheTombstone_OnceEvenIfDelivered_Twice()
    {
        await using var s = await Scenario.CreateAsync(nats, db);
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        var t = SourceEvents.T0;
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", t.AddHours(1), points: 10, segments: SourceEvents.Segments(2)));
        await using var host = ActivitiesHost.Development(db, nats);
        _ = host.Services;

        var envelope = SourceEvents.Deleted(userId, "s-1", t.AddHours(2));
        await s.PublishAsync(EventNames.ActivityDeletedSubject, envelope);
        await s.PublishAsync(EventNames.ActivityDeletedSubject, envelope);   // stesso Id: l'inbox lo scarta

        await Eventually.AssertAsync(
            async () => await InboxCountAsync(ActivityDeletedConsumer.DurableName, envelope.Id) == 1
                && (await ActivitiesData.ActivitiesAsync(db, userId)).Count == 0,
            Timeout,
            "attivita' cancellata e messaggio registrato nell'inbox");
        Assert.Equal(t.AddHours(2).UtcDateTime, await SourceEventsData.TombstoneAsync(db, userId, "strava", "s-1"));
        Assert.Equal(0, await SourceEventsData.SegmentCountForUserAsync(db, userId));
        Assert.Equal(0, await s.DlqCountAsync(ActivityDeletedConsumer.DurableName));
    }

    [Fact]
    public async Task ARevokedEvent_ThroughNats_PurgesTheSourceAndWritesTheMarker()
    {
        await using var s = await Scenario.CreateAsync(nats, db);
        await using var rig = await SourceEventsRig.CreateAsync(db);
        var userId = Guid.NewGuid();
        var t = SourceEvents.T0;
        await rig.ImportAsync(SourceEvents.Imported(userId, "s-1", t.AddHours(1), points: 10));
        await rig.ImportAsync(SourceEvents.Imported(userId, "f-1", null, source: "file", points: 4));
        await using var host = ActivitiesHost.Development(db, nats);
        _ = host.Services;

        var envelope = SourceEvents.Revoked(userId, t.AddHours(2));
        await s.PublishAsync(EventNames.ActivitySourceRevokedSubject, envelope);

        await Eventually.AssertAsync(
            async () => await InboxCountAsync(ActivitySourceRevokedConsumer.DurableName, envelope.Id) == 1,
            Timeout,
            "messaggio registrato nell'inbox");
        var left = Assert.Single(await ActivitiesData.ActivitiesAsync(db, userId));
        Assert.Equal("file", left.Source);
        Assert.Equal(t.AddHours(2).UtcDateTime, await SourceEventsData.RevocationAsync(db, userId, "strava"));
        Assert.Equal(0, await s.DlqCountAsync(ActivitySourceRevokedConsumer.DurableName));
    }

    [Fact]
    public async Task AnInvalidEvent_GoesStraightToTheDlq_WithoutRetries()
    {
        await using var s = await Scenario.CreateAsync(nats, db);
        await using var host = ActivitiesHost.Development(db, nats);
        _ = host.Services;

        await s.PublishAsync(EventNames.ActivityDeletedSubject, SourceEvents.Deleted(Guid.Empty, "s-1", SourceEvents.T0));
        await s.PublishAsync(EventNames.ActivitySourceRevokedSubject, SourceEvents.Revoked(Guid.NewGuid(), SourceEvents.T0, source: new string('s', 33)));

        await Eventually.AssertAsync(
            async () => await s.DlqCountAsync(ActivityDeletedConsumer.DurableName) == 1
                && await s.DlqCountAsync(ActivitySourceRevokedConsumer.DurableName) == 1,
            Timeout,
            "eventi non validi in DLQ");
    }

    private async Task<long> InboxCountAsync(string consumer, Guid messageId)
    {
        await using var connection = new Npgsql.NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(
            "SELECT count(*) FROM activities.inbox WHERE consumer = @c AND message_id = @m", connection);
        command.Parameters.AddWithValue("c", consumer);
        command.Parameters.AddWithValue("m", messageId);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
