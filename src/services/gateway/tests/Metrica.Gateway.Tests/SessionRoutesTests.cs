using System.Net;
using Metrica.TestInfrastructure;

namespace Metrica.Gateway.Tests;

/// <summary>
/// Rotte protette (T09: REQ-020, REQ-026; AC-003, AC-005; DEC-012, DEC-015, DEC-018): senza sessione 401 a corpo vuoto (mai un
/// redirect); con la sessione i servizi ricevono SOLO <c>Authorization: Bearer</c> con il token del gateway e nessun cookie;
/// <c>identity</c> e' raggiungibile senza sessione e riceve solo i cookie che gli appartengono, mai <c>Authorization</c>.
/// </summary>
[Trait("Category", "Bff")]
public sealed class SessionRoutesTests
{
    private const string Id = "3f2a9c1e-7b64-4d0a-8e55-0a1b2c3d4e5f";
    private const string Upload = "/api/ingestion/uploads";
    private const int MiB = 1024 * 1024;

    private static HttpRequestMessage Request(HttpMethod method, string path, string? cookie = null, bool csrf = false, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        if (cookie is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        if (csrf)
        {
            request.Headers.TryAddWithoutValidation(Scenario.CsrfHeader, "1");
        }

        return request;
    }

    private static string SessionId(string cookiePair) => cookiePair["metrica.session=".Length..];

    // ---------------------------------------------------------------------------------- senza sessione

    [Theory]
    [InlineData("GET", "/api/activities")]
    [InlineData("GET", "/api/activities/" + Id)]
    [InlineData("GET", "/api/ingestion/uploads")]
    [InlineData("POST", Upload)]
    [InlineData("POST", "/api/activities")]
    [InlineData("DELETE", "/api/activities/" + Id)]
    [InlineData("HEAD", "/api/activities")]
    public async Task WithoutASession_ProtectedRoutesAnswer401_WithAnEmptyBody_NeverARedirect_AndNoBackendIsContacted(string method, string path)
    {
        await using var scenario = await Scenario.StartAsync();
        var content = method is "POST" ? new StringContent("x") : null;

        using var response = await scenario.Raw.SendAsync(Request(new HttpMethod(method), path, csrf: true, content: content));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync());
        scenario.AssertNoBackendReached();
    }

    [Theory]
    [InlineData("metrica.session=nonexistent-0123456789012345678901234567890123")]
    [InlineData("metrica.session=")]
    [InlineData("metrica.session=%00%00")]
    [InlineData("other=1")]
    public async Task WithAnUnknownOrMalformedSessionCookie_ProtectedRoutesAnswer401(string cookie)
    {
        await using var scenario = await Scenario.StartAsync();

        using var response = await scenario.Raw.SendAsync(Request(HttpMethod.Get, "/api/activities", cookie));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(response.Headers.Location);
        scenario.AssertNoBackendReached();
    }

    [Fact]
    public async Task AfterLogout_TheOldCookieNoLongerOpensTheProtectedRoutes()
    {
        await using var scenario = await Scenario.StartAsync();
        var cookie = await scenario.SignInAsync();

        using var logout = await scenario.Raw.SendAsync(Request(HttpMethod.Post, "/api/bff/logout", cookie, csrf: true));
        using var response = await scenario.Raw.SendAsync(Request(HttpMethod.Get, "/api/activities", cookie));

        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        scenario.AssertNoBackendReached();
    }

    [Fact]
    public async Task ARouteAddedByConfigurationWithoutAPolicy_IsStillClosedWithoutASession()
    {
        // Difesa in profondita': la trasformazione del codice vale per ogni rotta che non sia identity, anche se qualcuno
        // dimentica AuthorizationPolicy nel file di configurazione.
        var settings = new Dictionary<string, string?>
        {
            ["ReverseProxy:Routes:extra:ClusterId"] = "ingestion",
            ["ReverseProxy:Routes:extra:Match:Path"] = "/api/extra/{**remainder}",
            ["ReverseProxy:Routes:extra:Transforms:0:PathRemovePrefix"] = "/api/extra",
        };
        await using var scenario = await Scenario.StartAsync(settings);
        var cookie = await scenario.SignInAsync();

        using var anonymous = await scenario.Raw.SendAsync(Request(HttpMethod.Get, "/api/extra/uploads"));
        using var withSession = await scenario.Raw.SendAsync(Request(HttpMethod.Get, "/api/extra/uploads", cookie));

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.OK, withSession.StatusCode);
        var received = Assert.Single(scenario.Ingestion.Requests);
        Assert.Equal("Bearer " + scenario.Provider.LastAccessToken, received.Header("Authorization"));
        Assert.False(received.HasHeader("Cookie"));
    }

    [Theory]
    [InlineData("GET", "/api/analytics/profile")]
    [InlineData("PUT", "/api/analytics/profile")]
    [InlineData("GET", "/api/analytics/activities/" + Id + "/metrics")]
    public async Task WithoutASession_TheAnalyticsRouteAnswers401_AndNoBackendIsContacted(string method, string path)
    {
        await using var scenario = await Scenario.StartAsync();
        var content = method is "PUT" ? new StringContent("{}") : null;

        using var response = await scenario.Raw.SendAsync(Request(new HttpMethod(method), path, csrf: true, content: content));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync());
        scenario.AssertNoBackendReached();
    }

    [Fact]
    public async Task WithASession_TheAnalyticsBackendReceivesTheGatewayBearer_AndNotTheClientCookie()
    {
        await using var scenario = await Scenario.StartAsync();
        var session = await scenario.SignInAsync();
        using var request = Request(HttpMethod.Get, "/api/analytics/profile", $"{session}; tracking=abc", csrf: true);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer token-ostile-del-client");

        using var response = await scenario.Raw.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var received = scenario.AssertReachedOnly(scenario.Analytics);
        Assert.Equal("Bearer " + scenario.Provider.LastAccessToken, received.Header("Authorization"));
        Assert.Single(received.Headers, h => h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase));
        Assert.False(received.HasHeader("Cookie"));
        Assert.DoesNotContain("token-ostile-del-client", string.Join('\n', received.Headers.Select(h => h.Key + ": " + h.Value)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("GET", "/api/training-plan/plans")]
    [InlineData("PUT", "/api/training-plan/plans/" + Id)]
    public async Task WithoutASession_TheTrainingPlanRouteAnswers401_AndNoBackendIsContacted(string method, string path)
    {
        await using var scenario = await Scenario.StartAsync();
        var content = method is "PUT" ? new StringContent("{}") : null;

        using var response = await scenario.Raw.SendAsync(Request(new HttpMethod(method), path, csrf: true, content: content));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync());
        scenario.AssertNoBackendReached();
    }

    [Fact]
    public async Task WithASession_TheTrainingPlanBackendReceivesTheGatewayBearer_AndNotTheClientCookie()
    {
        await using var scenario = await Scenario.StartAsync();
        var session = await scenario.SignInAsync();
        using var request = Request(HttpMethod.Get, "/api/training-plan/plans", $"{session}; tracking=abc", csrf: true);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer token-ostile-del-client");

        using var response = await scenario.Raw.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var received = scenario.AssertReachedOnly(scenario.TrainingPlan);
        Assert.Equal("Bearer " + scenario.Provider.LastAccessToken, received.Header("Authorization"));
        Assert.Single(received.Headers, h => h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase));
        Assert.False(received.HasHeader("Cookie"));
        Assert.DoesNotContain("token-ostile-del-client", string.Join('\n', received.Headers.Select(h => h.Key + ": " + h.Value)), StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------------------------- con la sessione: ingestion e activities

    [Theory]
    [InlineData("GET", "/api/activities", false)]
    [InlineData("GET", "/api/activities/" + Id, false)]
    [InlineData("POST", Upload, true)]
    [InlineData("DELETE", "/api/activities/" + Id, false)]
    public async Task WithASession_TheBackendReceivesTheGatewayBearer_AndNeitherTheClientCookieNorTheClientAuthorization(
        string method, string path, bool toIngestion)
    {
        await using var scenario = await Scenario.StartAsync();
        var session = await scenario.SignInAsync();
        using var request = Request(
            new HttpMethod(method), path, $"{session}; tracking=abc; theme=dark", csrf: true, content: method == "POST" ? new StringContent("x") : null);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer token-ostile-del-client");
        request.Headers.TryAddWithoutValidation("Proxy-Authorization", "Basic xxx");

        using var response = await scenario.Raw.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var received = scenario.AssertReachedOnly(toIngestion ? scenario.Ingestion : scenario.Activities);
        Assert.Equal("Bearer " + scenario.Provider.LastAccessToken, received.Header("Authorization"));
        Assert.Single(received.Headers, h => h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase));
        Assert.False(received.HasHeader("Cookie"), "nessun cookie del client deve arrivare ai servizi");
        Assert.False(received.HasHeader("Proxy-Authorization"));
        var everything = string.Join('\n', received.Headers.Select(h => h.Key + ": " + h.Value));
        Assert.DoesNotContain("token-ostile-del-client", everything, StringComparison.Ordinal);
        Assert.DoesNotContain(SessionId(session), everything, StringComparison.Ordinal);
        Assert.DoesNotContain("tracking=abc", everything, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SeveralCookieHeaders_AndAMultiValuedAuthorization_AreAllDiscarded()
    {
        await using var scenario = await Scenario.StartAsync();
        var session = await scenario.SignInAsync();

        // Su socket grezzo: HttpClient unirebbe le intestazioni ripetute.
        var response = await RawHttp.SendAsync(
            scenario.Host.Address,
            $"GET /api/activities HTTP/1.1\r\nHost: gateway\r\nCookie: {session}\r\nCookie: second=2\r\nCookie2: third=3\r\n" +
            "Authorization: Bearer uno\r\nAuthorization: Bearer due\r\nConnection: close\r\n");

        Assert.StartsWith("HTTP/1.1 200", RawHttp.StatusLine(response), StringComparison.Ordinal);
        var received = scenario.AssertReachedOnly(scenario.Activities);
        Assert.False(received.HasHeader("Cookie"));
        Assert.False(received.HasHeader("Cookie2"));
        Assert.Equal("Bearer " + scenario.Provider.LastAccessToken, Assert.Single(received.Headers, h => h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)).Value);
    }

    [Fact]
    public async Task HostileIdentityHeadersAndUserId_NeverArrive_EvenWithAValidSession()
    {
        await using var scenario = await Scenario.StartAsync();
        var session = await scenario.SignInAsync();
        using var request = Request(HttpMethod.Get, "/api/activities?userId=11111111-1111-1111-1111-111111111111&sport=run", session);
        request.Headers.TryAddWithoutValidation("X-User-Id", "11111111-1111-1111-1111-111111111111");
        request.Headers.TryAddWithoutValidation("X-Forwarded-User", "admin");

        using var response = await scenario.Raw.SendAsync(request);

        var received = scenario.AssertReachedOnly(scenario.Activities);
        Assert.Equal("/activities?sport=run", received.RawTarget);
        Assert.False(received.HasHeader("X-User-Id"));
        Assert.False(received.HasHeader("X-Forwarded-User"));
        Assert.Equal("Bearer " + scenario.Provider.LastAccessToken, received.Header("Authorization"));
    }

    [Fact]
    public async Task AnExpiringAccessToken_IsRenewedBeforeTheCallReachesTheBackend()
    {
        var clock = new ManualTimeProvider();
        await using var scenario = await Scenario.StartAsync(clock: clock);
        using var first = await scenario.Client.GetAsync("/api/activities");
        var initial = scenario.Provider.LastAccessToken;

        clock.Advance(TimeSpan.FromSeconds(250)); // restano 50 s < 60 s di anticipo
        using var second = await scenario.Client.GetAsync("/api/activities");

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(1, scenario.Provider.RefreshExchanges);
        Assert.NotEqual(initial, scenario.Provider.LastAccessToken);
        var requests = scenario.Activities.Requests;
        Assert.Equal("Bearer " + initial, requests[0].Header("Authorization"));
        Assert.Equal("Bearer " + scenario.Provider.LastAccessToken, requests[1].Header("Authorization"));
    }

    [Fact]
    public async Task ARejectedRenewal_Answers401_AndTheBackendIsNotContacted()
    {
        var clock = new ManualTimeProvider();
        await using var scenario = await Scenario.StartAsync(clock: clock);
        using var first = await scenario.Client.GetAsync("/api/activities");
        scenario.Provider.RejectRefresh = true;
        clock.Advance(TimeSpan.FromSeconds(250));

        using var second = await scenario.Client.GetAsync("/api/activities");
        using var third = await scenario.Client.GetAsync("/api/activities");

        Assert.Equal(HttpStatusCode.Unauthorized, second.StatusCode);
        Assert.Equal(string.Empty, await second.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, third.StatusCode); // la sessione e' stata rimossa
        Assert.Single(scenario.Activities.Requests);
    }

    [Fact]
    public async Task ASessionExpiringDuringAnUpload_LetsTheRunningUploadFinish_AndTheNextRequestGets401()
    {
        var clock = new ManualTimeProvider();
        await using var scenario = await Scenario.StartAsync(clock: clock);
        await scenario.SignInAsync();
        var expired = false;
        HttpStatusCode? next = null;
        using var content = new GeneratedContent(MiB, async _ =>
        {
            if (expired)
            {
                return;
            }

            expired = true;
            // La richiesta e' gia' passata dal gateway (autorizzata, token aggiunto) solo quando il backend ha ricevuto i primi byte.
            await Eventually.AssertAsync(
                () => scenario.Ingestion.Requests.Count == 1 && scenario.Ingestion.Requests[0].BodyBytes > 0,
                TimeSpan.FromSeconds(10),
                "il backend non ha ricevuto l'inizio dell'upload");
            clock.Advance(TimeSpan.FromDays(15)); // oltre la scadenza assoluta della sessione (14 giorni)
            using var other = await scenario.Client.GetAsync("/api/activities");
            next = other.StatusCode;
        }, blockSize: 256 * 1024);

        using var response = await scenario.Client.PostAsync(Upload, content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var received = Assert.Single(scenario.Ingestion.Requests);
        Assert.True(received.BodyCompleted);
        Assert.Equal(MiB, received.BodyBytes);
        Assert.Equal(HttpStatusCode.Unauthorized, next);
        Assert.Empty(scenario.Activities.Requests);
        using var again = await scenario.Client.PostAsync(Upload, new StringContent("y"));
        Assert.Equal(HttpStatusCode.Unauthorized, again.StatusCode);
        Assert.Single(scenario.Ingestion.Requests);
    }

    // ---------------------------------------------------------------------------------- identity

    [Fact]
    public async Task Identity_IsReachableWithoutASession_WithThePrefixRemoved_AndNoTokenAdded()
    {
        await using var scenario = await Scenario.StartAsync();

        using var response = await scenario.Raw.SendAsync(Request(HttpMethod.Get, "/api/identity/.well-known/jwks?x=1"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var received = scenario.AssertReachedOnly(scenario.Identity);
        Assert.Equal("/.well-known/jwks?x=1", received.RawTarget);
        Assert.False(received.HasHeader("Authorization"));
        Assert.False(received.HasHeader("Cookie"));
    }

    [Fact]
    public async Task Identity_ReceivesOnlyItsOwnCookies_AndNeverTheSessionOrTheAuthorizationOfTheClient()
    {
        await using var scenario = await Scenario.StartAsync();
        var session = await scenario.SignInAsync();
        var cookies = string.Join("; ",
            session,
            "metrica.identity=a=b==",
            ".AspNetCore.Correlation.oidc.AbCd=oidc-corr",
            ".AspNetCore.OpenIdConnect.Nonce.Zz=oidc-nonce",
            "metrica.external=ext",
            "metrica.identity2=no",
            "xmetrica.identity=no",
            "Metrica.Identity=no",
            ".AspNetCore.Correlation.Strava.Q1w2=strava-corr",
            ".AspNetCore.Correlation.StravaX.Q1w2=no",
            "tracking=no");
        using var request = Request(HttpMethod.Post, "/api/identity/account/login", cookies, csrf: true, content: new StringContent("{}"));
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer token-ostile-del-client");

        using var response = await scenario.Raw.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var received = scenario.AssertReachedOnly(scenario.Identity);
        Assert.Equal(
            "metrica.identity=a=b==; metrica.external=ext; .AspNetCore.Correlation.Strava.Q1w2=strava-corr",
            received.Header("Cookie"));
        Assert.False(received.HasHeader("Authorization"));
        var everything = string.Join('\n', received.Headers.Select(h => h.Key + ": " + h.Value));
        Assert.DoesNotContain(SessionId(session), everything, StringComparison.Ordinal);
        Assert.DoesNotContain("oidc-corr", everything, StringComparison.Ordinal);
        Assert.DoesNotContain("oidc-nonce", everything, StringComparison.Ordinal);
        Assert.DoesNotContain("token-ostile-del-client", everything, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Identity_WithoutAnyOwnCookie_ReceivesNoCookieHeaderAtAll()
    {
        await using var scenario = await Scenario.StartAsync();
        var session = await scenario.SignInAsync();

        using var response = await scenario.Raw.SendAsync(Request(HttpMethod.Get, "/api/identity/account/me", $"{session}; tracking=1"));

        var received = scenario.AssertReachedOnly(scenario.Identity);
        Assert.False(received.HasHeader("Cookie"));
        Assert.False(received.HasHeader("Authorization"));
    }

    [Fact]
    public async Task Identity_WithASession_DoesNotGetTheBearerEither()
    {
        await using var scenario = await Scenario.StartAsync();
        var session = await scenario.SignInAsync();

        using var response = await scenario.Raw.SendAsync(Request(HttpMethod.Get, "/api/identity/account/me", session));

        Assert.False(scenario.AssertReachedOnly(scenario.Identity).HasHeader("Authorization"));
    }

    [Fact]
    public async Task Identity_NeverReceivesTheForwardedForOfTheClient_OnlyTheOneSetByTheGateway()
    {
        await using var scenario = await Scenario.StartAsync();
        using var request = Request(HttpMethod.Get, "/api/identity/account/me");
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", ["6.6.6.6", "7.7.7.7, 8.8.8.8"]);
        request.Headers.TryAddWithoutValidation("X-Forwarded-Host", "evil.example");
        request.Headers.TryAddWithoutValidation("Forwarded", "for=9.9.9.9");

        using var response = await scenario.Raw.SendAsync(request);

        var received = scenario.AssertReachedOnly(scenario.Identity);
        Assert.Equal("127.0.0.1", Assert.Single(received.Headers, h => h.Key.Equals("X-Forwarded-For", StringComparison.OrdinalIgnoreCase)).Value);
        Assert.DoesNotContain("evil.example", received.Header("X-Forwarded-Host"), StringComparison.Ordinal);
        Assert.DoesNotContain(received.Headers, h => h.Value.Contains("6.6.6.6", StringComparison.Ordinal) || h.Value.Contains("9.9.9.9", StringComparison.Ordinal));
    }

    [Fact]
    public async Task IdentityResponses_PassThroughUnchanged_IncludingSetCookie()
    {
        await using var scenario = await Scenario.StartAsync(identityRespond: (context, _) =>
        {
            context.Response.StatusCode = 204;
            context.Response.Headers.SetCookie = new Microsoft.Extensions.Primitives.StringValues("metrica.identity=valore; path=/; httponly; samesite=lax");
            return Task.CompletedTask;
        });

        using var response = await scenario.Raw.SendAsync(Request(HttpMethod.Post, "/api/identity/account/login", csrf: true, content: new StringContent("{}")));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Contains("metrica.identity=valore; path=/; httponly; samesite=lax", response.Headers.GetValues("Set-Cookie"));
    }

    // ---------------------------------------------------------------------------------- log

    [Fact]
    public async Task Logs_NeverContainTheSessionIdTheAccessTokenOrTheClientCredentials()
    {
        var logs = new InMemoryLoggerProvider();
        var settings = new Dictionary<string, string?> { ["Logging:LogLevel:Default"] = "Trace" };
        await using var scenario = await Scenario.StartAsync(settings, logs, ingestionAddress: ClosedPort.Address());
        var session = await scenario.SignInAsync();

        using var ok = await scenario.Raw.SendAsync(Request(HttpMethod.Get, "/api/activities?note=riservato", $"{session}; tracking=cookie-del-client"));
        using var down = await scenario.Raw.SendAsync(Request(HttpMethod.Post, Upload, session, csrf: true, content: new StringContent("x")));
        using var anonymous = await scenario.Raw.SendAsync(Request(HttpMethod.Get, "/api/activities"));
        using var noCsrf = await scenario.Raw.SendAsync(Request(HttpMethod.Post, "/api/identity/account/login", $"{session}; tracking=cookie-del-client", content: new StringContent("{}")));
        using var again = await scenario.Raw.SendAsync(Request(HttpMethod.Get, "/api/activities", session));

        Assert.NotEmpty(logs.Entries);
        var secrets = new List<string>(scenario.Provider.IssuedTokens) { SessionId(session), "cookie-del-client", FakeOidcProvider.ClientSecret, "riservato" };
        var offending = logs.Entries.Where(e => secrets.Any(s => e.Contains(s, StringComparison.Ordinal))).ToList();
        Assert.True(offending.Count == 0, "log con dati sensibili: " + string.Join(" | ", offending));
        Assert.DoesNotContain(logs.Entries, e => e.Contains("Bearer ", StringComparison.OrdinalIgnoreCase));
    }
}
