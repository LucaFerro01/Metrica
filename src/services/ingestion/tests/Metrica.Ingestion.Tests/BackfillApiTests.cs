using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Metrica.Contracts;
using Metrica.Ingestion.Jobs;
using Metrica.Ingestion.Strava;
using Metrica.TestInfrastructure;

namespace Metrica.Ingestion.Tests;

/// <summary>Host reale di ingestion con token firmati, finto identity e utenti di prova per <c>GET/POST /strava/sync</c>.</summary>
internal sealed class SyncApiApp : IAsyncDisposable
{
    private readonly TestTokenIssuer _issuer;
    private readonly TestJwksServer _jwks;
    private readonly IngestionHost _host;

    private SyncApiApp(TestTokenIssuer issuer, TestJwksServer jwks, TestIdentityServer identity, IngestionHost host, HttpClient client)
    {
        _issuer = issuer;
        _jwks = jwks;
        Identity = identity;
        _host = host;
        Client = client;
    }

    public TestIdentityServer Identity { get; }

    public HttpClient Client { get; }

    public IServiceProvider Services => _host.Services;

    public static async Task<SyncApiApp> StartAsync(TimescaleFixture db, NatsFixture nats)
    {
        var issuer = new TestTokenIssuer();
        var jwks = await TestJwksServer.StartAsync(issuer);
        var identity = await TestIdentityServer.StartAsync();
        var host = IngestionHost.Development(
            db,
            nats,
            extra: new Dictionary<string, string?>(IdentityRig.SettingsFor(identity)),
            startupSettings: new Dictionary<string, string?> { ["Auth:Issuer"] = issuer.Issuer, ["Auth:BackchannelAddress"] = jwks.BaseAddress },
            withoutDevUser: true);
        return new SyncApiApp(issuer, jwks, identity, host, host.Start());
    }

    public async Task<(HttpStatusCode Status, string Body, JsonDocument Json)> SendAsync(HttpMethod method, Guid? user, string path = "/strava/sync", string? audience = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (user is { } id)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _issuer.Create(id, audience ?? ApiAudiences.Ingestion));
        }

        using var response = await Client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, body, JsonDocument.Parse(body.Length == 0 ? "null" : body));
    }

    public Task<(HttpStatusCode Status, string Body, JsonDocument Json)> GetAsync(Guid? user) => SendAsync(HttpMethod.Get, user);

    public Task<(HttpStatusCode Status, string Body, JsonDocument Json)> PostAsync(Guid? user) => SendAsync(HttpMethod.Post, user);

    public async Task<StravaSyncState?> StateAsync(Guid user)
    {
        await using var scope = Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IngestionDbContext>().StravaSyncStates.AsNoTracking().SingleOrDefaultAsync(s => s.UserId == user);
    }

    public async Task<List<SyncJob>> JobsAsync(Guid user)
    {
        await using var scope = Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IngestionDbContext>().SyncJobs.AsNoTracking().Where(j => j.UserId == user).ToListAsync();
    }

    public async Task SeedStateAsync(Guid user, string status, int found = 0, int imported = 0, int failed = 0, string? errorCode = null, DateTimeOffset? syncedAt = null)
    {
        await using var scope = Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IngestionDbContext>();
        var now = DateTimeOffset.UtcNow;
        context.StravaSyncStates.Add(new StravaSyncState
        {
            UserId = user,
            SyncId = Guid.NewGuid(),
            Status = status,
            ErrorCode = errorCode,
            WindowStart = now.AddMonths(-12),
            WindowEnd = now,
            FoundCount = found,
            ImportedCount = imported,
            FailedCount = failed,
            LastConnectionEventAt = now,
            LastSyncedAt = syncedAt,
            UpdatedAt = now,
        });
        await context.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _host.DisposeAsync();
        await Identity.DisposeAsync();
        await _jwks.DisposeAsync();
        _issuer.Dispose();
    }
}

/// <summary><c>GET /strava/sync</c> e <c>POST /strava/sync</c> (T10; REQ-013, REQ-014, DEC-015, DEC-018): stato, risincronizzazione, errori, isolamento, OpenAPI.</summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Backfill")]
public sealed class BackfillApiTests(TimescaleFixture db, NatsFixture nats)
{
    private static readonly string[] ResponseProperties = ["status", "foundCount", "importedCount", "failedCount", "errorCode", "lastSyncedAt", "pausedUntil"];

    private static StravaAthleteScript Athlete(string scope = "read,activity:read_all") =>
        new(987654321, "Nome", "Cognome", "ACCESS-TOKEN-SEGRETO", "REFRESH-TOKEN-SEGRETO", DateTimeOffset.UtcNow.AddHours(6).ToUnixTimeSeconds(), scope);

    private static void AssertSafeBody(string body)
    {
        foreach (var forbidden in new[] { "ACCESS-TOKEN-SEGRETO", "REFRESH-TOKEN-SEGRETO", "987654321", "athlete", "\"scope\"", "activity:read", "accessToken", "refreshToken" })
        {
            Assert.DoesNotContain(forbidden, body, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task WithoutAValidToken_BothEndpointsAnswer401_AndWriteNothing()
    {
        await using var app = await SyncApiApp.StartAsync(db, nats);
        var user = Guid.NewGuid();
        app.Identity.LinkUser(user, Athlete());

        Assert.Equal(HttpStatusCode.Unauthorized, (await app.GetAsync(null)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.PostAsync(null)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.SendAsync(HttpMethod.Get, user, audience: ApiAudiences.Activities)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.SendAsync(HttpMethod.Post, user, audience: ApiAudiences.Activities)).Status);

        Assert.Null(await app.StateAsync(user));
        Assert.Empty(await app.JobsAsync(user));
    }

    [Fact]
    public async Task Get_ForAUserWithoutAState_ReportsNotStartedWithZeros_AndExposesExactlyTheDocumentedFields()
    {
        await using var app = await SyncApiApp.StartAsync(db, nats);

        var (status, body, json) = await app.GetAsync(Guid.NewGuid());

        Assert.Equal(HttpStatusCode.OK, status);
        var root = json.RootElement;
        Assert.Equal(ResponseProperties.Order(), root.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("not_started", root.GetProperty("status").GetString());
        Assert.Equal(0, root.GetProperty("foundCount").GetInt32());
        Assert.Equal(0, root.GetProperty("importedCount").GetInt32());
        Assert.Equal(0, root.GetProperty("failedCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("errorCode").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("lastSyncedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("pausedUntil").ValueKind);
        AssertSafeBody(body);
    }

    [Fact]
    public async Task Get_ReportsTheStoredStateOfTheCaller_ErrorCodeIncluded()
    {
        await using var app = await SyncApiApp.StartAsync(db, nats);
        var user = Guid.NewGuid();
        var syncedAt = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        await app.SeedStateAsync(user, StravaSyncStatus.Error, found: 40, imported: 31, failed: 2, errorCode: "missing-scope", syncedAt: syncedAt);

        var (status, body, json) = await app.GetAsync(user);

        Assert.Equal(HttpStatusCode.OK, status);
        var root = json.RootElement;
        Assert.Equal("error", root.GetProperty("status").GetString());
        Assert.Equal((40, 31, 2), (root.GetProperty("foundCount").GetInt32(), root.GetProperty("importedCount").GetInt32(), root.GetProperty("failedCount").GetInt32()));
        Assert.Equal("missing-scope", root.GetProperty("errorCode").GetString());
        Assert.Equal(syncedAt, root.GetProperty("lastSyncedAt").GetDateTimeOffset());
        AssertSafeBody(body);
    }

    [Fact]
    public async Task Get_IsIsolated_EachUserSeesOnlyTheirOwnState_EvenWhenAskingForSomeoneElse()
    {
        await using var app = await SyncApiApp.StartAsync(db, nats);
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        await app.SeedStateAsync(alice, StravaSyncStatus.Completed, found: 77, imported: 70, failed: 7);

        var asBob = await app.SendAsync(HttpMethod.Get, bob, $"/strava/sync?userId={alice}");
        var asAlice = await app.GetAsync(alice);

        Assert.Equal("not_started", asBob.Json.RootElement.GetProperty("status").GetString());
        Assert.Equal(0, asBob.Json.RootElement.GetProperty("foundCount").GetInt32());
        Assert.DoesNotContain("77", asBob.Body);
        Assert.Equal(77, asAlice.Json.RootElement.GetProperty("foundCount").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await app.SendAsync(HttpMethod.Get, bob, $"/strava/sync/{alice}")).Status);
        Assert.Null(await app.StateAsync(bob));   // la lettura non crea righe
    }

    [Fact]
    public async Task Post_ForALinkedUserWithoutAState_Answers202_StartsTheSyncAndQueuesTheFirstPage()
    {
        await using var app = await SyncApiApp.StartAsync(db, nats);
        var user = Guid.NewGuid();
        app.Identity.LinkUser(user, Athlete());

        var (status, body, json) = await app.PostAsync(user);

        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Equal("running", json.RootElement.GetProperty("status").GetString());
        Assert.Equal(ResponseProperties.Order(), json.RootElement.EnumerateObject().Select(p => p.Name).Order());
        AssertSafeBody(body);
        var state = await app.StateAsync(user);
        Assert.Equal(StravaSyncStatus.Running, state!.Status);
        var job = Assert.Single(await app.JobsAsync(user));
        Assert.Equal(("backfill_page", SyncJobStates.Queued, state.SyncId), (job.Kind, job.State, job.SyncId));
        Assert.Equal("running", (await app.GetAsync(user)).Json.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Post_WhileRunning_Answers409SyncInProgress_AndCreatesNothingElse()
    {
        await using var app = await SyncApiApp.StartAsync(db, nats);
        var user = Guid.NewGuid();
        app.Identity.LinkUser(user, Athlete());
        Assert.Equal(HttpStatusCode.Accepted, (await app.PostAsync(user)).Status);
        var syncId = (await app.StateAsync(user))!.SyncId;

        var (status, body, json) = await app.PostAsync(user);

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("urn:metrica:problem:sync-in-progress", json.RootElement.GetProperty("type").GetString());
        Assert.Equal(409, json.RootElement.GetProperty("status").GetInt32());
        AssertSafeBody(body);
        Assert.Equal(syncId, (await app.StateAsync(user))!.SyncId);
        Assert.Single(await app.JobsAsync(user));
    }

    [Fact]
    public async Task Post_WhenIdentityReportsNotLinked_Answers404NotLinked_AndCreatesNothing()
    {
        await using var app = await SyncApiApp.StartAsync(db, nats);
        var user = Guid.NewGuid();   // identity non conosce l'utente: «non collegato»

        var (status, body, json) = await app.PostAsync(user);

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal("urn:metrica:problem:not-linked", json.RootElement.GetProperty("type").GetString());
        AssertSafeBody(body);
        Assert.Null(await app.StateAsync(user));
        Assert.Empty(await app.JobsAsync(user));
    }

    [Fact]
    public async Task Post_ForANotStartedUser_ChecksIdentity_AndForACompletedOneStartsAgainWithoutAsking()
    {
        await using var app = await SyncApiApp.StartAsync(db, nats);
        var (fresh, done) = (Guid.NewGuid(), Guid.NewGuid());
        await app.SeedStateAsync(fresh, StravaSyncStatus.NotStarted);
        await app.SeedStateAsync(done, StravaSyncStatus.Completed, found: 5, imported: 5);

        Assert.Equal(HttpStatusCode.NotFound, (await app.PostAsync(fresh)).Status);   // not_started + identity «non collegato»
        var before = app.Identity.InternalRequestCount;
        Assert.Equal(HttpStatusCode.Accepted, (await app.PostAsync(done)).Status);

        Assert.Equal(before, app.Identity.InternalRequestCount);   // nessuna chiamata a identity per chi ha gia' sincronizzato
        var state = await app.StateAsync(done);
        Assert.Equal((StravaSyncStatus.Running, 0, 0), (state!.Status, state.FoundCount, state.ImportedCount));
    }

    [Fact]
    public async Task Post_ForARevokedUser_Answers404NotLinked_WithoutAskingIdentity()
    {
        await using var app = await SyncApiApp.StartAsync(db, nats);
        var user = Guid.NewGuid();
        app.Identity.LinkUser(user, Athlete());   // anche se identity lo dicesse collegato, lo stato «revoked» vince
        await app.SeedStateAsync(user, StravaSyncStatus.Revoked);

        var (status, _, json) = await app.PostAsync(user);

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal("urn:metrica:problem:not-linked", json.RootElement.GetProperty("type").GetString());
        Assert.Equal(StravaSyncStatus.Revoked, (await app.StateAsync(user))!.Status);
        Assert.Empty(await app.JobsAsync(user));
        Assert.Equal(0, app.Identity.InternalRequestCount);
    }

    [Fact]
    public async Task Post_FromAnErrorState_IsAllowed_ToRetryAfterFixingTheLink()
    {
        await using var app = await SyncApiApp.StartAsync(db, nats);
        var user = Guid.NewGuid();
        await app.SeedStateAsync(user, StravaSyncStatus.Error, errorCode: "reauth-required");

        var (status, _, json) = await app.PostAsync(user);

        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("errorCode").ValueKind);
        Assert.Null((await app.StateAsync(user))!.ErrorCode);
    }

    [Fact]
    public async Task Post_WhenIdentityIsUnavailable_Answers503_WithAProblem_AndCreatesNothing()
    {
        await using var app = await SyncApiApp.StartAsync(db, nats);
        var user = Guid.NewGuid();
        app.Identity.LinkUser(user, Athlete());
        app.Identity.EnqueueInternalFault(IdentityInternalFault.Unavailable);

        var (status, body, json) = await app.PostAsync(user);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal("urn:metrica:problem:service-unavailable", json.RootElement.GetProperty("type").GetString());
        AssertSafeBody(body);
        Assert.Null(await app.StateAsync(user));
        Assert.Empty(await app.JobsAsync(user));
    }

    [Fact]
    public async Task Get_ComputesPausedUntilFromTheLimiter_OnlyForARunningSyncWithQueuedWork()
    {
        await using var app = await SyncApiApp.StartAsync(db, nats);
        var user = Guid.NewGuid();
        app.Identity.LinkUser(user, Athlete());
        Assert.Equal(HttpStatusCode.Accepted, (await app.PostAsync(user)).Status);   // c'e' il lavoro della prima pagina in coda
        try
        {
            await using (var scope = app.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<StravaRateLimiter>().RecordResponseAsync(null, tooManyRequests: true);
            }

            var paused = (await app.GetAsync(user)).Json.RootElement.GetProperty("pausedUntil");

            Assert.Equal(JsonValueKind.String, paused.ValueKind);
            Assert.True(paused.GetDateTimeOffset() > DateTimeOffset.UtcNow);
            var idle = Guid.NewGuid();
            await app.SeedStateAsync(idle, StravaSyncStatus.Completed, found: 1, imported: 1);
            Assert.Equal(JsonValueKind.Null, (await app.GetAsync(idle)).Json.RootElement.GetProperty("pausedUntil").ValueKind);
        }
        finally
        {
            await using var scope = app.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IngestionDbContext>().Database.ExecuteSqlRawAsync("DELETE FROM ingestion.strava_rate_usage");
        }
    }

    [Fact]
    public async Task OpenApiDocument_DescribesTheSyncEndpoints_WithoutAnyTokenOrScopeField()
    {
        await using var app = await SyncApiApp.StartAsync(db, nats);

        var text = await app.Client.GetStringAsync("/openapi/v1.json");

        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        var path = root.GetProperty("paths").GetProperty("/strava/sync");
        var get = path.GetProperty("get");
        var post = path.GetProperty("post");
        Assert.Equal("GetStravaSync", get.GetProperty("operationId").GetString());
        Assert.Equal("StartStravaSync", post.GetProperty("operationId").GetString());
        Assert.True(get.GetProperty("responses").TryGetProperty("200", out _));
        foreach (var code in new[] { "202", "404", "409", "503" })
        {
            Assert.True(post.GetProperty("responses").TryGetProperty(code, out _), $"manca la risposta {code} di POST");
        }

        Assert.Contains("application/problem+json", post.GetProperty("responses").GetProperty("409").GetRawText());
        var schema = root.GetProperty("components").GetProperty("schemas").GetProperty("StravaSyncResponse");
        Assert.Equal(ResponseProperties.Order(), schema.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order());
    }
}
