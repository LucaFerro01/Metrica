using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Metrica.Gateway.Tests;

/// <summary>
/// BFF del gateway (T08: REQ-005, REQ-018, REQ-019, REQ-020, REQ-026; DEC-002, DEC-017, DEC-019): login OIDC come client
/// riservato contro un provider finto in processo, sessione sul server con cookie opaco, rinnovo con una sola richiesta per
/// sessione, uscita con revoca. Gateway vero su Kestrel; nessun Docker.
/// </summary>
[Trait("Category", "Bff")]
public sealed class BffTests
{
    private static readonly Regex Base64Url43 = new("^[A-Za-z0-9_-]{43}$");

    internal static async Task<string> TokenAsync(HttpClient client, string address, string cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address + "/__test/token");
        request.Headers.TryAddWithoutValidation("Cookie", $"metrica.session={cookie}");
        using var response = await client.SendAsync(request);
        return response.StatusCode == HttpStatusCode.OK ? await response.Content.ReadAsStringAsync() : $"HTTP {(int)response.StatusCode}";
    }

    internal static HttpClient RawClient() => new(new SocketsHttpHandler { UseProxy = false, UseCookies = false });

    [Fact]
    public async Task Login_CompletesTheFlow_WithAnOpaqueHttpOnlyLaxCookie_AndNoTokenInAnyResponse()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();

        var login = await browser.LoginAsync(next: "/activities?sport=run");

        Assert.Equal(302, login.Callback.StatusCode);
        Assert.Equal("/activities?sport=run", login.Callback.Location);

        var session = Assert.Single(login.Callback.SetCookies, c => c.Name == "metrica.session");
        Assert.Matches(Base64Url43, session.Value); // 256 bit casuali, nient'altro
        Assert.True(session.HasFlag("httponly"));
        Assert.Equal("lax", session.Attribute("samesite")?.ToLowerInvariant());
        Assert.False(session.HasFlag("secure")); // richiesta http, nessun X-Forwarded-Proto

        // Il provider ha visto un client riservato con PKCE e il secret; un solo scambio, un solo authorize.
        var authorize = Assert.Single(harness.Provider.AuthorizeRequests);
        Assert.Equal("code", authorize["response_type"]);
        Assert.Contains(authorize["response_mode"], new string?[] { null, "query" }); // "query" e' il valore predefinito: puo' non comparire
        Assert.Equal("S256", authorize["code_challenge_method"]);
        Assert.Equal("openid profile offline_access activities ingestion analytics training-plan", authorize["scope"]);
        Assert.Equal(FakeOidcProvider.ClientId, authorize["client_id"]);
        var exchange = Assert.Single(harness.Provider.TokenRequests);
        Assert.Equal(FakeOidcProvider.ClientSecret, exchange["client_secret"]); // il secret parte, ma solo verso il provider
        Assert.Equal(1, harness.Provider.CodeExchanges);
        Assert.Equal("https", exchange.ForwardedProto); // DEC-022: il canale interno http si dichiara sicuro

        // Nessun token (ne' il codice, ne' lo state) in nessuna risposta del gateway: intestazioni, corpo, Set-Cookie.
        var state = Regex.Match(login.CallbackPathAndQuery, "state=([^&]+)").Groups[1].Value;
        var code = Regex.Match(login.CallbackPathAndQuery, "code=([^&]+)").Groups[1].Value;
        Assert.NotEmpty(harness.Provider.IssuedTokens);
        foreach (var text in browser.GatewayTexts)
        {
            foreach (var token in harness.Provider.IssuedTokens)
            {
                Assert.DoesNotContain(token, text, StringComparison.Ordinal);
            }

            Assert.DoesNotContain(FakeOidcProvider.ClientSecret, text, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(code, login.Callback.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain(Uri.UnescapeDataString(state), login.Callback.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Login_BehindHttpsProxy_SetsSecureOnTheSessionCorrelationAndNonceCookies()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();

        var login = await browser.LoginAsync(forwardedProto: "https");

        Assert.True(Assert.Single(login.Callback.SetCookies, c => c.Name == "metrica.session").HasFlag("secure"));
        Assert.All(login.Start.SetCookies, c => Assert.True(c.HasFlag("secure"), $"{c.Name} dovrebbe essere Secure"));
        Assert.NotEmpty(login.Start.SetCookies);
    }

    [Fact]
    public async Task CorrelationAndNonceCookies_AreSameSiteLax_AndHttpOnly()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();

        var start = await browser.GatewayAsync(HttpMethod.Get, "/api/bff/login");

        var correlation = Assert.Single(start.SetCookies, c => c.Name.StartsWith(".AspNetCore.Correlation.", StringComparison.Ordinal));
        var nonce = Assert.Single(start.SetCookies, c => c.Name.StartsWith(".AspNetCore.OpenIdConnect.Nonce.", StringComparison.Ordinal));
        foreach (var cookie in new[] { correlation, nonce })
        {
            Assert.Equal("lax", cookie.Attribute("samesite")?.ToLowerInvariant());
            Assert.True(cookie.HasFlag("httponly"));
            Assert.False(cookie.HasFlag("secure")); // SameAsRequest: richiesta http
        }
    }

    [Fact]
    public async Task RedirectUri_IsThePublicOriginPlusCallbackPath_EvenWhenTheRequestArrivesWithAnotherHost()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();

        var login = await browser.LoginAsync(host: "evil.example");

        Assert.Equal(302, login.Callback.StatusCode);
        var expected = BffHarness.PublicOrigin + "/api/bff/signin-oidc";
        Assert.Equal(expected, Assert.Single(harness.Provider.AuthorizeRequests)["redirect_uri"]);
        Assert.Equal(expected, Assert.Single(harness.Provider.TokenRequests)["redirect_uri"]);
        // Endpoint di autorizzazione pubblico = issuer + /connect/authorize; mai l'host della richiesta.
        Assert.StartsWith(harness.Provider.Issuer + "/connect/authorize?", login.Start.Location, StringComparison.Ordinal);
        Assert.DoesNotContain("evil.example", login.Start.AllText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("//evil.example")]
    [InlineData("/\\evil.example")]
    [InlineData("/\t/evil.example")]
    [InlineData("evil.example/x")]
    [InlineData("javascript:alert(1)")]
    public async Task Login_WithANonLocalNext_IsRejected_WithoutContactingTheProvider(string next)
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();

        var reply = await browser.GatewayAsync(HttpMethod.Get, "/api/bff/login?next=" + Uri.EscapeDataString(next));

        Assert.Equal(400, reply.StatusCode);
        Assert.Null(reply.Location);
        Assert.Empty(reply.SetCookies);
        Assert.Empty(harness.Provider.AuthorizeRequests);
        Assert.Contains("urn:metrica:problem:invalid-next", reply.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Login_WithoutNext_ReturnsToTheRoot()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();

        var login = await browser.LoginAsync();

        Assert.Equal("/", login.Callback.Location);
    }

    [Fact]
    public async Task Session_WithoutCookie_OrWithAnUnknownOne_Is401WithAnEmptyBody()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();

        var none = await browser.GatewayAsync(HttpMethod.Get, "/api/bff/session");
        var garbage = await browser.GatewayAsync(HttpMethod.Get, "/api/bff/session", cookies: new Dictionary<string, string> { ["metrica.session"] = "non-un-id" });
        var forged = await browser.GatewayAsync(HttpMethod.Get, "/api/bff/session", cookies: new Dictionary<string, string> { ["metrica.session"] = new string('A', 43) });

        foreach (var reply in new[] { none, garbage, forged })
        {
            Assert.Equal(401, reply.StatusCode);
            Assert.Equal(string.Empty, reply.Body);
        }
    }

    [Fact]
    public async Task Session_AfterLogin_ReturnsOnlyUserIdAndDisplayName()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();
        await browser.LoginAsync();

        var reply = await browser.GatewayAsync(HttpMethod.Get, "/api/bff/session");

        Assert.Equal(200, reply.StatusCode);
        using var document = JsonDocument.Parse(reply.Body);
        var properties = document.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["displayName", "userId"], properties);
        Assert.Equal(harness.Provider.UserId.ToString(), document.RootElement.GetProperty("userId").GetString());
        Assert.Equal("Mario Rossi", document.RootElement.GetProperty("displayName").GetString());
        foreach (var token in harness.Provider.IssuedTokens)
        {
            Assert.DoesNotContain(token, reply.AllText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ProviderError_OnTheReturn_RedirectsToTheRoot_WithoutASession()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();
        var start = await browser.GatewayAsync(HttpMethod.Get, "/api/bff/login");
        Assert.Equal(302, start.StatusCode);

        var back = await browser.GatewayAsync(HttpMethod.Get, "/api/bff/signin-oidc?error=access_denied&state=x");
        var session = await browser.GatewayAsync(HttpMethod.Get, "/api/bff/session");

        Assert.Equal(302, back.StatusCode);
        Assert.Equal("/", back.Location);
        Assert.Equal(401, session.StatusCode);
    }

    [Fact]
    public async Task ReplayedReturn_DoesNotCreateAnotherSession()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();
        var login = await browser.LoginAsync();
        using var second = harness.NewBrowser(); // un altro browser senza cookie di correlazione

        var replay = await second.GatewayAsync(HttpMethod.Get, login.CallbackPathAndQuery);
        var session = await second.GatewayAsync(HttpMethod.Get, "/api/bff/session");

        Assert.Equal("/", replay.Location);
        Assert.DoesNotContain(replay.SetCookies, c => c.Name == "metrica.session");
        Assert.Equal(401, session.StatusCode);
        Assert.Equal(1, harness.Provider.CodeExchanges);
    }

    [Fact]
    public async Task TokenInsideTheLeadWindow_IsRenewedOnce_EvenWithTwentyConcurrentRequests()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();
        await browser.LoginAsync();
        var cookie = browser.CookieValue("metrica.session")!;
        using var client = RawClient();

        var before = await TokenAsync(client, harness.Address, cookie);
        Assert.Equal(0, harness.Provider.RefreshExchanges); // token valido e fuori dalla finestra: nessun rinnovo

        harness.Provider.RefreshDelay = TimeSpan.FromMilliseconds(300); // finestra larga in cui le richieste si sovrapporrebbero
        harness.Clock.Advance(TimeSpan.FromSeconds(250)); // restano 50 s < 60 s di anticipo
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => TokenAsync(client, harness.Address, cookie)));

        Assert.Equal(1, harness.Provider.RefreshExchanges);
        Assert.Single(harness.Provider.TokenRequests, r => r["grant_type"] == "refresh_token");
        var renewed = Assert.Single(results.Distinct());
        Assert.NotEqual(before, renewed);
        Assert.StartsWith("ey", renewed, StringComparison.Ordinal);
        Assert.All(harness.Provider.TokenRequests.Where(r => r["grant_type"] == "refresh_token"), r => Assert.Equal("https", r.ForwardedProto));

        // Il nuovo token e' valido: nessun altro scambio finche' non rientra nella finestra.
        Assert.Equal(renewed, await TokenAsync(client, harness.Address, cookie));
        Assert.Equal(1, harness.Provider.RefreshExchanges);
    }

    [Fact]
    public async Task RejectedRenewal_RemovesTheSession_AndTheNextRequestsAre401()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();
        await browser.LoginAsync();
        var cookie = browser.CookieValue("metrica.session")!;
        using var client = RawClient();
        harness.Provider.RejectRefresh = true;
        harness.Clock.Advance(TimeSpan.FromSeconds(280));

        var token = await TokenAsync(client, harness.Address, cookie);
        var session = await browser.GatewayAsync(HttpMethod.Get, "/api/bff/session");
        var again = await TokenAsync(client, harness.Address, cookie);

        Assert.Equal("HTTP 401", token);
        Assert.Equal(401, session.StatusCode);
        Assert.Equal("HTTP 401", again);
    }

    [Fact]
    public async Task Logout_RevokesTheLatestRefreshToken_RemovesTheSession_AndClearsTheCookie()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();
        await browser.LoginAsync();
        var cookie = browser.CookieValue("metrica.session")!;
        using var client = RawClient();
        harness.Clock.Advance(TimeSpan.FromSeconds(250));
        await TokenAsync(client, harness.Address, cookie); // rinnovo: il refresh token da revocare e' il secondo
        var latest = harness.Provider.LastRefreshToken;

        var logout = await browser.GatewayAsync(HttpMethod.Post, "/api/bff/logout");
        var session = await browser.GatewayAsync(HttpMethod.Get, "/api/bff/session");
        var withOldCookie = await browser.GatewayAsync(HttpMethod.Get, "/api/bff/session", cookies: new Dictionary<string, string> { ["metrica.session"] = cookie });

        Assert.Equal(204, logout.StatusCode);
        Assert.Contains(logout.SetCookies, c => c.Name == "metrica.session" && c.IsDeletion);
        var revocation = Assert.Single(harness.Provider.RevocationRequests);
        Assert.Equal(latest, revocation["token"]);
        Assert.Equal("refresh_token", revocation["token_type_hint"]);
        Assert.Equal(FakeOidcProvider.ClientId, revocation["client_id"]);
        Assert.Equal(FakeOidcProvider.ClientSecret, revocation["client_secret"]);
        Assert.Equal("https", revocation.ForwardedProto);
        Assert.Equal(401, session.StatusCode);
        Assert.Equal(401, withOldCookie.StatusCode); // l'identificativo non vale piu' nemmeno se il client lo conserva
        Assert.Equal("HTTP 401", await TokenAsync(client, harness.Address, cookie));
    }

    [Fact]
    public async Task Logout_WhenRevocationFails_StillRemovesTheSession_AndLogsNothingSensitive()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();
        await browser.LoginAsync();
        harness.Provider.FailRevocation = true;

        var logout = await browser.GatewayAsync(HttpMethod.Post, "/api/bff/logout");
        var session = await browser.GatewayAsync(HttpMethod.Get, "/api/bff/session");

        Assert.Equal(204, logout.StatusCode);
        Assert.Equal(401, session.StatusCode);
        Assert.Single(harness.Provider.RevocationRequests);
        Assert.Contains(harness.Logs.Entries, e => e.Contains("Revoca del refresh token non riuscita", StringComparison.Ordinal));
        AssertNothingSensitive(harness);
    }

    [Fact]
    public async Task Logout_WithoutASession_Is204_AndDoesNotCallTheProvider()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();

        var logout = await browser.GatewayAsync(HttpMethod.Post, "/api/bff/logout");

        Assert.Equal(204, logout.StatusCode);
        Assert.Empty(harness.Provider.RevocationRequests);
    }

    [Fact]
    public async Task Session_HasAnAbsoluteLifetime_FromTheLogin()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();
        await browser.LoginAsync();
        var cookie = browser.CookieValue("metrica.session")!;
        using var client = RawClient();

        harness.Clock.Advance(TimeSpan.FromDays(14) - TimeSpan.FromMinutes(1));
        var before = await browser.GatewayAsync(HttpMethod.Get, "/api/bff/session");
        harness.Clock.Advance(TimeSpan.FromMinutes(2));
        var after = await browser.GatewayAsync(HttpMethod.Get, "/api/bff/session");
        var token = await TokenAsync(client, harness.Address, cookie);

        Assert.Equal(200, before.StatusCode);
        Assert.Equal(401, after.StatusCode);
        Assert.Equal("HTTP 401", token);
        Assert.Equal(0, harness.Provider.RefreshExchanges); // non si rinnova una sessione scaduta in modo assoluto
    }

    [Fact]
    public async Task SessionCountIsBounded_AndTheOldestSessionsAreEvicted()
    {
        await using var harness = await BffHarness.StartAsync(new Dictionary<string, string?> { ["Bff:Session:MaxSessions"] = "3" });
        var browsers = new List<TestBrowser>();
        try
        {
            for (var i = 0; i < 4; i++)
            {
                var browser = harness.NewBrowser();
                browsers.Add(browser);
                await browser.LoginAsync();
                harness.Clock.Advance(TimeSpan.FromSeconds(1));
            }

            var statuses = new List<int>();
            foreach (var browser in browsers)
            {
                statuses.Add((await browser.GatewayAsync(HttpMethod.Get, "/api/bff/session")).StatusCode);
            }

            Assert.Equal([401, 200, 200, 200], statuses);
        }
        finally
        {
            browsers.ForEach(b => b.Dispose());
        }
    }

    [Theory]
    [InlineData("Bff:PublicOrigin", "non-un-url", "Bff:PublicOrigin")]
    [InlineData("Bff:PublicOrigin", "http://localhost:5173/con/percorso", "Bff:PublicOrigin")]
    [InlineData("Bff:ClientId", "", "Bff:ClientId")]
    [InlineData("Bff:ClientSecret", "", "Bff:ClientSecret")]
    [InlineData("Bff:Session:AbsoluteDays", "0", "Bff:Session:AbsoluteDays")]
    [InlineData("Bff:Session:RefreshLeadSeconds", "-1", "Bff:Session:RefreshLeadSeconds")]
    [InlineData("Bff:Session:MaxSessions", "0", "Bff:Session:MaxSessions")]
    [InlineData("Bff:Session:RefreshRetrySeconds", "301", "Bff:Session:RefreshRetrySeconds")]
    [InlineData("Bff:Session:RefreshRetrySeconds", "-1", "Bff:Session:RefreshRetrySeconds")]
    [InlineData("Bff:Session:MaxSessions", "molte", "MaxSessions")]
    [InlineData("Bff:Session:Refuso", "1", "Refuso")]
    [InlineData("Bff:ClientSecrett", "x", "ClientSecrett")]
    [InlineData("Auth:Issuer", "", "Auth:Issuer")]
    [InlineData("Auth:BackchannelAddress", "non-un-url", "Auth:BackchannelAddress")]
    [InlineData("Auth:Refuso", "x", "Refuso")]
    public async Task InvalidConfiguration_FailsTheStartup_NamingTheKey_NeverTheSecret(string key, string value, string expectedInMessage)
    {
        const string distinctiveSecret = "S3GRETO-che-non-deve-comparire";
        var provider = await FakeOidcProvider.StartAsync();
        try
        {
            await using var host = new GatewayHost(settings: new Dictionary<string, string?>
            {
                ["Auth:Issuer"] = provider.Issuer,
                ["Auth:BackchannelAddress"] = provider.Origin,
                ["Bff:PublicOrigin"] = BffHarness.PublicOrigin,
                ["Bff:ClientId"] = FakeOidcProvider.ClientId,
                ["Bff:ClientSecret"] = distinctiveSecret,
                [key] = value,
            });

            var failure = Assert.ThrowsAny<Exception>(() => host.StartAndGetAddresses());

            var message = Flatten(failure);
            Assert.Contains(expectedInMessage, message, StringComparison.Ordinal);
            Assert.DoesNotContain(distinctiveSecret, message, StringComparison.Ordinal);
        }
        finally
        {
            await provider.DisposeAsync();
        }
    }

    [Fact]
    public async Task OutsideDevelopment_WithoutBffAndAuth_TheStartupFails()
    {
        await using var host = new GatewayHost(environment: "Production");

        var failure = Assert.ThrowsAny<Exception>(() => host.StartAndGetAddresses());

        Assert.Contains("Bff", Flatten(failure), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OutsideDevelopment_AnUnsafeBackchannelAddress_FailsTheStartup_NamingTheKey()
    {
        await using var host = new GatewayHost(environment: "Production", settings: new Dictionary<string, string?>
        {
            ["Auth:Issuer"] = "https://metrica.example/api/identity",
            ["Auth:BackchannelAddress"] = "http://identity.interna.example:5083",
            ["Bff:PublicOrigin"] = "https://metrica.example",
            ["Bff:ClientId"] = "metrica-gateway",
            ["Bff:ClientSecret"] = "x",
        });

        var failure = Assert.ThrowsAny<Exception>(() => host.StartAndGetAddresses());

        Assert.Contains("Auth:BackchannelAddress", Flatten(failure), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OutsideDevelopment_AValidConfiguration_StartsTheGateway()
    {
        await using var provider = await FakeOidcProvider.StartAsync();
        await using var host = new GatewayHost(environment: "Production", settings: new Dictionary<string, string?>
        {
            ["Auth:Issuer"] = provider.Issuer,
            ["Auth:BackchannelAddress"] = provider.Origin, // http ma di loopback
            ["Bff:PublicOrigin"] = "https://metrica.example",
            ["Bff:ClientId"] = FakeOidcProvider.ClientId,
            ["Bff:ClientSecret"] = FakeOidcProvider.ClientSecret,
        });
        using var client = host.StartClient();

        using var response = await client.GetAsync("/api/bff/session");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Logs_NeverContainTokensCodesStatesSecretsOrTheSessionId_EvenAcrossFailures()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();
        using var client = RawClient();

        var login = await browser.LoginAsync();
        var cookie = browser.CookieValue("metrica.session")!;
        harness.Clock.Advance(TimeSpan.FromSeconds(250));
        await TokenAsync(client, harness.Address, cookie); // rinnovo riuscito
        harness.Provider.RejectRefresh = true;
        harness.Clock.Advance(TimeSpan.FromSeconds(300));
        await TokenAsync(client, harness.Address, cookie); // rinnovo rifiutato
        await browser.GatewayAsync(HttpMethod.Get, "/api/bff/signin-oidc?error=access_denied&state=XSTATEX&code=XCODEX");
        await browser.GatewayAsync(HttpMethod.Get, login.CallbackPathAndQuery); // ritorno ripetuto
        await browser.GatewayAsync(HttpMethod.Post, "/api/bff/logout");

        Assert.NotEmpty(harness.Logs.Entries); // il logger di prova funziona
        AssertNothingSensitive(harness, cookie, login.CallbackPathAndQuery);
    }

    private static void AssertNothingSensitive(BffHarness harness, string? sessionId = null, string? callbackQuery = null)
    {
        var secrets = new List<string>(harness.Provider.IssuedTokens) { FakeOidcProvider.ClientSecret, "XSTATEX", "XCODEX" };
        if (sessionId is not null)
        {
            secrets.Add(sessionId);
        }

        if (callbackQuery is not null)
        {
            secrets.Add(Uri.UnescapeDataString(Regex.Match(callbackQuery, "state=([^&]+)").Groups[1].Value));
            secrets.Add(Uri.UnescapeDataString(Regex.Match(callbackQuery, "code=([^&]+)").Groups[1].Value));
        }

        var offending = harness.Logs.Entries.Where(e => secrets.Any(s => s.Length > 0 && e.Contains(s, StringComparison.Ordinal))).ToList();
        Assert.True(offending.Count == 0, "log con dati sensibili: " + string.Join(" | ", offending));
    }

    private static string Flatten(Exception exception)
    {
        var parts = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            parts.Add(current.Message);
        }

        return string.Join(" / ", parts);
    }
}
