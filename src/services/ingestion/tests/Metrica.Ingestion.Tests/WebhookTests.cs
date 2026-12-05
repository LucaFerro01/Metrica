using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Metrica.Contracts;
using Metrica.Ingestion.Jobs;
using Metrica.Ingestion.Strava;
using Metrica.TestInfrastructure;

namespace Metrica.Ingestion.Tests;

/// <summary>Valori del webhook di prova e URL: ogni test ha i propri, cosi' le righe nel database condiviso non si confondono.</summary>
internal sealed record WebhookSetup(string Secret, string VerifyToken, long SubscriptionId, long Owner)
{
    public static WebhookSetup New() => new(
        "s" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N")[..8],
        "v-" + Guid.NewGuid().ToString("N"),
        Random.Shared.NextInt64(1_000, 1_000_000),
        Random.Shared.NextInt64(1_000_000_000, 4_000_000_000_000));

    public IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
    {
        ["Strava:Webhook:PathSecret"] = Secret,
        ["Strava:Webhook:VerifyToken"] = VerifyToken,
        ["Strava:Webhook:SubscriptionId"] = SubscriptionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    public string Path => "/webhooks/strava/" + Secret;

    public string Body(
        string objectType = "activity", long objectId = 1, string aspect = "create", long? owner = null, long? subscription = null, long eventTime = 1_800_000_000,
        string updates = "{}") =>
        $$"""{"object_type":"{{objectType}}","object_id":{{objectId}},"aspect_type":"{{aspect}}","owner_id":{{owner ?? Owner}},"subscription_id":{{subscription ?? SubscriptionId}},"event_time":{{eventTime}},"updates":{{updates}}}""";
}

/// <summary>Cattura di tutti i log (messaggio, stato, eccezione e SCOPI: lo scope di richiesta puo' portare <c>RequestPath</c>).</summary>
internal sealed class ScopedLogCapture : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

    public ConcurrentQueue<string> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public void Dispose()
    {
    }

    private sealed class Logger(ScopedLogCapture owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => owner._scopes.Push(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = new StringBuilder(category).Append(' ').Append(formatter(state, exception));
            if (state is IEnumerable<KeyValuePair<string, object?>> values)
            {
                foreach (var value in values)
                {
                    text.Append(' ').Append(value.Key).Append('=').Append(value.Value);
                }
            }

            owner._scopes.ForEachScope(
                (scope, builder) =>
                {
                    builder.Append(" [scope ").Append(scope);
                    if (scope is IEnumerable<KeyValuePair<string, object?>> pairs)
                    {
                        foreach (var pair in pairs)
                        {
                            builder.Append(' ').Append(pair.Key).Append('=').Append(pair.Value);
                        }
                    }

                    builder.Append(']');
                },
                text);
            if (exception is not null)
            {
                text.Append(' ').Append(exception);
            }

            owner.Entries.Enqueue(text.ToString());
        }
    }
}

/// <summary>
/// Endpoint pubblico del webhook di Strava (T12; REQ-006..008, REQ-026, REQ-027; DEC-003, DEC-012): verifica con segreto nel percorso e token,
/// 404 uniforme, forma e dimensione del corpo, id di sottoscrizione, deduplica, nessuna chiamata esterna, nessun segreto nei log.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Webhook")]
public sealed class WebhookEndpointTests(TimescaleFixture db, NatsFixture nats) : IAsyncLifetime
{
    private readonly List<long> _owners = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        // Le righe e i lavori di questi test non devono restare nel database condiviso (un host con la sincronizzazione accesa li prenderebbe).
        await using var connection = new NpgsqlConnection(db.ConnectionStringFor("ingestion"));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "DELETE FROM ingestion.sync_jobs WHERE kind = 'webhook_event'; DELETE FROM ingestion.webhook_events WHERE owner_id = ANY(@owners)", connection);
        command.Parameters.AddWithValue("owners", _owners.ToArray());
        await command.ExecuteNonQueryAsync();
    }

    private IngestionHost HostFor(WebhookSetup setup, IReadOnlyDictionary<string, string?>? extra = null)
    {
        _owners.Add(setup.Owner);
        var settings = new Dictionary<string, string?>(setup.Settings);
        foreach (var (key, value) in extra ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        return IngestionHost.Development(db, nats, settings);
    }

    private static async Task<List<WebhookEvent>> EventsAsync(IngestionHost host, long owner)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IngestionDbContext>().WebhookEvents.AsNoTracking().Where(e => e.OwnerId == owner).ToListAsync();
    }

    private static async Task<List<SyncJob>> JobsOfAsync(IngestionHost host, IEnumerable<WebhookEvent> events)
    {
        var ids = events.Select(e => e.Id.ToString()).ToList();
        await using var scope = host.Services.CreateAsyncScope();
        var jobs = await scope.ServiceProvider.GetRequiredService<IngestionDbContext>().SyncJobs.AsNoTracking().Where(j => j.Kind == "webhook_event").ToListAsync();
        return jobs.Where(j => ids.Any(id => j.Payload.Contains(id, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static string Challenge(WebhookSetup s, string value = "ch-123", string? secret = null, string? token = null, string mode = "subscribe") =>
        $"/webhooks/strava/{secret ?? s.Secret}?hub.mode={mode}&hub.challenge={value}&hub.verify_token={token ?? s.VerifyToken}";

    [Fact]
    public async Task Get_WithTheRightSecretTokenAndMode_EchoesTheChallenge()
    {
        var setup = WebhookSetup.New();
        using var host = HostFor(setup);
        var client = host.Start();

        var response = await client.GetAsync(Challenge(setup, "abc-XYZ_789"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("abc-XYZ_789", json.RootElement.GetProperty("hub.challenge").GetString());
        Assert.Single(json.RootElement.EnumerateObject());
    }

    [Fact]
    public async Task EveryRefusal_LooksTheSame_AndDoesNotRevealTheReason()
    {
        var setup = WebhookSetup.New();
        using var host = HostFor(setup);
        var client = host.Start();
        var wrongSecret = setup.Secret[..^1] + (setup.Secret[^1] == 'a' ? 'b' : 'a');

        var requests = new List<Func<Task<HttpResponseMessage>>>
        {
            () => client.GetAsync("/webhooks/strava/nope"),
            () => client.GetAsync(Challenge(setup, secret: wrongSecret)),
            () => client.GetAsync(Challenge(setup, secret: setup.Secret[..10])),
            () => client.GetAsync(Challenge(setup, secret: setup.Secret + "x")),
            () => client.GetAsync(Challenge(setup, token: "sbagliato")),
            () => client.GetAsync(Challenge(setup, token: setup.VerifyToken + "x")),
            () => client.GetAsync(Challenge(setup, mode: "unsubscribe")),
            () => client.GetAsync($"{setup.Path}?hub.mode=subscribe&hub.verify_token={setup.VerifyToken}"),
            () => client.GetAsync($"{setup.Path}?hub.mode=subscribe&hub.challenge=1"),
            () => client.GetAsync(setup.Path),
            () => client.GetAsync($"{setup.Path}/extra?hub.mode=subscribe&hub.challenge=1&hub.verify_token={setup.VerifyToken}"),
            () => client.PostAsync("/webhooks/strava/" + wrongSecret, Json(setup.Body())),
            () => client.PostAsync("/webhooks/strava/" + wrongSecret, Json("non json")),
            () => client.PostAsync("/webhooks/strava/", Json(setup.Body())),
        };

        var seen = new HashSet<string>();
        foreach (var send in requests)
        {
            using var response = await send();
            var body = await response.Content.ReadAsStringAsync();
            seen.Add($"{(int)response.StatusCode}|{body}|{response.Content.Headers.ContentType}|{response.Content.Headers.ContentLength}");
        }

        Assert.Equal(["404||" + "|0"], seen);
        Assert.Empty(await EventsAsync(host, setup.Owner));
    }

    [Fact]
    public async Task WithoutConfiguration_TheRoutesAnswer404_AndTheRestOfTheServiceWorks()
    {
        using var host = IngestionHost.Development(db, nats);
        var client = host.Start();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/webhooks/strava/qualunque?hub.mode=subscribe&hub.challenge=1&hub.verify_token=x")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/webhooks/strava/qualunque", Json("{}"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
    }

    [Fact]
    public async Task WithoutTheSubscriptionId_TheChallengeIsAnswered_ButEventsAreNotAccepted()
    {
        var setup = WebhookSetup.New();
        var partial = new Dictionary<string, string?>
        {
            ["Strava:Webhook:PathSecret"] = setup.Secret,
            ["Strava:Webhook:VerifyToken"] = setup.VerifyToken,
        };
        using var host = IngestionHost.Development(db, nats, partial);
        var client = host.Start();

        // Strava verifica l'indirizzo PRIMA di creare la sottoscrizione: l'id non esiste ancora.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Challenge(setup))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync(setup.Path, Json(setup.Body()))).StatusCode);
    }

    [Fact]
    public async Task Post_WithAValidEvent_Answers200_AndStoresItAndQueuesAHighPriorityJobWithoutAUser()
    {
        var setup = WebhookSetup.New();
        using var host = HostFor(setup);
        var client = host.Start();

        var response = await client.PostAsync(setup.Path, Json(setup.Body("activity", 4242, "update", eventTime: 1_800_000_123)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var row = Assert.Single(await EventsAsync(host, setup.Owner));
        Assert.Equal(("activity", 4242L, "update", 1_800_000_123L), (row.ObjectType, row.ObjectId, row.AspectType, row.EventTime));
        Assert.Equal("activity:4242:update:1800000123", row.DedupKey);
        Assert.Null(row.ProcessedAt);
        var job = Assert.Single(await JobsOfAsync(host, [row]));
        Assert.Equal(("webhook_event", SyncJobPriority.High, SyncJobStates.Queued), (job.Kind, job.Priority, job.State));
        Assert.Null(job.UserId);
        Assert.Null(job.SyncId);
        Assert.DoesNotContain(setup.Secret, job.Payload);
    }

    [Fact]
    public async Task Post_AnAthleteUpdate_KeepsOnlyTheIdentifiers_NotTheOtherUpdateFields()
    {
        var setup = WebhookSetup.New();
        using var host = HostFor(setup);
        var client = host.Start();

        var response = await client.PostAsync(
            setup.Path,
            Json(setup.Body("athlete", setup.Owner, "update", updates: """{"authorized":"false","title":"TITOLO-PRIVATO"}""")));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var row = Assert.Single(await EventsAsync(host, setup.Owner));
        var job = Assert.Single(await JobsOfAsync(host, [row]));
        Assert.DoesNotContain("TITOLO-PRIVATO", job.Payload, StringComparison.Ordinal);
        Assert.DoesNotContain("TITOLO-PRIVATO", row.DedupKey, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Post_TheSameEventTwice_Answers200_WithOneRowAndOneJob()
    {
        var setup = WebhookSetup.New();
        using var host = HostFor(setup);
        var client = host.Start();

        var first = await client.PostAsync(setup.Path, Json(setup.Body(objectId: 77)));
        var second = await client.PostAsync(setup.Path, Json(setup.Body(objectId: 77)));
        var other = await client.PostAsync(setup.Path, Json(setup.Body(objectId: 77, eventTime: 1_800_000_001)));

        Assert.All([first, second, other], r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var rows = await EventsAsync(host, setup.Owner);
        Assert.Equal(2, rows.Count);
        Assert.Equal(2, (await JobsOfAsync(host, rows)).Count);
    }

    [Fact]
    public async Task Post_ManyConcurrentCopies_ProduceOneRowAndOneJob_AndAlwaysAnswer200()
    {
        var setup = WebhookSetup.New();
        using var host = HostFor(setup);
        var client = host.Start();

        var responses = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => client.PostAsync(setup.Path, Json(setup.Body(objectId: 91)))));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var rows = await EventsAsync(host, setup.Owner);
        Assert.Single(rows);
        Assert.Single(await JobsOfAsync(host, rows));
    }

    [Fact]
    public async Task Post_WithAWrongSubscriptionId_IsRejectedWithoutEffects()
    {
        var setup = WebhookSetup.New();
        using var host = HostFor(setup);
        var client = host.Start();

        var response = await client.PostAsync(setup.Path, Json(setup.Body(subscription: setup.SubscriptionId + 1)));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(await EventsAsync(host, setup.Owner));
    }

    [Theory]
    [InlineData("")]
    [InlineData("non json")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("\"testo\"")]
    [InlineData("{}")]
    [InlineData("""{"object_type":"activity"}""")]
    public async Task Post_WithABodyThatIsNotAnEvent_IsRejectedWithoutEffects(string body)
    {
        var setup = WebhookSetup.New();
        using var host = HostFor(setup);
        var client = host.Start();

        var response = await client.PostAsync(setup.Path, Json(body));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(await EventsAsync(host, setup.Owner));
    }

    [Theory]
    [InlineData("object_type", "\"foto\"")]
    [InlineData("object_type", "7")]
    [InlineData("aspect_type", "\"remove\"")]
    [InlineData("aspect_type", "null")]
    [InlineData("object_id", "0")]
    [InlineData("object_id", "-5")]
    [InlineData("object_id", "1.5")]
    [InlineData("object_id", "\"12\"")]
    [InlineData("object_id", "99999999999999999999")]
    [InlineData("owner_id", "0")]
    [InlineData("owner_id", "\"abc\"")]
    [InlineData("subscription_id", "\"1\"")]
    [InlineData("subscription_id", "null")]
    [InlineData("event_time", "0")]
    [InlineData("event_time", "-1")]
    [InlineData("event_time", "\"oggi\"")]
    [InlineData("updates", "\"authorized=false\"")]
    [InlineData("updates", "[1]")]
    public async Task Post_WithAnInvalidField_IsRejectedWithoutEffects(string field, string replacement)
    {
        var setup = WebhookSetup.New();
        using var host = HostFor(setup);
        var client = host.Start();
        var node = System.Text.Json.Nodes.JsonNode.Parse(setup.Body())!.AsObject();
        node[field] = System.Text.Json.Nodes.JsonNode.Parse(replacement);

        var response = await client.PostAsync(setup.Path, Json(node.ToJsonString()));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(await EventsAsync(host, setup.Owner));
    }

    [Fact]
    public async Task Post_IgnoresUnknownFields_AndAcceptsAMissingUpdates()
    {
        var setup = WebhookSetup.New();
        using var host = HostFor(setup);
        var client = host.Start();
        var node = System.Text.Json.Nodes.JsonNode.Parse(setup.Body())!.AsObject();
        node.Remove("updates");
        node["altro"] = "x";

        var response = await client.PostAsync(setup.Path, Json(node.ToJsonString()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(await EventsAsync(host, setup.Owner));
    }

    [Fact]
    public async Task Post_WithABodyOverTheLimit_Answers413_WithoutEffects_AlsoWithoutContentLength()
    {
        var setup = WebhookSetup.New();
        using var host = HostFor(setup);
        var client = host.Start();
        var big = setup.Body(updates: "{\"title\":\"" + new string('x', 70 * 1024) + "\"}");

        var declared = await client.PostAsync(setup.Path, Json(big));

        using var chunked = new HttpRequestMessage(HttpMethod.Post, setup.Path) { Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(big))) };
        chunked.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        chunked.Headers.TransferEncodingChunked = true;
        var streamed = await client.SendAsync(chunked);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, declared.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, streamed.StatusCode);
        Assert.Empty(await EventsAsync(host, setup.Owner));
    }

    [Fact]
    public async Task Post_NeverCallsIdentity_AndAnswersWithinTwoSeconds_EvenWithIdentityUnreachable()
    {
        var setup = WebhookSetup.New();
        await using var identity = await TestIdentityServer.StartAsync();
        var settings = new Dictionary<string, string?>(IdentityRig.SettingsFor(identity));
        await identity.StopAsync();
        using var host = HostFor(setup, settings);
        var client = host.Start();

        var clock = Stopwatch.StartNew();
        var response = await client.PostAsync(setup.Path, Json(setup.Body(objectId: 5)));
        clock.Stop();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"Risposta in {clock.Elapsed.TotalMilliseconds:0} ms.");
        Assert.Equal(0, identity.InternalRequestCount);
        Assert.Equal(0, identity.TokenRequestCount);
    }

    [Fact]
    public async Task Post_WithAWrongSecretAndAHugeBody_Answers404_NotTheBodyLimit()
    {
        var setup = WebhookSetup.New();
        using var host = HostFor(setup);
        var client = host.Start();
        var huge = setup.Body(updates: "{\"title\":\"" + new string('x', 100 * 1024) + "\"}");

        var response = await client.PostAsync("/webhooks/strava/" + new string('z', 40), Json(huge));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(await EventsAsync(host, setup.Owner));
    }

    [Fact]
    public async Task Post_WithJsonDeeperThanTheLimit_IsRejectedWithoutEffects()
    {
        var setup = WebhookSetup.New();
        using var host = HostFor(setup);
        var client = host.Start();
        var deep = setup.Body(updates: string.Concat(Enumerable.Repeat("{\"a\":", 12)) + "1" + new string('}', 12));

        var response = await client.PostAsync(setup.Path, Json(deep));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(await EventsAsync(host, setup.Owner));
    }

    [Fact]
    public async Task Post_WithDuplicateJsonKeys_NeverFailsWithAServerError_AndStoresAtMostOneEvent()
    {
        var setup = WebhookSetup.New();
        using var host = HostFor(setup);
        var client = host.Start();
        var body = $$"""{"object_type":"activity","object_id":1,"object_id":2,"aspect_type":"create","owner_id":{{setup.Owner}},"owner_id":{{setup.Owner}},"subscription_id":{{setup.SubscriptionId}},"event_time":1800000000}""";

        var response = await client.PostAsync(setup.Path, Json(body));

        Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.BadRequest, $"Stato {(int)response.StatusCode}.");
        Assert.True((await EventsAsync(host, setup.Owner)).Count <= 1);
    }

    [Theory]
    [InlineData("\"false\"", true)]
    [InlineData("\"FALSE\"", true)]
    [InlineData("false", true)]
    [InlineData("\"true\"", false)]
    [InlineData("true", false)]
    [InlineData("\"no\"", false)]
    public async Task Post_AuthorizedFalse_AsStringOrBoolean_FlagsTheRevocation_AnythingElseDoesNot(string authorized, bool expected)
    {
        var setup = WebhookSetup.New();
        using var host = HostFor(setup);
        var client = host.Start();

        var response = await client.PostAsync(setup.Path, Json(setup.Body("athlete", setup.Owner, "update", updates: "{\"authorized\":" + authorized + "}")));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var row = Assert.Single(await EventsAsync(host, setup.Owner));
        var job = Assert.Single(await JobsOfAsync(host, [row]));
        using var payload = JsonDocument.Parse(job.Payload);
        Assert.Equal(expected, payload.RootElement.GetProperty("deauthorized").GetBoolean());
    }

    [Fact]
    public async Task Post_AnAthleteEventWhoseObjectIsNotTheOwner_IsRejectedWithoutEffects()
    {
        var setup = WebhookSetup.New();
        using var host = HostFor(setup);
        var client = host.Start();

        var response = await client.PostAsync(setup.Path, Json(setup.Body("athlete", setup.Owner + 1, "update")));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(await EventsAsync(host, setup.Owner));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoAthleteUpdatesInTheSameSecond_AreBothAccepted_InEitherOrder(bool revocationFirst)
    {
        var setup = WebhookSetup.New();
        using var host = HostFor(setup);
        var client = host.Start();
        var plain = setup.Body("athlete", setup.Owner, "update", updates: "{\"title\":\"x\"}");
        var revocation = setup.Body("athlete", setup.Owner, "update", updates: "{\"authorized\":\"false\"}");

        foreach (var body in revocationFirst ? new[] { revocation, plain } : new[] { plain, revocation })
        {
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(setup.Path, Json(body))).StatusCode);
        }

        var rows = await EventsAsync(host, setup.Owner);
        Assert.Equal(2, rows.Count);
        var jobs = await JobsOfAsync(host, rows);
        Assert.Equal(2, jobs.Count);
        Assert.Single(jobs, j => j.Payload.Contains("\"deauthorized\":true", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    [InlineData("PATCH")]
    public async Task OtherMethods_Answer405_WithoutEffects(string method)
    {
        var setup = WebhookSetup.New();
        using var host = HostFor(setup);
        var client = host.Start();

        using var request = new HttpRequestMessage(new HttpMethod(method), setup.Path) { Content = Json(setup.Body()) };
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Empty(await EventsAsync(host, setup.Owner));
    }

    [Fact]
    public async Task NoLogLine_AtTraceLevel_ContainsTheSecretTheVerifyTokenOrTheBody()
    {
        var setup = WebhookSetup.New();
        var logs = new ScopedLogCapture();
        using var inner = HostFor(setup, new Dictionary<string, string?> { ["Logging:LogLevel:Default"] = "Trace" });
        using var host = inner.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddLogging(logging =>
        {
            logging.AddProvider(logs);
            logging.SetMinimumLevel(LogLevel.Trace);
        })));
        var client = host.CreateClient();
        const string Marker = "TITOLO-PRIVATO-9f3a";

        await client.GetAsync(Challenge(setup));
        await client.GetAsync(Challenge(setup, token: "token-sbagliato-77"));
        await client.GetAsync("/webhooks/strava/segreto-sbagliato-55?hub.verify_token=" + setup.VerifyToken);
        await client.PostAsync(setup.Path, Json(setup.Body(updates: "{\"title\":\"" + Marker + "\"}")));
        await client.PostAsync(setup.Path, Json(setup.Body(updates: "{\"title\":\"" + Marker + "\"}")));
        await client.PostAsync(setup.Path, Json("{\"x\":\"" + Marker + "\""));
        await client.PostAsync(setup.Path, Json(setup.Body(subscription: setup.SubscriptionId + 1, updates: "{\"title\":\"" + Marker + "\"}")));
        await client.PostAsync(setup.Path + "/altro", Json(setup.Body()));
        await client.PostAsync("/webhooks/strava/segreto-sbagliato-55", Json(setup.Body()));

        Assert.NotEmpty(logs.Entries);
        foreach (var forbidden in new[] { setup.Secret, setup.VerifyToken, Marker, "segreto-sbagliato-55", "token-sbagliato-77" })
        {
            Assert.DoesNotContain(logs.Entries, line => line.Contains(forbidden, StringComparison.Ordinal));
        }
    }
}

/// <summary>Opzioni <c>Strava:Webhook:*</c> (T12; REQ-027, DEC-012): chiavi, lunghezze, caratteri e regole fuori da Development.</summary>
[Trait("Category", "Webhook")]
public sealed class WebhookOptionsTests
{
    private const string Strong = "Abcdefghijklmnopqrstuvwxyz0123456789-_.~ABCD";

    private static StravaOptions Resolve(string environment, params (string Key, string Value)[] settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value)).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new TestHostEnvironment(environment));
        services.AddSyncJobs();
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<StravaOptions>>().Value;
    }

    private static string Failure(string environment, params (string Key, string Value)[] settings)
    {
        var error = Assert.Throws<OptionsValidationException>(() => Resolve(environment, settings));
        return string.Join(" | ", error.Failures);
    }

    private static (string, string)[] All(string secret = Strong, string token = "token-di-verifica", string subscription = "321") =>
        [("Strava:Webhook:PathSecret", secret), ("Strava:Webhook:VerifyToken", token), ("Strava:Webhook:SubscriptionId", subscription)];

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public void WithoutValues_TheWebhookIsOffAndTheStartupSucceeds(string environment)
    {
        var options = Resolve(environment);

        Assert.False(options.Webhook.IsActive);
        Assert.False(options.Webhook.AnyValue);
    }

    [Fact]
    public void Production_WithAllValidValues_ActivatesTheWebhook()
    {
        var options = Resolve("Production", All());

        Assert.True(options.Webhook.IsActive);
        Assert.Equal(321, options.Webhook.ParsedSubscriptionId);
    }

    [Theory]
    [InlineData("Strava:Webhook:PathSecret", "VerifyToken", "VerifyToken")]
    [InlineData("Strava:Webhook:VerifyToken", "PathSecret", "PathSecret")]
    [InlineData("Strava:Webhook:SubscriptionId", "PathSecret", "VerifyToken")]
    public void Production_WithOnlyOneValue_FailsNamingTheMissingKeys(string present, string missingA, string missingB)
    {
        var value = present.EndsWith("PathSecret", StringComparison.Ordinal) ? Strong : present.EndsWith("SubscriptionId", StringComparison.Ordinal) ? "5" : "token-di-verifica";

        var message = Failure("Production", (present, value));

        Assert.Contains(missingA, message, StringComparison.Ordinal);
        Assert.Contains(missingB, message, StringComparison.Ordinal);
        Assert.DoesNotContain(value, message, StringComparison.Ordinal);
    }

    [Fact]
    public void Development_WithAPartialConfiguration_StartsWithTheWebhookOff()
    {
        var options = Resolve("Development", ("Strava:Webhook:PathSecret", Strong));

        Assert.False(options.Webhook.IsActive);
        Assert.True(options.Webhook.AnyValue);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public void ASecretUnderThirtyTwoCharacters_IsRejected_InEveryEnvironment(string environment)
    {
        var shortSecret = new string('a', 31);

        var message = Failure(environment, All(secret: shortSecret));

        Assert.Contains("Strava:Webhook:PathSecret", message, StringComparison.Ordinal);
        Assert.DoesNotContain(shortSecret, message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public void ASecretWithCharactersThatAreNotSafeInAPath_IsRejected(string environment)
    {
        foreach (var bad in new[] { Strong + "/", Strong + "?", Strong + " ", Strong + "%2F", Strong + "#", Strong + "è" })
        {
            var message = Failure(environment, All(secret: bad));

            Assert.Contains("Strava:Webhook:PathSecret", message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Production_RejectsDevOnlyValues_ButDevelopmentAcceptsThem()
    {
        var devSecret = "dev_only_" + new string('a', 30);

        Assert.Contains("Strava:Webhook:PathSecret", Failure("Production", All(secret: devSecret)), StringComparison.Ordinal);
        Assert.Contains("Strava:Webhook:VerifyToken", Failure("Production", All(token: "dev_only_verify")), StringComparison.Ordinal);
        Assert.True(Resolve("Development", All(secret: devSecret, token: "dev_only_verify")).Webhook.IsActive);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("1.5")]
    [InlineData("99999999999999999999")]
    public void AnInvalidSubscriptionId_IsRejected_NamingTheKeyButNotTheValue(string value)
    {
        var message = Failure("Development", All(subscription: value));

        Assert.Contains("Strava:Webhook:SubscriptionId", message, StringComparison.Ordinal);
        Assert.DoesNotContain(value, message.Replace("Strava:Webhook:SubscriptionId", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public void TheOptionsNeverPrintTheirSecrets()
    {
        var options = Resolve("Production", All());

        Assert.DoesNotContain(Strong, options.Webhook.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void NoAppSettingsFile_ContainsAWebhookValueThatIsNotDevOnly()
    {
        foreach (var file in ServicePaths.AppSettingsFiles())
        {
            var name = Path.GetFileName(file);
            var settings = AppSettings.Read(name);
            if (!settings.TryGet(out var webhook, "Strava", "Webhook"))
            {
                continue;
            }

            Assert.True(name.Contains("Development", StringComparison.Ordinal), $"{name}: Strava:Webhook sta solo in user-secrets, nell'ambiente o in Development.");
            Assert.All(AppSettings.Strings(webhook), value => Assert.StartsWith("dev_only_", value, StringComparison.Ordinal));
        }
    }
}

/// <summary>
/// Lavoro <c>webhook_event</c> (T12; REQ-005, REQ-009, REQ-020; DEC-004, DEC-019): smistamento di un evento ricevuto in <c>activity_fetch</c>,
/// <c>activity_delete</c> o revoca, scarto degli atleti non collegati, tentativi con backoff senza perdere l'evento.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Webhook")]
public sealed class WebhookJobTests(TimescaleFixture db)
{
    private static long NextEventTime() => Random.Shared.NextInt64(1_700_000_000, 1_900_000_000);

    private static async Task<ImportRig> RigAsync(TimescaleFixture db) =>
        await BackfillRigExtensions.CreateBackfillRigAsync(db, extra: services => services.AddStravaWebhook());

    private static async Task<ImportRig> RigWithConnectionsAsync(TimescaleFixture db, FlakyDeauthorize? flaky = null) =>
        await BackfillRigExtensions.CreateBackfillRigAsync(
            db,
            extra: services =>
            {
                services.AddStravaWebhook();
                services.AddStravaConnectionEvents(new ConfigurationBuilder().Build());
                if (flaky is not null)
                {
                    services.AddSingleton(flaky);
                    var real = services.Single(d => d.ServiceType == typeof(IIdentityTokenClient)).ImplementationType!;   // il tipo e' interno: lo si istanzia per riflessione
                    services.RemoveAll<IIdentityTokenClient>();
                    services.AddSingleton<IIdentityTokenClient>(sp =>
                        new FlakyIdentityClient((IIdentityTokenClient)ActivatorUtilities.CreateInstance(sp, real), flaky));
                }
            });

    private static WebhookNotification Activity(ImportRig rig, long activityId, string aspect, long? owner = null) =>
        new("activity", activityId, aspect, owner ?? rig.Athlete.AthleteId, NextEventTime(), false);

    private static async Task<bool> ReceiveAsync(ImportRig rig, WebhookNotification notification)
    {
        await using var scope = rig.Harness.NewScope();
        return await scope.ServiceProvider.GetRequiredService<WebhookIntake>().AcceptAsync(notification);
    }

    private static async Task<WebhookEvent> EventAsync(ImportRig rig, WebhookNotification notification)
    {
        await using var scope = rig.Harness.NewScope();
        return await scope.ServiceProvider.GetRequiredService<IngestionDbContext>().WebhookEvents.AsNoTracking()
            .SingleAsync(e => e.DedupKey == WebhookIntake.DedupKeyOf(notification) && e.OwnerId == notification.OwnerId);
    }

    private static async Task<List<SyncJob>> JobsAsync(ImportRig rig, string kind) =>
        (await rig.Harness.AllJobsAsync()).Where(j => j.Kind == kind).ToList();

    private static StravaActivityScript NewActivity() => TestStravaServer.NewActivity(StravaJson.Start, 5, 2, true);

    [Fact]
    public async Task ACreateEvent_QueuesAHighPriorityFetchWithoutSyncId_ThatImportsTheActivity()
    {
        await using var rig = await RigAsync(db);
        var activity = NewActivity();
        rig.Strava.SetActivities([activity]);
        var notification = Activity(rig, activity.Id, "create");
        Assert.True(await ReceiveAsync(rig, notification));

        Assert.True(await rig.Worker.RunOnceAsync());   // webhook_event

        var fetch = Assert.Single(await rig.UserJobsAsync());
        Assert.Equal(("activity_fetch", SyncJobPriority.High, SyncJobStates.Queued), (fetch.Kind, fetch.Priority, fetch.State));
        Assert.Equal($"activity:{activity.Id}", fetch.DedupKey);
        Assert.Null(fetch.SyncId);
        Assert.Equal(rig.Now, (await EventAsync(rig, notification)).ProcessedAt);
        Assert.Equal(SyncJobStates.Succeeded, Assert.Single(await JobsAsync(rig, "webhook_event")).State);

        Assert.True(await rig.Worker.RunOnceAsync());   // activity_fetch
        var imported = Assert.Single(await rig.ImportsAsync());
        Assert.Equal(activity.Id.ToString(), imported.Data.ExternalId);
    }

    [Fact]
    public async Task TwoUpdateEventsOfTheSameActivity_LeaveASingleQueuedFetch()
    {
        await using var rig = await RigAsync(db);
        var activity = NewActivity();
        Assert.True(await ReceiveAsync(rig, Activity(rig, activity.Id, "update")));
        rig.Harness.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await ReceiveAsync(rig, Activity(rig, activity.Id, "update")));
        rig.Harness.Clock.Advance(TimeSpan.FromSeconds(1));   // il fetch accodato dal primo lavoro passa dopo il secondo evento

        Assert.True(await rig.Worker.RunOnceAsync());
        Assert.True(await rig.Worker.RunOnceAsync());

        Assert.Single(await rig.UserJobsAsync(), j => j.Kind == "activity_fetch" && j.State == SyncJobStates.Queued);
        Assert.All(await JobsAsync(rig, "webhook_event"), j => Assert.Equal(SyncJobStates.Succeeded, j.State));
    }

    [Fact]
    public async Task ADeleteEvent_QueuesADeleteWithTheInstantFixedInThePayload_ThatPublishesActivityDeleted()
    {
        await using var rig = await RigAsync(db);
        var notification = Activity(rig, 987_654, "delete");
        Assert.True(await ReceiveAsync(rig, notification));
        var queuedAt = rig.Now;

        Assert.True(await rig.Worker.RunOnceAsync());
        rig.Harness.Clock.Advance(TimeSpan.FromMinutes(5));   // il lavoro di cancellazione gira dopo: l'istante e' quello fissato alla creazione

        var job = Assert.Single(await rig.UserJobsAsync());
        Assert.Equal(("activity_delete", SyncJobPriority.High), (job.Kind, job.Priority));
        Assert.Equal("activity-delete:987654", job.DedupKey);
        Assert.Null(job.SyncId);
        using (var payload = JsonDocument.Parse(job.Payload))
        {
            Assert.Equal(queuedAt, payload.RootElement.GetProperty("occurredAt").GetDateTimeOffset());
        }

        Assert.True(await rig.Worker.RunOnceAsync());
        var deleted = Assert.Single(await rig.PublishedAsync<ActivityDeleted>(EventNames.ActivityDeleted));
        Assert.Equal(queuedAt, deleted.OccurredAt);
        Assert.Equal("987654", deleted.Data.ExternalId);
    }

    [Fact]
    public async Task AnEventOfAnAthleteNobodyLinked_IsDiscardedMarkedProcessed_WithNoJobs()
    {
        await using var rig = await RigAsync(db);
        var stranger = Random.Shared.NextInt64(2_000_000_000, 3_000_000_000);
        var notification = Activity(rig, 555, "create", owner: stranger);
        Assert.True(await ReceiveAsync(rig, notification));

        Assert.True(await rig.Worker.RunOnceAsync());

        Assert.Equal(rig.Now, (await EventAsync(rig, notification)).ProcessedAt);
        Assert.DoesNotContain(await rig.Harness.AllJobsAsync(), j => j.Kind != "webhook_event");
        Assert.Contains(rig.Identity.InternalRequests, r => r.Path.EndsWith($"/athletes/{stranger}", StringComparison.Ordinal));
        Assert.Empty(rig.Identity.DeauthorizedAthletes);
    }

    [Fact]
    public async Task AnAthleteEventWithAuthorizedFalse_RevokesTheSyncAndMarksTheConnectionDeauthorized()
    {
        await using var rig = await RigAsync(db);
        var notification = new WebhookNotification("athlete", rig.Athlete.AthleteId, "update", rig.Athlete.AthleteId, NextEventTime(), Deauthorized: true);
        Assert.True(await ReceiveAsync(rig, notification));
        var row = await EventAsync(rig, notification);

        Assert.True(await rig.Worker.RunOnceAsync());

        var revoked = Assert.Single(await rig.RevocationsAsync());
        Assert.Equal(EnvelopeIds.ForRevocation(rig.UserId, "strava", row.Id.ToString()), revoked.Id);
        Assert.Equal(StravaSyncStatus.Revoked, (await rig.SyncStateAsync())!.Status);
        Assert.Equal(new[] { rig.Athlete.AthleteId }, rig.Identity.DeauthorizedAthletes);
        Assert.Equal(rig.Now, (await EventAsync(rig, notification)).ProcessedAt);
    }

    [Fact]
    public async Task ARevocationEvent_CancelsTheQueuedJobsOfTheUser()
    {
        await using var rig = await RigAsync(db);
        await rig.EnqueueFetchAsync(111, syncId: null);
        var notification = new WebhookNotification("athlete", rig.Athlete.AthleteId, "update", rig.Athlete.AthleteId, NextEventTime(), true);
        Assert.True(await ReceiveAsync(rig, notification));

        // Il lavoro webhook (priorita' alta) passa prima del fetch a priorita' bassa.
        Assert.True(await rig.Worker.RunOnceAsync());

        Assert.Equal(SyncJobStates.Cancelled, Assert.Single(await rig.UserJobsAsync()).State);
    }

    [Fact]
    public async Task AnAthleteUpdateThatIsNotARevocation_IsMarkedProcessed_WithoutEffects()
    {
        await using var rig = await RigAsync(db);
        var notification = new WebhookNotification("athlete", rig.Athlete.AthleteId, "update", rig.Athlete.AthleteId, NextEventTime(), Deauthorized: false);
        Assert.True(await ReceiveAsync(rig, notification));

        Assert.True(await rig.Worker.RunOnceAsync());

        Assert.Equal(rig.Now, (await EventAsync(rig, notification)).ProcessedAt);
        Assert.Empty(await rig.RevocationsAsync());
        Assert.Empty(rig.Identity.DeauthorizedAthletes);
        Assert.Empty(await rig.UserJobsAsync());
    }

    [Fact]
    public async Task WhenIdentityIsDown_TheJobRetriesWithBackoff_AndTheEventIsNotLost()
    {
        await using var rig = await RigAsync(db);
        var activity = NewActivity();
        var notification = Activity(rig, activity.Id, "create");
        Assert.True(await ReceiveAsync(rig, notification));
        rig.Identity.EnqueueInternalFault(IdentityInternalFault.Unavailable);

        Assert.True(await rig.Worker.RunOnceAsync());

        var job = Assert.Single(await JobsAsync(rig, "webhook_event"));
        Assert.Equal(SyncJobStates.Queued, job.State);
        Assert.Equal(1, job.Attempts);
        Assert.Equal(nameof(IdentityClientException), job.LastErrorCode);
        Assert.True(job.NextAttemptAt > rig.Now);
        Assert.Null((await EventAsync(rig, notification)).ProcessedAt);
        Assert.Empty(await rig.UserJobsAsync());
        Assert.False(await rig.Worker.RunOnceAsync());   // il backoff non e' ancora scaduto

        rig.Harness.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.True(await rig.Worker.RunOnceAsync());

        Assert.Equal(rig.Now, (await EventAsync(rig, notification)).ProcessedAt);
        Assert.Equal("activity_fetch", Assert.Single(await rig.UserJobsAsync()).Kind);
    }

    [Fact]
    public async Task AJobWhoseEventRowIsMissing_IsClosedWithoutEffects()
    {
        await using var rig = await RigAsync(db);
        var payload = JsonSerializer.Serialize(new Dictionary<string, object> { ["eventId"] = Guid.NewGuid() });
        var id = await rig.EnqueueAsync(new NewSyncJob("webhook_event", payload, SyncJobPriority.High));

        Assert.True(await rig.Worker.RunOnceAsync());

        Assert.Equal(SyncJobStates.Succeeded, (await rig.Harness.JobAsync(id)).State);
        Assert.Empty(await rig.UserJobsAsync());
    }

    [Fact]
    public async Task APlainAthleteUpdateInTheSameSecond_DoesNotHideTheRevocation()
    {
        await using var rig = await RigAsync(db);
        var time = NextEventTime();
        var plain = new WebhookNotification("athlete", rig.Athlete.AthleteId, "update", rig.Athlete.AthleteId, time, Deauthorized: false);
        var revocation = plain with { Deauthorized = true };
        Assert.True(await ReceiveAsync(rig, plain));
        Assert.True(await ReceiveAsync(rig, revocation));

        Assert.True(await rig.Worker.RunOnceAsync());
        Assert.True(await rig.Worker.RunOnceAsync());

        Assert.Single(await rig.RevocationsAsync());
        Assert.Equal(new[] { rig.Athlete.AthleteId }, rig.Identity.DeauthorizedAthletes);
        Assert.NotNull((await EventAsync(rig, revocation)).ProcessedAt);
    }

    [Fact]
    public async Task ARevocationOlderThanARelink_DoesNothing_NeitherRevokeNorDeauthorized()
    {
        await using var rig = await RigWithConnectionsAsync(db);
        var notification = new WebhookNotification("athlete", rig.Athlete.AthleteId, "update", rig.Athlete.AthleteId, NextEventTime(), true);
        Assert.True(await ReceiveAsync(rig, notification));
        await rig.LinkAsync(rig.Linked(rig.Now.AddMinutes(1)));   // ricollegamento DOPO la ricezione dell'evento

        Assert.True(await rig.Worker.RunOnceAsync());

        Assert.Empty(await rig.RevocationsAsync());
        Assert.Empty(rig.Identity.DeauthorizedAthletes);
        Assert.NotEqual(StravaSyncStatus.Revoked, (await rig.SyncStateAsync())!.Status);
        Assert.NotNull((await EventAsync(rig, notification)).ProcessedAt);
    }

    [Fact]
    public async Task ARevocationNewerThanTheLastLink_StillRevokes()
    {
        await using var rig = await RigWithConnectionsAsync(db);
        await rig.LinkAsync(rig.Linked(rig.Now.AddMinutes(-30)));   // collegamento PRIMA dell'evento
        var notification = new WebhookNotification("athlete", rig.Athlete.AthleteId, "update", rig.Athlete.AthleteId, NextEventTime(), true);
        Assert.True(await ReceiveAsync(rig, notification));

        Assert.True(await rig.Worker.RunOnceAsync());

        Assert.Single(await rig.RevocationsAsync());
        Assert.Equal(StravaSyncStatus.Revoked, (await rig.SyncStateAsync())!.Status);
        Assert.Equal(new[] { rig.Athlete.AthleteId }, rig.Identity.DeauthorizedAthletes);
    }

    [Fact]
    public async Task WhenDeauthorizedFailsAfterTheRevocation_TheRetryCompletesWithoutASecondRevocationEvent()
    {
        var flaky = new FlakyDeauthorize { FailuresLeft = 1 };
        await using var rig = await RigWithConnectionsAsync(db, flaky);
        var notification = new WebhookNotification("athlete", rig.Athlete.AthleteId, "update", rig.Athlete.AthleteId, NextEventTime(), true);
        Assert.True(await ReceiveAsync(rig, notification));

        Assert.True(await rig.Worker.RunOnceAsync());

        Assert.Single(await rig.RevocationsAsync());
        Assert.Null((await EventAsync(rig, notification)).ProcessedAt);
        Assert.Empty(rig.Identity.DeauthorizedAthletes);

        rig.Harness.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.True(await rig.Worker.RunOnceAsync());

        Assert.Single(await rig.RevocationsAsync());
        Assert.Equal(new[] { rig.Athlete.AthleteId }, rig.Identity.DeauthorizedAthletes);
        Assert.NotNull((await EventAsync(rig, notification)).ProcessedAt);
    }

    [Fact]
    public async Task ARetryAfterARelink_SkipsTheRevocationAndDeauthorized()
    {
        var flaky = new FlakyDeauthorize { FailuresLeft = 1 };
        await using var rig = await RigWithConnectionsAsync(db, flaky);
        var notification = new WebhookNotification("athlete", rig.Athlete.AthleteId, "update", rig.Athlete.AthleteId, NextEventTime(), true);
        Assert.True(await ReceiveAsync(rig, notification));
        Assert.True(await rig.Worker.RunOnceAsync());   // revoca, poi deauthorized fallisce
        Assert.Single(await rig.RevocationsAsync());

        await rig.LinkAsync(rig.Linked(rig.Now.AddMinutes(1)));   // l'utente si ricollega
        rig.Harness.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.True(await rig.Worker.RunOnceAsync());

        Assert.Empty(rig.Identity.DeauthorizedAthletes);
        Assert.NotEqual(StravaSyncStatus.Revoked, (await rig.SyncStateAsync())!.Status);
        Assert.NotNull((await EventAsync(rig, notification)).ProcessedAt);
    }

    [Fact]
    public async Task TheIntake_DeduplicatesByObjectTypeIdAspectAndTime()
    {
        await using var rig = await RigAsync(db);
        var notification = Activity(rig, 31, "create");

        Assert.True(await ReceiveAsync(rig, notification));
        Assert.False(await ReceiveAsync(rig, notification));
        Assert.True(await ReceiveAsync(rig, notification with { AspectType = "update" }));
        Assert.True(await ReceiveAsync(rig, notification with { EventTime = notification.EventTime + 1 }));

        Assert.Equal(3, (await JobsAsync(rig, "webhook_event")).Count);
    }
}

/// <summary>Quante prossime chiamate a <c>MarkDeauthorizedAsync</c> falliscono (identity non raggiungibile dopo la revoca).</summary>
internal sealed class FlakyDeauthorize
{
    public int FailuresLeft { get; set; }
}

/// <summary>Client di identity che inoltra tutto al vero, ma fa fallire <c>MarkDeauthorizedAsync</c> finche' <see cref="FlakyDeauthorize.FailuresLeft"/> e' positivo.</summary>
internal sealed class FlakyIdentityClient(IIdentityTokenClient inner, FlakyDeauthorize flaky) : IIdentityTokenClient
{
    public Task<IdentityTokenResult> GetStravaTokenAsync(Guid userId, CancellationToken cancellationToken = default) =>
        inner.GetStravaTokenAsync(userId, cancellationToken);

    public Task<Guid?> FindUserByAthleteAsync(long athleteId, CancellationToken cancellationToken = default) =>
        inner.FindUserByAthleteAsync(athleteId, cancellationToken);

    public Task<bool> MarkDeauthorizedAsync(long athleteId, CancellationToken cancellationToken = default)
    {
        if (flaky.FailuresLeft > 0)
        {
            flaky.FailuresLeft--;
            throw new IdentityClientException(IdentityFailure.Unavailable);
        }

        return inner.MarkDeauthorizedAsync(athleteId, cancellationToken);
    }
}
