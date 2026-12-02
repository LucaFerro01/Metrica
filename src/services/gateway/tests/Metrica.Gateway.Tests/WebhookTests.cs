using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace Metrica.Gateway.Tests;

/// <summary>
/// Rotta pubblica del webhook di Strava e blocco dei percorsi interni di identity (strava-sync T04: REQ-003, REQ-006, REQ-008,
/// REQ-026; DEC-003, DEC-012, DEC-016). Il segreto sta nel percorso: non deve comparire ne' nei log (nemmeno a Trace) ne' negli span.
/// </summary>
[Trait("Category", "Webhook")]
public sealed class WebhookTests
{
    private const string Secret = "WH-SECRET-9f3c1d7a5b2e4c6d8a0b1c2d3e4f5a6b";
    private const string VerifyToken = "VERIFY-TOKEN-7e6d5c4b3a291807";
    private const string WebhookPath = "/webhooks/strava/" + Secret;
    private const string Query = "?hub.mode=subscribe&hub.challenge=chal123&hub.verify_token=" + VerifyToken;

    private static Dictionary<string, string?> Settings(string key, string value) => new() { [key] = value };

    private static Task<string> RawAsync(Scenario scenario, string method, string target, string extraHeaders = "") =>
        RawHttp.SendAsync(
            scenario.Host.Address,
            $"{method} {target} HTTP/1.1\r\nHost: gateway\r\nConnection: close\r\nContent-Length: 0\r\n{extraHeaders}");

    // ---- Rotta pubblica -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Get_WithoutSessionAndWithoutCsrf_ReachesIngestion_WithPathAndQueryIntact_AndWithoutCredentials()
    {
        await using var scenario = await Scenario.StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, WebhookPath + Query);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer client-token");
        request.Headers.TryAddWithoutValidation("Proxy-Authorization", "Basic abc");
        request.Headers.TryAddWithoutValidation("Cookie", "metrica.session=abc; altro=1");

        using var response = await scenario.Raw.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var received = scenario.AssertReachedOnly(scenario.Ingestion);
        Assert.Equal("GET", received.Method);
        Assert.Equal(WebhookPath + Query, received.RawTarget);
        Assert.False(received.HasHeader("Authorization"));
        Assert.False(received.HasHeader("Proxy-Authorization"));
        Assert.False(received.HasHeader("Cookie"));
        Assert.False(received.HasHeader("Cookie2"));
    }

    [Fact]
    public async Task Post_WithoutSessionAndWithoutCsrf_ReachesIngestion_WithBodyAndPathIntact_AndWithoutCredentials()
    {
        await using var scenario = await Scenario.StartAsync();
        const string body = """{"object_type":"activity","object_id":1,"aspect_type":"create","owner_id":2,"subscription_id":3,"event_time":4}""";
        using var request = new HttpRequestMessage(HttpMethod.Post, WebhookPath)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer client-token");
        request.Headers.TryAddWithoutValidation("Cookie", "metrica.session=abc");

        using var response = await scenario.Raw.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var received = scenario.AssertReachedOnly(scenario.Ingestion);
        Assert.Equal("POST", received.Method);
        Assert.Equal(WebhookPath, received.RawTarget);
        Assert.Equal(body, Encoding.UTF8.GetString(received.Body!));
        Assert.False(received.HasHeader("Authorization"));
        Assert.False(received.HasHeader("Cookie"));
    }

    [Fact]
    public async Task WithAValidSessionCookie_TheSessionTokenIsNotForwarded()
    {
        await using var scenario = await Scenario.StartAsync();
        var cookie = await scenario.SignInAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, WebhookPath) { Content = new StringContent("{}") };
        request.Headers.TryAddWithoutValidation("Cookie", cookie);

        using var response = await scenario.Raw.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var received = scenario.AssertReachedOnly(scenario.Ingestion);
        Assert.False(received.HasHeader("Authorization"));
        Assert.False(received.HasHeader("Cookie"));
        Assert.DoesNotContain("Bearer", string.Join('|', received.Headers.Select(h => h.Value)), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("/api/activities")]
    [InlineData("/api/ingestion/uploads")]
    [InlineData("/api/identity/account/login")]
    [InlineData("/api/bff/logout")]
    public async Task PostToApiWithoutTheCsrfHeader_StaysForbidden(string path)
    {
        await using var scenario = await Scenario.StartAsync();

        using var response = await scenario.Raw.SendAsync(new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent("{}") });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        scenario.AssertNoBackendReached();
    }

    // ---- Limiti ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ContentLengthOverTheWebhookLimit_Is413_AndTheBackendIsNotContacted()
    {
        await using var scenario = await Scenario.StartAsync(Settings("Gateway:Webhook:MaxBodyBytes", "100"));

        var response = await RawHttp.SendAsync(
            scenario.Host.Address,
            $"POST {WebhookPath} HTTP/1.1\r\nHost: gateway\r\nContent-Length: 101\r\n");

        Assert.StartsWith("HTTP/1.1 413", RawHttp.StatusLine(response), StringComparison.Ordinal);
        Assert.Contains("Connection: close", response, StringComparison.OrdinalIgnoreCase);
        scenario.AssertNoBackendReached();
    }

    [Fact]
    public async Task BodyExactlyAtTheLimit_Passes_AndTheLimitDoesNotApplyToOtherRoutes()
    {
        await using var scenario = await Scenario.StartAsync(Settings("Gateway:Webhook:MaxBodyBytes", "100"));

        using var atLimit = await scenario.Raw.SendAsync(
            new HttpRequestMessage(HttpMethod.Post, WebhookPath) { Content = new ByteArrayContent(new byte[100]) });
        Assert.Equal(HttpStatusCode.OK, atLimit.StatusCode);

        using var other = await scenario.Client.PostAsync("/api/ingestion/uploads", new ByteArrayContent(new byte[5000]));
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
    }

    [Fact]
    public async Task DefaultBodyLimit_Is64KiB()
    {
        await using var scenario = await Scenario.StartAsync();

        using var atLimit = await scenario.Raw.SendAsync(
            new HttpRequestMessage(HttpMethod.Post, WebhookPath) { Content = new ByteArrayContent(new byte[65536]) });
        Assert.Equal(HttpStatusCode.OK, atLimit.StatusCode);

        var response = await RawHttp.SendAsync(
            scenario.Host.Address,
            $"POST {WebhookPath} HTTP/1.1\r\nHost: gateway\r\nContent-Length: 65537\r\n");
        Assert.StartsWith("HTTP/1.1 413", RawHttp.StatusLine(response), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChunkedBodyOverTheWebhookLimit_IsNeverDeliveredToTheBackendInFull()
    {
        await using var scenario = await Scenario.StartAsync(Settings("Gateway:Webhook:MaxBodyBytes", "100"));
        var head = $"POST {WebhookPath} HTTP/1.1\r\nHost: gateway\r\nTransfer-Encoding: chunked\r\n";

        var response = await RawHttp.SendAsync(
            scenario.Host.Address,
            head,
            async stream =>
            {
                await RawHttp.WriteChunkAsync(stream, new byte[80]);
                await RawHttp.WriteChunkAsync(stream, new byte[80]);
                await RawHttp.WriteLastChunkAsync(stream);
            },
            readUntilClose: true);

        Assert.DoesNotContain("HTTP/1.1 200", response, StringComparison.Ordinal);
        foreach (var received in scenario.Ingestion.Requests)
        {
            await received.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(received.BodyCompleted);
        }
    }

    [Fact]
    public async Task RequestsOverThePerMinuteLimit_Get429WithRetryAfter_AndDoNotReachTheBackend()
    {
        await using var scenario = await Scenario.StartAsync(Settings("Gateway:Webhook:PermitPerMinute", "3"));

        for (var i = 0; i < 3; i++)
        {
            using var ok = await scenario.Raw.GetAsync(WebhookPath + Query);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        using var limited = await scenario.Raw.GetAsync(WebhookPath + Query);
        using var limitedPost = await scenario.Raw.PostAsync(WebhookPath, new StringContent("{}"));

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, limitedPost.StatusCode);
        Assert.True(limited.Headers.TryGetValues("Retry-After", out var retry) && int.Parse(retry.Single()) is >= 1 and <= 60);
        Assert.Equal(3, scenario.Ingestion.Requests.Count);

        // Il limite e' solo del webhook: le altre rotte non ne risentono.
        using var other = await scenario.Client.GetAsync("/api/activities");
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
    }

    [Theory]
    [InlineData("Gateway:Webhook:MaxBodyBytes", "0")]
    [InlineData("Gateway:Webhook:MaxBodyBytes", "-1")]
    [InlineData("Gateway:Webhook:MaxBodyBytes", "abc")]
    [InlineData("Gateway:Webhook:MaxBodyBytes", "99999999999")]
    [InlineData("Gateway:Webhook:PermitPerMinute", "0")]
    [InlineData("Gateway:Webhook:PermitPerMinute", "-5")]
    [InlineData("Gateway:Webhook:PermitPerMinute", "abc")]
    [InlineData("Gateway:Webhook:PermitPerMinute", "99999999")]
    public async Task InvalidWebhookOptions_FailTheStartup_NamingTheKey(string key, string value)
    {
        await using var host = new GatewayHost(settings: Settings(key, value));

        var error = Assert.ThrowsAny<Exception>(() => host.StartAndGetAddresses());

        Assert.Contains(key.Split(':')[^1], error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownKeyInTheWebhookSection_FailsTheStartup()
    {
        await using var host = new GatewayHost(settings: Settings("Gateway:Webhook:MaxBodyByte", "100"));

        var error = Assert.ThrowsAny<Exception>(() => host.StartAndGetAddresses());

        Assert.Contains("Webhook", error.ToString(), StringComparison.Ordinal);
    }

    // ---- Blocco dei percorsi interni ------------------------------------------------------------------------------------------

    public static TheoryData<string> BlockedTargets() =>
    [
        "/api/identity/internal/strava/tokens",
        "/api/identity/internal/",
        "/api/identity/internal",
        "/API/Identity/Internal/x",
        "/api/identity//internal/x",
        "/api/identity///internal//x",
        "/api/identity/%69nternal/x",
        "/api/identity/%49NTERNAL/x",
        "/api/identity/%2569nternal/x",
        "/api/identity/%2e/internal/x",
        "/api/identity/a/../internal/x",
        "/api/identity/./internal/x",
        "/api/identity/%2e%2e/identity/internal/x",
        "/api/identity/connect/token",
        "/api/identity/connect/token/",
        "/api/identity/Connect/Token",
        "/api/identity/connect//token",
        "/api/identity/connect/%74oken",
        "/api/identity/connect/token?x=1",
        "/api/identity/connect/revocation",
        "/api/identity/connect/revocation/",
        "/api/identity/connect/introspect",
        "/api/identity/connect/INTROSPECT/",
        "/api/IDENTITY/connect/token",
        "/api/identity/%2Finternal/x",
        "/api/identity/internal%2Fx",
        "/api/identity/%5Cinternal/x",
        "/api/identity/connect%2Ftoken",
    ];

    [Theory]
    [MemberData(nameof(BlockedTargets))]
    public async Task InternalPathsAndTokenEndpoints_Are404_AndNoBackendIsContacted(string target)
    {
        await using var scenario = await Scenario.StartAsync();

        var get = await RawAsync(scenario, "GET", target);
        var post = await RawAsync(scenario, "POST", target, $"{Scenario.CsrfHeader}: 1\r\n");
        var postWithoutCsrf = await RawAsync(scenario, "POST", target);

        Assert.StartsWith("HTTP/1.1 404", RawHttp.StatusLine(get), StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 404", RawHttp.StatusLine(post), StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 403", RawHttp.StatusLine(postWithoutCsrf), StringComparison.Ordinal); // il CSRF resta il primo
        scenario.AssertNoBackendReached();
    }

    [Theory]
    [InlineData("/api/identity/connect/authorize?client_id=x", "GET")]
    [InlineData("/api/identity/connect/userinfo", "GET")]
    [InlineData("/api/identity/external/strava/start?returnUrl=%2F", "GET")]
    [InlineData("/api/identity/external/strava/callback?code=1", "GET")]
    [InlineData("/api/identity/account/login", "POST")]
    [InlineData("/api/identity/account/register", "POST")]
    [InlineData("/api/identity/health/ready", "GET")]
    [InlineData("/api/identity/internalx/y", "GET")]
    [InlineData("/api/identity/x/internal", "GET")]
    [InlineData("/api/identity/connect/tokenx", "GET")]
    [InlineData("/api/identity/connect/token/x", "GET")]
    [InlineData("/api/identity/connect", "GET")]
    public async Task LoginFlowsAndOtherIdentityPaths_StayReachable(string target, string method)
    {
        await using var scenario = await Scenario.StartAsync();

        var response = await RawAsync(scenario, method, target, method == "POST" ? $"{Scenario.CsrfHeader}: 1\r\n" : string.Empty);

        Assert.StartsWith("HTTP/1.1 200", RawHttp.StatusLine(response), StringComparison.Ordinal);
        var received = Assert.Single(scenario.Identity.Requests);
        Assert.Empty(scenario.Ingestion.Requests);
        Assert.Empty(scenario.Activities.Requests);
        Assert.Equal(method, received.Method);
    }

    [Fact]
    public async Task TheBlockOnlyConcernsIdentity_OtherServicesKeepTheirInternalLookingPaths()
    {
        await using var scenario = await Scenario.StartAsync();

        using var response = await scenario.Client.GetAsync("/api/ingestion/internal/x");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("/internal/x", Assert.Single(scenario.Ingestion.Requests).Path);
    }

    // ---- Privacy: il segreto del percorso non compare mai ---------------------------------------------------------------------

    [Fact]
    public async Task ThePathSecretAndTheQuery_NeverAppearInLogsEvenAtTraceLevel()
    {
        var logs = new InMemoryLoggerProvider();
        await using var scenario = await Scenario.StartAsync(Settings("Logging:LogLevel:Default", "Trace"), logs);

        using var get = await scenario.Raw.GetAsync(WebhookPath + Query);
        using var post = await scenario.Raw.PostAsync(WebhookPath, new StringContent("{}"));
        using var wrong = await scenario.Raw.GetAsync("/webhooks/strava/" + Secret + "/extra?hub.verify_token=" + VerifyToken);
        await RawHttp.SendAsync(scenario.Host.Address, $"POST {WebhookPath} HTTP/1.1\r\nHost: gateway\r\nContent-Length: 99999999\r\n");
        using var blocked = await scenario.Raw.GetAsync("/api/identity/internal/" + Secret);

        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.NotEmpty(logs.Entries);
        Assert.DoesNotContain(logs.Entries, e => e.Contains(Secret, StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Entries, e => e.Contains(VerifyToken, StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Entries, e => e.Contains("/extra", StringComparison.Ordinal));

        // Del percorso compare al piu' il modello della rotta (DfaMatcher a Debug), mai il percorso della richiesta.
        Assert.All(
            logs.Entries.Where(e => e.Contains("webhooks/strava", StringComparison.OrdinalIgnoreCase)),
            e => Assert.Contains("{**remainder}", e, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ThePathSecretAndTheQuery_NeverAppearInSpans()
    {
        var spans = new SpanDump();
        await using var scenario = await Scenario.StartAsync(
            configureServices: services => services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(spans)));

        using var get = await scenario.Raw.GetAsync(WebhookPath + Query);
        using var post = await scenario.Raw.PostAsync(WebhookPath, new StringContent("{}"));
        using var notFound = await scenario.Raw.GetAsync("/webhooks/strava/" + Secret + "/extra");

        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        await Eventually.AssertAsync(() => spans.Dump.Any(d => d.Contains("/webhooks/strava", StringComparison.Ordinal)), TimeSpan.FromSeconds(10), "span del webhook");
        Assert.DoesNotContain(spans.Dump, d => d.Contains(Secret, StringComparison.Ordinal));
        Assert.DoesNotContain(spans.Dump, d => d.Contains(VerifyToken, StringComparison.Ordinal));
    }

    private sealed class SpanDump : BaseProcessor<Activity>
    {
        private readonly ConcurrentQueue<string> _dump = new();

        public IReadOnlyList<string> Dump => [.. _dump];

        public override void OnEnd(Activity data)
        {
            var text = new StringBuilder(data.DisplayName).Append(' ').Append(data.OperationName);
            foreach (var tag in data.TagObjects)
            {
                text.Append(' ').Append(tag.Key).Append('=').Append(tag.Value);
            }

            foreach (var evt in data.Events)
            {
                foreach (var tag in evt.Tags)
                {
                    text.Append(' ').Append(tag.Key).Append('=').Append(tag.Value);
                }
            }

            _dump.Enqueue(text.ToString());
        }
    }
}
