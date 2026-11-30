using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using static Metrica.Gateway.Tests.BffTests;

namespace Metrica.Gateway.Tests;

/// <summary>
/// T08, correzioni dopo la revisione: rinnovo e revoca indipendenti da <c>RequestAborted</c>, id_token difettosi, indisponibilita'
/// di identity, login ripetuto, attributi dei cookie, percorsi <c>next</c> insidiosi, riservatezza dei token negli oggetti.
/// </summary>
[Trait("Category", "Bff")]
public sealed class BffHardeningTests
{
    private static async Task<HttpResponseMessage> SendWithCookieAsync(HttpClient client, HttpMethod method, string url, string cookie, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("Cookie", $"metrica.session={cookie}");
        if (method == HttpMethod.Post)
        {
            request.Headers.TryAddWithoutValidation(TestHeaders.CsrfHeader, "1");
        }

        return await client.SendAsync(request, cancel);
    }

    private static int RefreshAttempts(BffHarness harness) => harness.Provider.TokenRequests.Count(r => r["grant_type"] == "refresh_token");

    // ---------------------------------------------------------------------------------- B1: abort della richiesta

    [Fact]
    public async Task RequestAbortedMidRenewal_StillStoresTheRotatedRefreshToken_AndTheNextRenewalWorks()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();
        await browser.LoginAsync();
        var cookie = browser.CookieValue("metrica.session")!;
        using var client = RawClient();
        var initial = await TokenAsync(client, harness.Address, cookie);
        harness.Provider.RefreshDelay = TimeSpan.FromMilliseconds(600);
        harness.Clock.Advance(TimeSpan.FromSeconds(250));

        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150)))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => SendWithCookieAsync(client, HttpMethod.Get, harness.Address + "/__test/token", cookie, cts.Token));
        }

        await Eventually.AssertAsync(() => harness.Provider.RefreshExchanges == 1, TimeSpan.FromSeconds(5), "il rinnovo abortito deve completarsi");
        var renewed = await TokenAsync(client, harness.Address, cookie); // attende il semaforo: il rinnovo salvato e' gia' qui
        Assert.StartsWith("ey", renewed, StringComparison.Ordinal);
        Assert.NotEqual(initial, renewed);
        Assert.Equal(1, harness.Provider.RefreshExchanges);

        // Il secondo rinnovo usa il refresh token RUOTATO: se non fosse stato salvato il provider leggerebbe un riuso.
        harness.Provider.RefreshDelay = TimeSpan.Zero;
        harness.Clock.Advance(TimeSpan.FromSeconds(250));
        var second = await TokenAsync(client, harness.Address, cookie);
        Assert.StartsWith("ey", second, StringComparison.Ordinal);
        Assert.NotEqual(renewed, second);
        Assert.Equal(2, harness.Provider.RefreshExchanges);
    }

    [Fact]
    public async Task RequestAbortedMidLogout_StillRemovesTheSession()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();
        await browser.LoginAsync();
        var cookie = browser.CookieValue("metrica.session")!;
        using var client = RawClient();
        harness.Provider.RevocationDelay = TimeSpan.FromMilliseconds(600);

        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150)))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => SendWithCookieAsync(client, HttpMethod.Post, harness.Address + "/api/bff/logout", cookie, cts.Token));
        }

        var removed = false;
        for (var i = 0; i < 100 && !removed; i++)
        {
            removed = (await browser.GatewayAsync(HttpMethod.Get, "/api/bff/session")).StatusCode == 401;
            if (!removed)
            {
                await Task.Delay(50);
            }
        }

        Assert.True(removed, "la sessione deve essere rimossa anche se il client abortisce a meta' logout");
        Assert.Single(harness.Provider.RevocationRequests);
    }

    // ---------------------------------------------------------------------------------- B2: id_token e state

    [Theory]
    [InlineData(IdTokenDefect.WrongAudience)]
    [InlineData(IdTokenDefect.WrongIssuer)]
    [InlineData(IdTokenDefect.SignedByOtherKey)]
    [InlineData(IdTokenDefect.Expired)]
    [InlineData(IdTokenDefect.WrongNonce)]
    [InlineData(IdTokenDefect.MissingNonce)]
    [InlineData(IdTokenDefect.NonUuidSubject)]
    public async Task DefectiveIdToken_EndsAtTheRoot_WithoutASession(IdTokenDefect defect)
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();
        harness.Provider.IdTokenDefect = defect;

        var login = await browser.LoginAsync(next: "/dopo-accesso");

        Assert.Equal(302, login.Callback.StatusCode);
        Assert.Equal("/", login.Callback.Location); // un accesso riuscito andrebbe a /dopo-accesso
        Assert.DoesNotContain(login.Callback.SetCookies, c => c.Name == "metrica.session" && !c.IsDeletion);
        Assert.Null(browser.CookieValue("metrica.session"));
        Assert.Equal(401, (await browser.GatewayAsync(HttpMethod.Get, "/api/bff/session")).StatusCode);
        Assert.Equal(1, harness.Provider.CodeExchanges); // il codice e' stato scambiato: il rifiuto viene dalla validazione dell'id_token
        Assert.Contains(harness.Logs.Entries, e => e.Contains("Accesso OIDC non riuscito", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("tampered")]
    [InlineData("missing")]
    public async Task TamperedOrMissingState_EndsAtTheRoot_WithoutRedeemingTheCode(string mode)
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();
        var start = await browser.GatewayAsync(HttpMethod.Get, "/api/bff/login?next=%2Fdopo-accesso");
        var authorize = await browser.ProviderAsync(start.Location!);
        var callback = new Uri(authorize.Location!).PathAndQuery;
        var state = Regex.Match(callback, "state=([^&]+)").Groups[1].Value;
        var forged = mode == "tampered"
            ? callback.Replace("state=" + state, "state=" + state[..^4] + (state.EndsWith("AAAA", StringComparison.Ordinal) ? "BBBB" : "AAAA"), StringComparison.Ordinal)
            : callback.Replace("&state=" + state, string.Empty, StringComparison.Ordinal);
        Assert.NotEqual(callback, forged);

        var reply = await browser.GatewayAsync(HttpMethod.Get, forged);

        Assert.Equal("/", reply.Location);
        Assert.DoesNotContain(reply.SetCookies, c => c.Name == "metrica.session" && !c.IsDeletion);
        Assert.Equal(0, harness.Provider.CodeExchanges);
        Assert.Equal(401, (await browser.GatewayAsync(HttpMethod.Get, "/api/bff/session")).StatusCode);
    }

    // ---------------------------------------------------------------------------------- identity non disponibile

    [Theory]
    [InlineData(500, true)]
    [InlineData(429, true)]
    [InlineData(408, true)]
    [InlineData(401, false)]
    public async Task RenewalFailure_RemovesTheSessionOnlyForRejections(int status, bool sessionSurvives)
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();
        await browser.LoginAsync();
        var cookie = browser.CookieValue("metrica.session")!;
        using var client = RawClient();
        var initial = await TokenAsync(client, harness.Address, cookie);
        harness.Provider.RefreshHttpStatus = status;
        harness.Clock.Advance(TimeSpan.FromSeconds(250)); // dentro la finestra di anticipo, token ancora valido

        var token = await TokenAsync(client, harness.Address, cookie);
        var session = await browser.GatewayAsync(HttpMethod.Get, "/api/bff/session");

        if (sessionSurvives)
        {
            Assert.Equal(initial, token); // token ancora valido: si usa quello
            Assert.Equal(200, session.StatusCode);
        }
        else
        {
            Assert.Equal("HTTP 401", token);
            Assert.Equal(401, session.StatusCode);
        }
    }

    [Fact]
    public async Task IdentityDown_WithAnExpiredToken_NoTokenLeaves_ButTheSessionRemains()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();
        await browser.LoginAsync();
        var cookie = browser.CookieValue("metrica.session")!;
        using var client = RawClient();
        harness.Provider.RefreshHttpStatus = 500;
        harness.Clock.Advance(TimeSpan.FromSeconds(310)); // access token scaduto

        var token = await TokenAsync(client, harness.Address, cookie);
        var session = await browser.GatewayAsync(HttpMethod.Get, "/api/bff/session");

        Assert.Equal("HTTP 401", token);
        Assert.Equal(200, session.StatusCode);

        // Appena identity torna, il rinnovo riesce (dopo la breve pausa) e la sessione e' di nuovo utilizzabile.
        harness.Provider.RefreshHttpStatus = null;
        harness.Clock.Advance(TimeSpan.FromSeconds(6));
        Assert.StartsWith("ey", await TokenAsync(client, harness.Address, cookie), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FailedRenewal_IsRememberedBriefly_SoConcurrentRequestsDoNotQueueUpOnIdentity()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();
        await browser.LoginAsync();
        var cookie = browser.CookieValue("metrica.session")!;
        using var client = RawClient();
        var initial = await TokenAsync(client, harness.Address, cookie);
        harness.Provider.RefreshHttpStatus = 500;
        harness.Provider.RefreshDelay = TimeSpan.FromMilliseconds(300);
        harness.Clock.Advance(TimeSpan.FromSeconds(250));

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => TokenAsync(client, harness.Address, cookie)));

        Assert.Equal(1, RefreshAttempts(harness)); // una sola chiamata a identity per 20 richieste
        Assert.All(results, r => Assert.Equal(initial, r));
        await TokenAsync(client, harness.Address, cookie);
        Assert.Equal(1, RefreshAttempts(harness)); // ancora dentro la pausa

        harness.Clock.Advance(TimeSpan.FromSeconds(6));
        await TokenAsync(client, harness.Address, cookie);
        Assert.Equal(2, RefreshAttempts(harness)); // pausa trascorsa: si ritenta
    }

    [Fact]
    public async Task TwoConsecutiveRenewals_UseTheRotatedRefreshTokenEachTime()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();
        await browser.LoginAsync();
        var cookie = browser.CookieValue("metrica.session")!;
        using var client = RawClient();

        harness.Clock.Advance(TimeSpan.FromSeconds(250));
        var first = await TokenAsync(client, harness.Address, cookie);
        harness.Clock.Advance(TimeSpan.FromSeconds(250));
        var second = await TokenAsync(client, harness.Address, cookie);
        harness.Clock.Advance(TimeSpan.FromSeconds(250));
        var third = await TokenAsync(client, harness.Address, cookie);

        Assert.Equal(3, new[] { first, second, third }.Distinct().Count());
        Assert.All(new[] { first, second, third }, t => Assert.StartsWith("ey", t, StringComparison.Ordinal));
        Assert.Equal(3, harness.Provider.RefreshExchanges);
        var used = harness.Provider.TokenRequests.Where(r => r["grant_type"] == "refresh_token").Select(r => r["refresh_token"]).ToList();
        Assert.Equal(3, used.Distinct().Count()); // ogni rinnovo presenta il refresh token emesso dal precedente
    }

    // ---------------------------------------------------------------------------------- login ripetuto e cookie

    [Fact]
    public async Task LoginWithAnExistingSessionCookie_IssuesANewId_AndRemovesTheOldSession()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();
        await browser.LoginAsync();
        var first = browser.CookieValue("metrica.session")!;

        await browser.LoginAsync();
        var second = browser.CookieValue("metrica.session")!;
        var oldSession = await browser.GatewayAsync(HttpMethod.Get, "/api/bff/session", cookies: new Dictionary<string, string> { ["metrica.session"] = first });
        var newSession = await browser.GatewayAsync(HttpMethod.Get, "/api/bff/session");

        Assert.NotEqual(first, second);
        Assert.Equal(401, oldSession.StatusCode);
        Assert.Equal(200, newSession.StatusCode);
    }

    [Fact]
    public async Task HttpsPublicOrigin_MakesAllTheCookiesSecure_EvenOnAPlainHttpRequest()
    {
        await using var harness = await BffHarness.StartAsync(new Dictionary<string, string?> { ["Bff:PublicOrigin"] = "https://localhost:5173" });
        harness.Provider.RegisteredRedirectUris = ["https://localhost:5173/api/bff/signin-oidc"];
        using var browser = harness.NewBrowser();

        var login = await browser.LoginAsync();

        Assert.Equal(302, login.Callback.StatusCode);
        Assert.True(Assert.Single(login.Callback.SetCookies, c => c.Name == "metrica.session").HasFlag("secure"));
        Assert.NotEmpty(login.Start.SetCookies);
        Assert.All(login.Start.SetCookies, c => Assert.True(c.HasFlag("secure"), c.Name));
        Assert.Equal("https://localhost:5173/api/bff/signin-oidc", Assert.Single(harness.Provider.AuthorizeRequests)["redirect_uri"]);
    }

    [Fact]
    public async Task Logout_DeletesTheCookieWithTheSameAttributesAsTheSessionCookie()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();
        await browser.LoginAsync();

        var logout = await browser.GatewayAsync(HttpMethod.Post, "/api/bff/logout");

        var deletion = Assert.Single(logout.SetCookies, c => c.Name == "metrica.session");
        Assert.True(deletion.IsDeletion);
        Assert.Equal("/", deletion.Attribute("path"));
        Assert.True(deletion.HasFlag("httponly"));
        Assert.Equal("lax", deletion.Attribute("samesite")?.ToLowerInvariant());
        Assert.False(deletion.HasFlag("secure")); // richiesta http
    }

    [Fact]
    public async Task Logout_BehindHttpsProxy_DeletesTheCookieAsSecure()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();
        await browser.LoginAsync(forwardedProto: "https");

        var logout = await browser.GatewayAsync(HttpMethod.Post, "/api/bff/logout", forwardedProto: "https");

        Assert.True(Assert.Single(logout.SetCookies, c => c.Name == "metrica.session").HasFlag("secure"));
    }

    [Theory]
    [InlineData("%2f%2fevil.example")]   // doppiamente codificato: dopo la decodifica inizia con '%', non e' un percorso
    [InlineData("%2fevil.example")]
    public async Task Next_EncodedSlashesAtTheStart_AreRejected(string next)
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();

        var reply = await browser.GatewayAsync(HttpMethod.Get, "/api/bff/login?next=" + Uri.EscapeDataString(next));

        Assert.Equal(400, reply.StatusCode);
        Assert.Empty(harness.Provider.AuthorizeRequests);
    }

    [Theory]
    [InlineData("/%2fevil.example")]
    [InlineData("/%5cevil.example")]
    public async Task Next_EncodedSlashAfterTheFirstChar_StaysALocalPath_NeverDecoded(string next)
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();

        var login = await browser.LoginAsync(next: next);

        // Il browser tratta "%2f" come carattere del percorso, non come separatore: resta sull'origine del gateway.
        Assert.Equal(next, login.Callback.Location);
        Assert.False(login.Callback.Location!.StartsWith("//", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------------------------- avvio

    [Fact]
    public async Task OutsideDevelopment_AnHttpPublicOrigin_LogsAWarningAtStartup_WithoutSensitiveValues()
    {
        await using var provider = await FakeOidcProvider.StartAsync();
        var logs = new InMemoryLoggerProvider();
        await using var host = new GatewayHost(environment: "Production", logs: logs, settings: new Dictionary<string, string?>
        {
            ["Auth:Issuer"] = provider.Issuer,
            ["Auth:BackchannelAddress"] = provider.Origin,
            ["Bff:PublicOrigin"] = "http://localhost:5173",
            ["Bff:ClientId"] = FakeOidcProvider.ClientId,
            ["Bff:ClientSecret"] = FakeOidcProvider.ClientSecret,
        });

        host.StartAndGetAddresses();

        var warning = Assert.Single(logs.Entries, e => e.Contains("Bff:PublicOrigin", StringComparison.Ordinal) && e.Contains("[Warning]", StringComparison.Ordinal));
        Assert.DoesNotContain(FakeOidcProvider.ClientSecret, warning, StringComparison.Ordinal);
        Assert.DoesNotContain("localhost:5173", warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OutsideDevelopment_AnHttpsPublicOrigin_LogsNoSuchWarning()
    {
        await using var provider = await FakeOidcProvider.StartAsync();
        var logs = new InMemoryLoggerProvider();
        await using var host = new GatewayHost(environment: "Production", logs: logs, settings: new Dictionary<string, string?>
        {
            ["Auth:Issuer"] = provider.Issuer,
            ["Auth:BackchannelAddress"] = provider.Origin,
            ["Bff:PublicOrigin"] = "https://metrica.example",
            ["Bff:ClientId"] = FakeOidcProvider.ClientId,
            ["Bff:ClientSecret"] = FakeOidcProvider.ClientSecret,
        });

        host.StartAndGetAddresses();

        Assert.DoesNotContain(logs.Entries, e => e.Contains("Bff:PublicOrigin", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------------------------- unita'

    [Theory]
    [InlineData("10.0.0.5", "https", false)]   // peer non di loopback: X-Forwarded-Proto ignorato
    [InlineData("203.0.113.9", "https", false)]
    [InlineData("127.0.0.1", "https", true)]
    [InlineData("::1", "HTTPS", true)]
    [InlineData("127.0.0.1", "https, http", true)]
    [InlineData("127.0.0.1", "http", false)]
    [InlineData("127.0.0.1", "", false)]
    public void CookieBuilder_HonoursXForwardedProto_OnlyFromALoopbackPeer(string peer, string header, bool expectedSecure)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        if (header.Length > 0)
        {
            context.Request.Headers["X-Forwarded-Proto"] = header;
        }

        var builder = new BffCookieBuilder(publicOriginIsHttps: false) { SecurePolicy = CookieSecurePolicy.SameAsRequest };

        Assert.Equal(expectedSecure, builder.Build(context).Secure);
    }

    [Fact]
    public void CookieBuilder_WithAnHttpsPublicOrigin_IsAlwaysSecure_AndWithHttpsRequestToo()
    {
        var plain = new DefaultHttpContext();
        plain.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.9");
        var https = new DefaultHttpContext { Request = { Scheme = "https" } };

        Assert.True(new BffCookieBuilder(publicOriginIsHttps: true) { SecurePolicy = CookieSecurePolicy.SameAsRequest }.Build(plain).Secure);
        Assert.True(new BffCookieBuilder(publicOriginIsHttps: false) { SecurePolicy = CookieSecurePolicy.SameAsRequest }.Build(https).Secure);
    }

    [Fact]
    public void SessionTokensAndRefreshResult_NeverPrintTheTokens()
    {
        var tokens = new SessionTokens("ACCESS-TOKEN-SEGRETO", "REFRESH-TOKEN-SEGRETO", DateTimeOffset.UnixEpoch);
        var result = new RefreshResult(RefreshOutcome.Succeeded, tokens);

        foreach (var text in new[] { tokens.ToString(), result.ToString(), $"{tokens}", $"{result}" })
        {
            Assert.DoesNotContain("SEGRETO", text, StringComparison.Ordinal);
        }
    }

    // ---------------------------------------------------------------------------------- T09: residui di T08

    [Fact]
    public async Task ARepeatedLoginWithADefectiveIdToken_LeavesTheExistingSessionUntouched()
    {
        // La vecchia sessione si rimuove solo DOPO il controllo di `sub`: un id_token difettoso non deve toccarla.
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();
        await browser.LoginAsync();
        var existing = browser.CookieValue("metrica.session")!;
        harness.Provider.IdTokenDefect = IdTokenDefect.NonUuidSubject;

        var second = await browser.LoginAsync(); // il browser rimanda il cookie esistente al ritorno
        harness.Provider.IdTokenDefect = IdTokenDefect.None;
        var stillThere = await browser.GatewayAsync(
            HttpMethod.Get, "/api/bff/session", cookies: new Dictionary<string, string> { ["metrica.session"] = existing });

        Assert.Equal("/", second.Callback.Location);
        Assert.Equal(200, stillThere.StatusCode);
        using var client = RawClient();
        Assert.StartsWith("eyJ", await TokenAsync(client, harness.Address, existing), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARepeatedValidLogin_RemovesThePreviousSession_AndOpensANewOne()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();
        await browser.LoginAsync();
        var first = browser.CookieValue("metrica.session")!;

        await browser.LoginAsync();
        var second = browser.CookieValue("metrica.session")!;

        Assert.NotEqual(first, second);
        var old = await browser.GatewayAsync(HttpMethod.Get, "/api/bff/session", cookies: new Dictionary<string, string> { ["metrica.session"] = first });
        var current = await browser.GatewayAsync(HttpMethod.Get, "/api/bff/session", cookies: new Dictionary<string, string> { ["metrica.session"] = second });
        Assert.Equal(401, old.StatusCode);
        Assert.Equal(200, current.StatusCode);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task LogoutWhenTheRenewalGateCannotBeTaken_RemovesTheSessionAnyway_AndLogsAWarningWithoutData()
    {
        await using var harness = await BffHarness.StartAsync();
        using var browser = harness.NewBrowser();
        await browser.LoginAsync();
        var cookie = browser.CookieValue("metrica.session")!;
        Assert.True(SessionKey.TryParse(cookie, out var key));
        var entry = harness.Host.Services.GetRequiredService<SessionStore>().Find(key)!;
        await entry.RefreshGate.WaitAsync(); // un rinnovo "in corso" che non finisce
        try
        {
            // L'attesa massima del logout e' di 15 s di orologio vero (il semaforo non usa l'orologio di prova).
            var logout = await browser.GatewayAsync(HttpMethod.Post, "/api/bff/logout");

            Assert.Equal(204, logout.StatusCode);
        }
        finally
        {
            entry.RefreshGate.Release();
        }

        Assert.Equal(401, (await browser.GatewayAsync(HttpMethod.Get, "/api/bff/session", cookies: new Dictionary<string, string> { ["metrica.session"] = cookie })).StatusCode);
        Assert.Empty(harness.Provider.RevocationRequests); // senza il semaforo il refresh token non e' quello giusto: non si revoca
        var warning = Assert.Single(harness.Logs.Entries, e => e.Contains("Logout senza revoca", StringComparison.Ordinal));
        Assert.StartsWith("[Warning]", warning, StringComparison.Ordinal);
        foreach (var secret in new[] { cookie, harness.Provider.LastRefreshToken, harness.Provider.LastAccessToken })
        {
            Assert.DoesNotContain(secret, warning, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("http://127.0.0.1:5083", true)]
    [InlineData("https://identity.example", false)]
    public void BackchannelHandler_NeverUsesTheSystemProxy_NorFollowsRedirects(string address, bool declaresHttps)
    {
        var auth = new Metrica.ServiceDefaults.AuthOptions { Issuer = "http://localhost:5173/api/identity", BackchannelAddress = address };

        var handler = OidcBackchannel.CreateHandler(auth);

        var inner = handler;
        if (handler is InternalChannelHandler channel)
        {
            Assert.True(declaresHttps); // l'intestazione di DEC-022 solo se il canale e' http
            inner = channel.InnerHandler!;
        }
        else
        {
            Assert.False(declaresHttps);
        }

        var sockets = Assert.IsType<SocketsHttpHandler>(inner);
        Assert.False(sockets.UseProxy);
        Assert.False(sockets.AllowAutoRedirect);
    }
}
