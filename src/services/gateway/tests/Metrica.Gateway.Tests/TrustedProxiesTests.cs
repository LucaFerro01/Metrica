using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Metrica.Gateway.Tests;

/// <summary>
/// Proxy attendibili (<c>Gateway:TrustedProxies</c>, REQ-011): <c>X-Forwarded-For</c> e <c>X-Forwarded-Proto</c> contano solo se
/// arrivano da un proxy dichiarato. Indirizzi sintetici; il chiamante diretto e' il loopback, salvo dove lo si simula.
/// </summary>
public sealed class TrustedProxiesTests
{
    private const string ProxiesKey = "Gateway:TrustedProxies:0";
    private const string Loopback = "127.0.0.1";
    private const string OtherProxy = "10.9.8.7";
    private const string ClientAddress = "203.0.113.9";
    private const string SecondClientAddress = "203.0.113.10";
    private const string Forged = "198.51.100.66";
    private const string IdentityPath = "/api/identity/account/me";

    private static Dictionary<string, string?> Trusting(string proxy) => new() { [ProxiesKey] = proxy };

    private static HttpRequestMessage Forwarded(HttpMethod method, string path, string? forwardedFor, string? forwardedProto = "https")
    {
        var request = new HttpRequestMessage(method, path);
        if (forwardedFor is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);
        }

        if (forwardedProto is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", forwardedProto);
        }

        return request;
    }

    private static async Task<RecordedRequest> SendToIdentityAsync(Scenario scenario, HttpRequestMessage request)
    {
        using var response = await scenario.Raw.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Assert.Single(scenario.Identity.Requests);
    }

    [Fact]
    public async Task FromATrustedProxy_IdentityReceivesTheAddressAndTheSchemeOfTheClient()
    {
        await using var scenario = await Scenario.StartAsync(Trusting(Loopback));
        using var request = Forwarded(HttpMethod.Get, IdentityPath, ClientAddress);
        request.Headers.TryAddWithoutValidation("X-Forwarded-Host", "evil.example");

        var received = await SendToIdentityAsync(scenario, request);

        Assert.Equal(ClientAddress, received.Header("X-Forwarded-For"));
        Assert.Equal("https", received.Header("X-Forwarded-Proto"));
        // L'host non si prende dal proxy: resta quello della richiesta.
        Assert.DoesNotContain("evil.example", received.Header("X-Forwarded-Host"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Forged + ", " + ClientAddress)]
    [InlineData(Forged + ", " + Loopback + ", " + ClientAddress)]
    public async Task AChainForgedByTheClient_CountsOnlyTheLastHop(string chain)
    {
        await using var scenario = await Scenario.StartAsync(Trusting(Loopback));
        using var request = Forwarded(HttpMethod.Get, IdentityPath, chain, "http, https");

        var received = await SendToIdentityAsync(scenario, request);

        Assert.Equal(ClientAddress, received.Header("X-Forwarded-For"));
        Assert.Equal("https", received.Header("X-Forwarded-Proto"));
        Assert.Single(received.Headers, h => h.Key.Equals("X-Forwarded-For", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AForgedAddressBeforeATrustedOne_IsNeverReached()
    {
        // Con due salti, dopo il proxy (fidato) si leggerebbe anche la voce scritta dal client.
        await using var scenario = await Scenario.StartAsync(Trusting(Loopback));
        using var request = Forwarded(HttpMethod.Get, IdentityPath, Forged + ", " + Loopback);

        var received = await SendToIdentityAsync(scenario, request);

        Assert.Equal(Loopback, received.Header("X-Forwarded-For"));
    }

    [Theory]
    [InlineData(Loopback)]   // il middleware scrive X-Original-* con l'indirizzo del proxy
    [InlineData(OtherProxy)] // non fidato: restano solo quelle del client
    public async Task XOriginalHeaders_NeverReachAnyBackend(string proxy)
    {
        await using var scenario = await Scenario.StartAsync(Trusting(proxy));

        foreach (var (path, backend) in new[]
        {
            (IdentityPath, scenario.Identity),
            ("/api/activities", scenario.Activities),
            ("/webhooks/strava/percorso-di-prova", scenario.Ingestion),
        })
        {
            using var request = Forwarded(HttpMethod.Get, path, ClientAddress);
            request.Headers.TryAddWithoutValidation("X-Original-For", Forged);
            request.Headers.TryAddWithoutValidation("x-original-proto", "https");

            using var response = await scenario.Client.SendAsync(request);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var received = Assert.Single(backend.Requests);
            Assert.False(received.HasHeader("X-Original-For"), path);
            Assert.False(received.HasHeader("X-Original-Proto"), path);
        }
    }

    [Fact]
    public async Task AnIPv6Proxy_IsAccepted()
    {
        await using var scenario = await Scenario.StartAsync(Trusting("fd00::1"), configureServices: PeerIs("fd00::1"));
        using var request = Forwarded(HttpMethod.Get, IdentityPath, ClientAddress);

        var received = await SendToIdentityAsync(scenario, request);

        Assert.Equal(ClientAddress, received.Header("X-Forwarded-For"));
    }

    [Theory]
    [InlineData(null)]        // lista vuota: comportamento di sempre
    [InlineData(OtherProxy)]  // il chiamante (loopback) non e' tra i proxy: anche i predefiniti di ASP.NET sono svuotati
    public async Task WithoutATrustedCaller_TheForwardedHeadersAreIgnored(string? proxy)
    {
        await using var scenario = await Scenario.StartAsync(proxy is null ? null : Trusting(proxy));
        using var request = Forwarded(HttpMethod.Get, IdentityPath, ClientAddress);

        var received = await SendToIdentityAsync(scenario, request);

        Assert.Equal(Loopback, received.Header("X-Forwarded-For"));
        Assert.Equal("http", received.Header("X-Forwarded-Proto"));
    }

    [Fact]
    public async Task AProxySeenAsAnIPv4MappedAddress_IsTheSameProxy()
    {
        // Kestrel su [::] vede i chiamanti IPv4 come ::ffff:a.b.c.d.
        await using var scenario = await Scenario.StartAsync(Trusting(OtherProxy), configureServices: PeerIs("::ffff:" + OtherProxy));
        using var request = Forwarded(HttpMethod.Get, IdentityPath, ClientAddress);

        var received = await SendToIdentityAsync(scenario, request);

        Assert.Equal(ClientAddress, received.Header("X-Forwarded-For"));
        Assert.Equal("https", received.Header("X-Forwarded-Proto"));
    }

    [Theory]
    [InlineData(ProxiesKey, "caddy-interno")]
    [InlineData(ProxiesKey, "10.0.0.0/8")]
    [InlineData(ProxiesKey, "10.9.8.7:443")]
    [InlineData(ProxiesKey, "")]
    [InlineData(ProxiesKey, "10.1")]           // IPv4 abbreviato: diventerebbe 10.0.0.1
    [InlineData(ProxiesKey, "010.9.8.7")]      // ottale: diventerebbe 8.9.8.7
    [InlineData(ProxiesKey, "[fd00::1]")]
    [InlineData(ProxiesKey, "[fd00::1]:443")]  // la porta verrebbe scartata in silenzio
    [InlineData("Gateway:TrustedProxies", "10.9.8.7")] // scalare invece di un elenco: non si ignora in silenzio
    public async Task AnInvalidValue_FailsTheStartup_NamingTheKeyAndNeverTheValue(string key, string value)
    {
        await using var host = new GatewayHost(settings: new Dictionary<string, string?> { [key] = value });

        var error = Assert.ThrowsAny<Exception>(() => host.StartAndGetAddresses());

        Assert.Contains("Gateway:TrustedProxies", error.ToString(), StringComparison.Ordinal);
        if (value.Length > 0)
        {
            Assert.DoesNotContain(value, error.ToString(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(Loopback, HttpStatusCode.OK)]                   // proxy fidato: un limite per indirizzo del client
    [InlineData(OtherProxy, HttpStatusCode.TooManyRequests)]    // non fidato: X-Forwarded-For non crea partizioni
    public async Task TheWebhookLimit_IsPartitionedByClientAddressOnlyBehindATrustedProxy(string proxy, HttpStatusCode secondClient)
    {
        var settings = Trusting(proxy);
        settings["Gateway:Webhook:PermitPerMinute"] = "1";
        await using var scenario = await Scenario.StartAsync(settings);

        async Task<HttpStatusCode> CallAsync(string address)
        {
            using var request = Forwarded(HttpMethod.Get, "/webhooks/strava/percorso-di-prova", address);
            using var response = await scenario.Raw.SendAsync(request);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await CallAsync(ClientAddress));
        Assert.Equal(secondClient, await CallAsync(SecondClientAddress));
        Assert.Equal(HttpStatusCode.TooManyRequests, await CallAsync(ClientAddress));
        // Un indirizzo aggiunto davanti dal client non gli da' una partizione nuova.
        Assert.Equal(HttpStatusCode.TooManyRequests, await CallAsync(Forged + ", " + ClientAddress));
    }

    [Fact]
    public async Task HttpsDeclaredByATrustedRemoteProxy_MakesTheBffCookiesSecure()
    {
        await using var scenario = await Scenario.StartAsync(Trusting(OtherProxy), configureServices: PeerIs(OtherProxy));
        using var browser = new TestBrowser(scenario.Host.Address);

        var login = await browser.LoginAsync(forwardedProto: "https");

        Assert.Equal(302, login.Callback.StatusCode);
        Assert.All(browser.AllSetCookies, cookie => Assert.True(cookie.HasFlag("secure"), cookie.Name));
        // Il redirect_uri resta quello della configurazione.
        Assert.Contains(
            "redirect_uri=" + Uri.EscapeDataString(BffHarness.PublicOrigin + "/api/bff/signin-oidc"),
            login.Start.Location, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(OtherProxy)]   // fidato
    [InlineData("10.66.66.66")] // non fidato: il middleware di ASP.NET lo nominerebbe a Debug
    public async Task TheLogs_NeverContainAnAddress_EvenAtTraceLevel(string peer)
    {
        var logs = new InMemoryLoggerProvider();
        var settings = Trusting(OtherProxy);
        settings["Logging:LogLevel:Default"] = "Trace";
        await using var scenario = await Scenario.StartAsync(settings, logs, configureServices: PeerIs(peer));
        using var request = Forwarded(HttpMethod.Get, IdentityPath, ClientAddress);

        await SendToIdentityAsync(scenario, request);

        // Senza voci di dettaglio l'assenza di indirizzi non proverebbe nulla.
        Assert.Contains(logs.Entries, e => e.StartsWith("[Debug]", StringComparison.Ordinal) || e.StartsWith("[Trace]", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Entries, e => e.Contains(peer, StringComparison.Ordinal) || e.Contains(ClientAddress, StringComparison.Ordinal));
    }

    /// <summary>Simula l'indirizzo del chiamante diretto (come farebbe il socket), prima della pipeline del gateway.</summary>
    private static Action<IServiceCollection> PeerIs(string address) =>
        services => services.AddSingleton<IStartupFilter>(new PeerAddress(IPAddress.Parse(address)));

    private sealed class PeerAddress(IPAddress address) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = address;
                return nextMiddleware(context);
            });
            next(app);
        };
    }
}

/// <summary>
/// <c>ASPNETCORE_FORWARDEDHEADERS_ENABLED</c> farebbe fidare ASP.NET di qualunque chiamante: conta solo <c>Gateway:TrustedProxies</c>.
/// La variabile e' del processo, quindi questi test non girano in parallelo agli altri.
/// </summary>
[Collection(ForwardedHeadersSwitchCollection.Name)]
public sealed class ForwardedHeadersSwitchTests
{
    [Theory]
    [InlineData("203.0.113.9", "203.0.113.9")]
    [InlineData("198.51.100.66, 127.0.0.1", "127.0.0.1")] // due passate del middleware arriverebbero alla voce falsificata
    public async Task TheEnvironmentSwitch_WithATrustedProxy_StillCountsOnlyOneHop(string chain, string expected)
    {
        const string Variable = "ASPNETCORE_FORWARDEDHEADERS_ENABLED";
        var previous = Environment.GetEnvironmentVariable(Variable);
        Environment.SetEnvironmentVariable(Variable, "true");
        try
        {
            await using var scenario = await Scenario.StartAsync(
                new Dictionary<string, string?> { ["Gateway:TrustedProxies:0"] = "127.0.0.1" });
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/identity/account/me");
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", chain);
            request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");

            using var response = await scenario.Raw.SendAsync(request);

            var received = Assert.Single(scenario.Identity.Requests);
            Assert.Equal(expected, received.Header("X-Forwarded-For"));
            Assert.Equal("https", received.Header("X-Forwarded-Proto"));
            Assert.False(received.HasHeader("X-Original-For"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(Variable, previous);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("10.9.8.7")]
    public async Task TheEnvironmentSwitch_DoesNotWidenTheTrust(string? proxy)
    {
        const string Variable = "ASPNETCORE_FORWARDEDHEADERS_ENABLED";
        var previous = Environment.GetEnvironmentVariable(Variable);
        Environment.SetEnvironmentVariable(Variable, "true");
        try
        {
            await using var scenario = await Scenario.StartAsync(
                proxy is null ? null : new Dictionary<string, string?> { ["Gateway:TrustedProxies:0"] = proxy });
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/identity/account/me");
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.9");
            request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");

            using var response = await scenario.Raw.SendAsync(request);

            var received = Assert.Single(scenario.Identity.Requests);
            Assert.Equal("127.0.0.1", received.Header("X-Forwarded-For"));
            Assert.Equal("http", received.Header("X-Forwarded-Proto"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(Variable, previous);
        }
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ForwardedHeadersSwitchCollection
{
    public const string Name = "forwarded-headers-switch";
}
