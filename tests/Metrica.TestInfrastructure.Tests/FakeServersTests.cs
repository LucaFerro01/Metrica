using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Metrica.TestInfrastructure;
using Xunit;

namespace Metrica.TestInfrastructure.Tests;

/// <summary>
/// Il finto Strava (parte API e webhook) e il finto identity (strava-sync T08): contratto, paginazione, intestazioni di utilizzo, errori
/// impostabili e contatori. Nessun contenitore: sono Kestrel in processo. I client veri li provano a fondo in <c>Metrica.Ingestion.Tests</c>.
/// </summary>
public sealed class FakeServersTests
{
    private static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request)
    {
        using (request)
        {
            return await http.SendAsync(request);
        }
    }

    private static HttpRequestMessage Get(string url, string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return request;
    }

    [Fact]
    public async Task StravaApi_PaginatesTheListDescending_FiltersByBefore_AndReportsUsage()
    {
        await using var strava = await TestStravaServer.StartAsync();
        var now = new DateTimeOffset(2026, 3, 10, 10, 0, 0, TimeSpan.Zero);
        var activities = Enumerable.Range(1, 5).Select(d => TestStravaServer.NewActivity(now.AddDays(-d))).ToList();
        strava.SetActivities(activities);
        strava.SetRateLimit(200, 2000);
        strava.SetUsage(10, 20);
        using var http = new HttpClient();
        var token = strava.NextAthlete.AccessToken;

        using var page2 = await SendAsync(http, Get($"{strava.ApiBaseUrl}/athlete/activities?before={now.ToUnixTimeSeconds()}&page=2&per_page=2", token));
        var ids = JsonDocument.Parse(await page2.Content.ReadAsStringAsync()).RootElement.EnumerateArray().Select(e => e.GetProperty("id").GetInt64()).ToList();

        Assert.Equal(activities.OrderByDescending(a => a.StartDate).Skip(2).Take(2).Select(a => a.Id), ids);
        Assert.Equal("200,2000", page2.Headers.GetValues("X-RateLimit-Limit").Single());
        Assert.Equal("11,21", page2.Headers.GetValues("X-RateLimit-Usage").Single());
        Assert.Equal("2", strava.ApiRequests.Single().Query["per_page"]);

        using var older = await SendAsync(http, Get($"{strava.ApiBaseUrl}/athlete/activities?before={now.AddDays(-4).ToUnixTimeSeconds()}", token));
        Assert.Single(JsonDocument.Parse(await older.Content.ReadAsStringAsync()).RootElement.EnumerateArray());
    }

    [Fact]
    public async Task StravaApi_DetailHasSegmentsOnlyWithAllEfforts_AndStreamsAreKeyedByType_Or404()
    {
        await using var strava = await TestStravaServer.StartAsync();
        var withStreams = TestStravaServer.NewActivity(DateTimeOffset.UtcNow.AddDays(-1), points: 4, segments: 2);
        var without = TestStravaServer.NewActivity(DateTimeOffset.UtcNow.AddDays(-2), withStreams: false);
        strava.SetActivities([withStreams, without]);
        using var http = new HttpClient();
        var token = strava.NextAthlete.AccessToken;

        using var full = await SendAsync(http, Get($"{strava.ApiBaseUrl}/activities/{withStreams.Id}?include_all_efforts=true", token));
        using var partial = await SendAsync(http, Get($"{strava.ApiBaseUrl}/activities/{withStreams.Id}", token));
        using var streams = await SendAsync(http, Get($"{strava.ApiBaseUrl}/activities/{withStreams.Id}/streams?keys=time,heartrate&key_by_type=true", token));
        using var noStreams = await SendAsync(http, Get($"{strava.ApiBaseUrl}/activities/{without.Id}/streams?keys=time&key_by_type=true", token));
        using var missing = await SendAsync(http, Get($"{strava.ApiBaseUrl}/activities/{withStreams.Id + 1}", token));

        Assert.Equal(2, JsonDocument.Parse(await full.Content.ReadAsStringAsync()).RootElement.GetProperty("segment_efforts").GetArrayLength());
        Assert.Equal(0, JsonDocument.Parse(await partial.Content.ReadAsStringAsync()).RootElement.GetProperty("segment_efforts").GetArrayLength());
        var keyed = JsonDocument.Parse(await streams.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(["heartrate", "time"], keyed.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(4, keyed.GetProperty("time").GetProperty("data").GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, noStreams.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task StravaApi_RequiresAKnownToken_AndAppliesQueuedFaultsInOrder()
    {
        await using var strava = await TestStravaServer.StartAsync();
        using var http = new HttpClient();
        var url = $"{strava.ApiBaseUrl}/athlete/activities";
        var token = strava.NextAthlete.AccessToken;
        strava.EnqueueApiFault(StravaApiFault.TooManyRequests);
        strava.EnqueueApiFault(StravaApiFault.ServerError);

        using var first = await SendAsync(http, Get(url, token));
        using var second = await SendAsync(http, Get(url, token));
        using var unknown = await SendAsync(http, Get(url, "altro-token"));
        using var anonymous = await SendAsync(http, Get(url, null));
        using var ok = await SendAsync(http, Get(url, token));

        Assert.Equal(
            [HttpStatusCode.TooManyRequests, HttpStatusCode.InternalServerError, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.OK],
            new[] { first, second, unknown, anonymous, ok }.Select(r => r.StatusCode));
        Assert.Equal(5, strava.ApiRequestCount);
        Assert.Equal("Bearer " + token, strava.ApiRequests[0].Authorization);
        Assert.Null(strava.ApiRequests[3].Authorization);

        strava.RevokeAccessToken(token);
        using var revoked = await SendAsync(http, Get(url, token));
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
    }

    [Fact]
    public async Task StravaWebhookHelpers_PostTheEventAndGetTheChallenge_ToTheServiceUnderTest()
    {
        var received = new TaskCompletionSource<string>();
        await using var target = await RecordingServer.StartAsync(received);

        using var post = await TestStravaServer.SendWebhookEventAsync(
            target.Url + "/webhooks/strava/segreto",
            new StravaWebhookEvent("activity", 123, "create", 456, 789, 1_700_000_000));
        var body = JsonDocument.Parse(await received.Task).RootElement;
        using var verification = await TestStravaServer.SendWebhookVerificationAsync(target.Url + "/webhooks/strava/segreto", "verifica", "sfida");

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.Equal((123, "activity", "create", 456, 789), (body.GetProperty("object_id").GetInt32(), body.GetProperty("object_type").GetString(), body.GetProperty("aspect_type").GetString(), body.GetProperty("owner_id").GetInt32(), body.GetProperty("subscription_id").GetInt32()));
        Assert.Equal(1_700_000_000, body.GetProperty("event_time").GetInt64());
        Assert.Equal("hub.mode=subscribe&hub.challenge=sfida&hub.verify_token=verifica", target.LastQuery);
    }

    [Fact]
    public async Task IdentityServer_IssuesServiceTokens_OnlyToTheRightClient_AndGuardsTheInternalEndpoints()
    {
        await using var identity = await TestIdentityServer.StartAsync();
        using var http = new HttpClient();
        var athlete = TestStravaServer.NewAthlete();
        var userId = Guid.NewGuid();
        identity.LinkUser(userId, athlete);

        using var wrong = await http.PostAsync(identity.TokenEndpoint, Form("client_credentials", TestIdentityServer.ClientId, "sbagliato"));
        using var right = await http.PostAsync(identity.TokenEndpoint, Form("client_credentials", TestIdentityServer.ClientId, identity.ClientSecret));
        var token = JsonDocument.Parse(await right.Content.ReadAsStringAsync()).RootElement.GetProperty("access_token").GetString()!;

        using var anonymous = await http.PostJsonAsync(identity.BaseAddress + "/internal/strava/tokens", null, new { userId });
        using var authorized = await http.PostJsonAsync(identity.BaseAddress + "/internal/strava/tokens", token, new { userId });
        var tokens = JsonDocument.Parse(await authorized.Content.ReadAsStringAsync()).RootElement;
        identity.RevokeServiceTokens();
        using var revoked = await http.PostJsonAsync(identity.BaseAddress + "/internal/strava/tokens", token, new { userId });

        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.OK, authorized.StatusCode);
        Assert.Equal(athlete.AccessToken, tokens.GetProperty("accessToken").GetString());
        Assert.Equal(athlete.AthleteId, tokens.GetProperty("athleteId").GetInt64());
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
        Assert.Equal(2, identity.TokenRequestCount);
        Assert.Equal(3, identity.InternalRequestCount);
    }

    [Fact]
    public async Task IdentityServer_AnswersNotLinkedReauthAthleteLookupAndDeauthorization()
    {
        await using var identity = await TestIdentityServer.StartAsync();
        using var http = new HttpClient();
        var userId = Guid.NewGuid();
        var reauth = Guid.NewGuid();
        var athlete = TestStravaServer.NewAthlete();
        identity.LinkUser(userId, athlete);
        identity.SetUser(reauth, IdentityTokenOutcome.ReauthRequired);
        using var tokenReply = await http.PostAsync(identity.TokenEndpoint, Form("client_credentials", TestIdentityServer.ClientId, identity.ClientSecret));
        var token = JsonDocument.Parse(await tokenReply.Content.ReadAsStringAsync()).RootElement.GetProperty("access_token").GetString()!;

        using var notLinked = await http.PostJsonAsync(identity.BaseAddress + "/internal/strava/tokens", token, new { userId = Guid.NewGuid() });
        using var needsAuth = await http.PostJsonAsync(identity.BaseAddress + "/internal/strava/tokens", token, new { userId = reauth });
        using var found = await SendAsync(http, Get($"{identity.BaseAddress}/internal/strava/athletes/{athlete.AthleteId}", token));
        using var unknown = await SendAsync(http, Get($"{identity.BaseAddress}/internal/strava/athletes/{athlete.AthleteId + 1}", token));
        using var deauth = await http.PostJsonAsync(identity.BaseAddress + "/internal/strava/deauthorized", token, new { athleteId = athlete.AthleteId });

        Assert.Equal(HttpStatusCode.NotFound, notLinked.StatusCode);
        Assert.Contains("urn:metrica:problem:not-linked", await notLinked.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Conflict, needsAuth.StatusCode);
        Assert.Equal(userId, JsonDocument.Parse(await found.Content.ReadAsStringAsync()).RootElement.GetProperty("userId").GetGuid());
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, deauth.StatusCode);
        Assert.Equal([athlete.AthleteId], identity.DeauthorizedAthletes);
    }

    [Fact]
    public async Task IdentityServer_RequireForwardedProto_RejectsTheTokenRequestWithoutTheHeader()
    {
        await using var identity = await TestIdentityServer.StartAsync();
        identity.RequireForwardedProto = true;
        using var http = new HttpClient();

        using var without = await http.PostAsync(identity.TokenEndpoint, Form("client_credentials", TestIdentityServer.ClientId, identity.ClientSecret));
        using var request = new HttpRequestMessage(HttpMethod.Post, identity.TokenEndpoint) { Content = Form("client_credentials", TestIdentityServer.ClientId, identity.ClientSecret) };
        request.Headers.Add("X-Forwarded-Proto", "https");
        using var with = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, without.StatusCode);
        Assert.Equal(HttpStatusCode.OK, with.StatusCode);
    }

    private static FormUrlEncodedContent Form(string grant, string clientId, string secret) => new(new Dictionary<string, string>
    {
        ["grant_type"] = grant,
        ["client_id"] = clientId,
        ["client_secret"] = secret,
        ["scope"] = TestIdentityServer.InternalScope,
    });

    /// <summary>Bersaglio minimo per i test dell'invio dei webhook: salva il corpo del POST e la query dell'ultimo GET.</summary>
    private sealed class RecordingServer : IAsyncDisposable
    {
        private readonly Microsoft.AspNetCore.Builder.WebApplication _app;
        private readonly int _port;

        private RecordingServer(Microsoft.AspNetCore.Builder.WebApplication app, int port)
        {
            _app = app;
            _port = port;
        }

        public string Url => $"http://127.0.0.1:{_port}";

        public string? LastQuery { get; private set; }

        public static async Task<RecordingServer> StartAsync(TaskCompletionSource<string> body)
        {
            var port = FreePortAllocator.Allocate(1)[0];
            var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateSlimBuilder();
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["urls"] = $"http://127.0.0.1:{port}" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
            var app = builder.Build();
            RecordingServer? self = null;
            app.MapPost("/webhooks/strava/{secret}", async (Microsoft.AspNetCore.Http.HttpContext context) =>
            {
                using var reader = new StreamReader(context.Request.Body);
                body.TrySetResult(await reader.ReadToEndAsync());
                return Microsoft.AspNetCore.Http.Results.Ok();
            });
            app.MapGet("/webhooks/strava/{secret}", (Microsoft.AspNetCore.Http.HttpContext context) =>
            {
                self!.LastQuery = context.Request.QueryString.Value?.TrimStart('?');
                return Microsoft.AspNetCore.Http.Results.Ok();
            });
            await app.StartAsync();
            self = new RecordingServer(app, port);
            return self;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            FreePortAllocator.Release([_port]);
        }
    }
}

internal static class HttpClientTestExtensions
{
    public static Task<HttpResponseMessage> PostJsonAsync(this HttpClient http, string url, string? token, object body)
    {
        return Send();

        async Task<HttpResponseMessage> Send()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json"),
            };
            if (token is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            return await http.SendAsync(request);
        }
    }
}
