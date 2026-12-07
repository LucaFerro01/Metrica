using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Metrica.ServiceDefaults;
using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// Avvio, ambienti, health, OpenAPI, ascolto solo su loopback, fiducia negli indirizzi inoltrati, configurazione errata e
/// chiavi di sviluppo dell'host reale (REQ-001, DEC-004, DEC-015, AC-015).
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Host")]
public sealed class HostTests(TimescaleFixture db, NatsFixture nats)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private static Dictionary<string, string?> Loopback(params (string Key, string? Value)[] more)
    {
        var settings = new Dictionary<string, string?> { ["Kestrel:Endpoints:Http:Url"] = "http://127.0.0.1:0" };
        foreach (var (key, value) in more)
        {
            settings[key] = value;
        }

        return settings;
    }

    private static HttpClient StartKestrel(IdentityHost host)
    {
        host.UseKestrel();
        host.StartServer();
        var address = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(30) };
    }

    private static IEnumerable<string> Messages(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            yield return current.Message;
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions.SelectMany(Messages))
                {
                    yield return inner;
                }
            }
        }
    }

    // ------------------------------------------------------------------------------------------ health e ambienti

    [Fact]
    public async Task Health_LiveAndReady_Return200_WhenTheDatabaseIsReachable()
    {
        await using var host = IdentityHost.Development(db, nats);
        using var client = host.Start();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
    }

    [Fact]
    public async Task Health_Ready_Returns503_WhenTheDatabaseBecomesUnreachable_AndLiveStays200()
    {
        await using var database = await TemporaryDatabase.CreateAsync(db);
        await using var host = new IdentityHost("Development", database.ServiceConnectionString, nats.Url);
        using var client = host.Start();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);

        // Le nuove connessioni sono rifiutate dal server (le connessioni non sono in pool nei test).
        await database.ExecuteOnMaintenanceAsync($"ALTER DATABASE {database.Name} ALLOW_CONNECTIONS false");

        await Eventually.AssertAsync(
            async () => (await client.GetAsync("/health/ready")).StatusCode == HttpStatusCode.ServiceUnavailable,
            Patience,
            "/health/ready deve rispondere 503 con il database irraggiungibile");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
    }

    [Fact]
    public async Task Health_Ready_StaysReadyWhileNatsIsDown_AndTheHostStartsWithoutNats()
    {
        await nats.StopAsync();
        try
        {
            await using var host = IdentityHost.Development(db, nats);
            using var client = host.Start();

            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
        }
        finally
        {
            await nats.StartAsync();
        }
    }

    [Fact]
    public async Task Health_Ready_RunsOnlyTheDatabaseCheck()
    {
        await using var host = IdentityHost.Development(db, nats);
        host.Start();

        var registrations = host.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations;

        // Database, client del gateway registrato (T06) e client di ingestion registrato se configurato (strava-sync T03): niente NATS.
        Assert.Equal(["database", "gateway-client", "ingestion-client"], registrations.Select(r => r.Name).Order(StringComparer.Ordinal));
        Assert.All(registrations, r => Assert.Contains(ServiceDefaultsExtensions.ReadyTag, r.Tags));
    }

    [Fact]
    public async Task Development_ExposesHealthOpenApiTheAccountTheOidcAndTheExternalEndpointsOnly()
    {
        await using var host = IdentityHost.Development(db, nats);
        host.Start();

        var routes = host.Services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText)
            .Order(StringComparer.Ordinal)
            .ToList();

        // T05: gli endpoint degli account; T06: authorize, token e logout (revoca, discovery e JWKS sono middleware di OpenIddict,
        // non endpoint); T07: /external (il ritorno da Strava e' del gestore OAuth, non un endpoint); strava-sync T03: /internal/strava
        // (canale interno verso ingestion, solo con il token di servizio).
        Assert.Equal(
            [
                "/account/credentials",
                "/account/login",
                "/account/logout",
                "/account/me",
                "/account/password",
                "/account/profile",
                "/account/register",
                "/connect/authorize",
                "/connect/logout",
                "/connect/token",
                "/external/providers",
                "/external/strava",
                "/external/strava/link",
                "/external/strava/start",
                "/health/live",
                "/health/ready",
                "/internal/strava/athletes/{athleteId}",
                "/internal/strava/deauthorized",
                "/internal/strava/tokens",
                "/openapi/{documentName}.json",
            ],
            routes);
    }

    [Fact]
    public async Task OpenApi_Document_IsServedInDevelopment()
    {
        await using var host = IdentityHost.Development(db, nats);
        using var client = host.Start();

        var response = await client.GetAsync("/openapi/v1.json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(document.RootElement.TryGetProperty("openapi", out _));
        Assert.True(document.RootElement.TryGetProperty("info", out _));
    }

    [Fact]
    public async Task Production_DoesNotServeOpenApi_DoesNotApplyMigrations_AndExposesOnlyHealthTheAccountTheOidcAndTheInternalEndpoints()
    {
        // Schema di servizio presente ma vuoto: se le migrazioni girassero fuori da Development creerebbero le tabelle.
        await using var database = await TemporaryDatabase.CreateAsync(db);
        await using var host = new IdentityHost("Production", database.ServiceConnectionString, nats.Url);
        using var client = host.Start();

        Assert.NotEqual(HttpStatusCode.OK, (await client.GetAsync("/openapi/v1.json")).StatusCode);
        Assert.Equal(0, await database.CountTablesAsync("identity"));
        var routes = host.Services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText)
            .Order(StringComparer.Ordinal);
        Assert.Equal(
            [
                "/account/credentials",
                "/account/login",
                "/account/logout",
                "/account/me",
                "/account/password",
                "/account/profile",
                "/account/register",
                "/connect/authorize",
                "/connect/logout",
                "/connect/token",
                "/external/providers",
                "/external/strava",
                "/external/strava/link",
                "/external/strava/start",
                "/health/live",
                "/health/ready",
                "/internal/strava/athletes/{athleteId}",
                "/internal/strava/deauthorized",
                "/internal/strava/tokens",
            ],
            routes);
    }

    [Fact]
    public async Task ContentRoot_IsTheAssemblyFolder_SoAppSettingsDoNotDependOnTheWorkingDirectory()
    {
        await using var host = IdentityHost.Development(db, nats);
        host.Start();

        var contentRoot = host.Services.GetRequiredService<IHostEnvironment>().ContentRootPath;

        Assert.Equal(
            Path.GetDirectoryName(typeof(Program).Assembly.Location),
            Path.GetFullPath(contentRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        Assert.True(File.Exists(Path.Combine(contentRoot, "appsettings.json")), "appsettings.json deve stare nel content root.");
    }

    [Fact]
    public async Task Migrations_StartingTwiceOnTheSameDatabase_IsIdempotent()
    {
        await using var database = await TemporaryDatabase.CreateAsync(db);

        await using (var first = new IdentityHost("Development", database.ServiceConnectionString, nats.Url))
        {
            first.Start();
        }

        await using (var second = new IdentityHost("Development", database.ServiceConnectionString, nats.Url))
        {
            using var client = second.Start();
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
        }

        Assert.Equal(SchemaTests.ExpectedTables.Count, await database.CountTablesAsync("identity"));
        Assert.Equal(2, await database.CountMigrationsAsync());   // InitialIdentitySchema e AddStravaConnectionStatus (strava-sync T02)
    }

    [Fact]
    public async Task Migrations_TwoHostsStartingConcurrentlyOnAnEmptySchema_BothStart()
    {
        await using var database = await TemporaryDatabase.CreateAsync(db);
        await using var first = new IdentityHost("Development", database.ServiceConnectionString, nats.Url);
        await using var second = new IdentityHost("Development", database.ServiceConnectionString, nats.Url);
        using var gate = new Barrier(2);

        // Barriera: i due Program.Main arrivano alla Migrate quasi insieme (blocco consultivo di EF/Npgsql).
        var clients = await Task.WhenAll(
            Task.Factory.StartNew(() => { gate.SignalAndWait(); return first.Start(); }, TaskCreationOptions.LongRunning),
            Task.Factory.StartNew(() => { gate.SignalAndWait(); return second.Start(); }, TaskCreationOptions.LongRunning));

        foreach (var client in clients)
        {
            using (client)
            {
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
            }
        }

        Assert.Equal(SchemaTests.ExpectedTables.Count, await database.CountTablesAsync("identity"));
        Assert.Equal(2, await database.CountMigrationsAsync());   // InitialIdentitySchema e AddStravaConnectionStatus (strava-sync T02)
    }

    // ------------------------------------------------------------------------------------------ ascolto solo su loopback

    [Fact]
    public async Task RealConfiguration_BindsKestrelToExactlyOneEndpoint_127_0_0_1_5083()
    {
        await using var host = IdentityHost.Development(db, nats);
        host.Start();

        var configuration = host.Services.GetRequiredService<IConfiguration>();
        var endpoints = configuration.GetSection("Kestrel:Endpoints").GetChildren().ToList();

        var endpoint = Assert.Single(endpoints);
        Assert.Equal("http://127.0.0.1:5083", endpoint["Url"]);
    }

    [Fact]
    public async Task RealKestrel_WithAHostileAspNetCoreUrls_ListensOnlyOnTheConfiguredLoopbackEndpoint()
    {
        // Variabile d'ambiente del processo, ripristinata alla fine: le classi della collection non girano in parallelo.
        var previous = Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
        Environment.SetEnvironmentVariable("ASPNETCORE_URLS", "http://0.0.0.0:0;http://+:0;http://[::]:0");
        try
        {
            await using var host = IdentityHost.Development(db, nats, Loopback());
            using var client = StartKestrel(host);

            var address = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            Assert.StartsWith("http://127.0.0.1:", address);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_URLS", previous);
        }
    }

    // ------------------------------------------------------------------------------------------ indirizzi inoltrati (DEC-015)

    [Fact]
    public async Task ForwardedHeaders_Options_TrustOnlyLoopbackProxies_AndNoNetworks()
    {
        await using var host = IdentityHost.Development(db, nats);
        host.Start();

        var options = host.Services.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;

        Assert.Equal(ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto, options.ForwardedHeaders);
        Assert.Equal(
            [IPAddress.Loopback, IPAddress.IPv6Loopback],
            options.KnownProxies.OrderBy(p => p.AddressFamily).ToList());
        Assert.Empty(options.KnownIPNetworks);
    }

    [Fact]
    public async Task ForwardedHeaders_FromTheTrustedGateway_AreApplied_ButNotTheHost()
    {
        await using var host = IdentityHost.Development(db, nats, Loopback(), withRemoteInfoEndpoint: true);
        using var client = StartKestrel(host);

        using var request = new HttpRequestMessage(HttpMethod.Get, RemoteInfoStartupFilter.Path);
        request.Headers.Add("X-Forwarded-For", "203.0.113.9");
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("X-Forwarded-Host", "evil.example");
        var info = (await (await client.SendAsync(request)).Content.ReadAsStringAsync()).Split('|');

        Assert.Equal("203.0.113.9", info[0]);
        Assert.Equal("https", info[1]);
        Assert.DoesNotContain("evil.example", info[2]);   // l'host non si inoltra: gli URL assoluti vengono dalla configurazione (DEC-017)
    }

    [Fact]
    public async Task ForwardedHeaders_FromAnUntrustedSender_AreIgnored_WhenTrustedProxiesIsNotLoopback()
    {
        // Il chiamante arriva da 127.0.0.1, ma i proxy fidati sono altri: se KnownNetworks avesse i valori predefiniti
        // (loopback) l'intestazione sarebbe accettata comunque.
        await using var host = IdentityHost.Development(
            db, nats, Loopback(("Identity:TrustedProxies:0", "10.9.8.7")), withRemoteInfoEndpoint: true);
        using var client = StartKestrel(host);

        using var request = new HttpRequestMessage(HttpMethod.Get, RemoteInfoStartupFilter.Path);
        request.Headers.Add("X-Forwarded-For", "203.0.113.9");
        request.Headers.Add("X-Forwarded-Proto", "https");
        var info = (await (await client.SendAsync(request)).Content.ReadAsStringAsync()).Split('|');

        Assert.Equal("127.0.0.1", info[0]);
        Assert.Equal("http", info[1]);
    }

    [Fact]
    public async Task ForwardedHeaders_AHostileForwardedHeadersSwitch_CannotWidenTheTrust()
    {
        var previous = Environment.GetEnvironmentVariable("ASPNETCORE_FORWARDEDHEADERS_ENABLED");
        Environment.SetEnvironmentVariable("ASPNETCORE_FORWARDEDHEADERS_ENABLED", "true");
        try
        {
            await using var host = IdentityHost.Development(
                db, nats, Loopback(("Identity:TrustedProxies:0", "10.9.8.7")), withRemoteInfoEndpoint: true);
            using var client = StartKestrel(host);

            using var request = new HttpRequestMessage(HttpMethod.Get, RemoteInfoStartupFilter.Path);
            request.Headers.Add("X-Forwarded-For", "203.0.113.9");
            var info = (await (await client.SendAsync(request)).Content.ReadAsStringAsync()).Split('|');

            Assert.Equal("127.0.0.1", info[0]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_FORWARDEDHEADERS_ENABLED", previous);
        }
    }

    // ------------------------------------------------------------------------------------------ configurazione errata

    [Theory]
    [InlineData("Identity:Sconosciuta", "x")]                                          // chiave sconosciuta (refuso)
    [InlineData("Identity:TokenEncryption:Sconosciuta", "x")]
    [InlineData("Identity:Tokens:Sconosciuta", "1")]
    [InlineData("Identity:TrustedProxies:0", "non-un-indirizzo")]                      // indirizzo non valido
    [InlineData("Identity:TrustedProxies:0", "10.0.0.0/8")]                            // reti non ammesse: solo indirizzi
    [InlineData("Identity:TrustedProxies:0", "")]
    [InlineData("Identity:TokenEncryption:Keys:test", "questo non e' base64!")]        // chiave non base64
    [InlineData("Identity:TokenEncryption:Keys:test", "AAECAwQFBgcICQoLDA0ODw==")]     // 16 byte invece di 32
    [InlineData("Identity:TokenEncryption:CurrentKeyId", "assente")]                   // CurrentKeyId senza chiave
    public async Task InvalidConfiguration_FailsTheStartup(string key, string value)
    {
        await using var host = IdentityHost.Development(db, nats, new Dictionary<string, string?> { [key] = value });

        var error = Record.Exception(() => host.Start());

        Assert.NotNull(error);
        Assert.Contains(Messages(error), message => message.Contains("Identity", StringComparison.Ordinal));
        Assert.DoesNotContain(Messages(error), message => message.Contains(value) && value.Length > 8);   // il valore non e' nel messaggio
    }

    // Valori appena fuori dall'intervallo, per ciascuna chiave numerica (REQ-014: access token al massimo 15 minuti = 900 s).
    [Theory]
    [InlineData("Identity:Tokens:AccessTokenSeconds", "0")]
    [InlineData("Identity:Tokens:AccessTokenSeconds", "-1")]
    [InlineData("Identity:Tokens:AccessTokenSeconds", "901")]
    [InlineData("Identity:Tokens:AccessTokenSeconds", "100000")]
    [InlineData("Identity:Tokens:AccessTokenSeconds", "abc")]
    [InlineData("Identity:Tokens:RefreshTokenDays", "0")]
    [InlineData("Identity:Tokens:RefreshTokenDays", "91")]
    [InlineData("Identity:Tokens:ReuseLeewaySeconds", "-1")]
    [InlineData("Identity:Tokens:ReuseLeewaySeconds", "301")]
    [InlineData("Identity:RateLimit:PermitPerMinute", "0")]
    [InlineData("Identity:RateLimit:PermitPerMinute", "10001")]
    [InlineData("Identity:Lockout:MaxFailedAttempts", "0")]
    [InlineData("Identity:Lockout:MaxFailedAttempts", "101")]
    [InlineData("Identity:Lockout:Minutes", "0")]
    [InlineData("Identity:Lockout:Minutes", "1441")]
    public async Task OutOfRangeNumbers_FailTheStartup_NamingTheKey(string key, string value)
    {
        await using var host = IdentityHost.Development(db, nats, new Dictionary<string, string?> { [key] = value });

        var error = Record.Exception(() => host.Start());

        Assert.NotNull(error);
        Assert.Contains(Messages(error), message => message.Contains(key, StringComparison.Ordinal));   // il messaggio nomina la chiave
        if (value.Length >= 2 && value != "abc")
        {
            Assert.DoesNotContain(Messages(error), message => message.Contains(value, StringComparison.Ordinal));
        }
    }

    // Valori limite validi (inclusi gli estremi): l'avvio riesce.
    [Theory]
    [InlineData("Identity:Tokens:AccessTokenSeconds", "1")]
    [InlineData("Identity:Tokens:AccessTokenSeconds", "900")]
    [InlineData("Identity:Tokens:RefreshTokenDays", "1")]
    [InlineData("Identity:Tokens:RefreshTokenDays", "90")]
    [InlineData("Identity:Tokens:ReuseLeewaySeconds", "0")]
    [InlineData("Identity:Tokens:ReuseLeewaySeconds", "300")]
    [InlineData("Identity:RateLimit:PermitPerMinute", "1")]
    [InlineData("Identity:RateLimit:PermitPerMinute", "10000")]
    [InlineData("Identity:Lockout:MaxFailedAttempts", "1")]
    [InlineData("Identity:Lockout:MaxFailedAttempts", "100")]
    [InlineData("Identity:Lockout:Minutes", "1")]
    [InlineData("Identity:Lockout:Minutes", "1440")]
    public async Task BoundaryNumbers_AreAccepted(string key, string value)
    {
        await using var host = IdentityHost.Development(db, nats, new Dictionary<string, string?> { [key] = value });
        using var client = host.Start();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        var options = host.Services.GetRequiredService<IOptions<IdentityServiceOptions>>().Value;
        var expected = int.Parse(value);
        var actual = key switch
        {
            "Identity:Tokens:AccessTokenSeconds" => options.Tokens.AccessTokenSeconds,
            "Identity:Tokens:RefreshTokenDays" => options.Tokens.RefreshTokenDays,
            "Identity:Tokens:ReuseLeewaySeconds" => options.Tokens.ReuseLeewaySeconds,
            "Identity:RateLimit:PermitPerMinute" => options.RateLimit.PermitPerMinute,
            "Identity:Lockout:MaxFailedAttempts" => options.Lockout.MaxFailedAttempts,
            "Identity:Lockout:Minutes" => options.Lockout.Minutes,
            _ => throw new InvalidOperationException(key),
        };
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void DefaultOptions_AreValid_AndMatchTheDocumentedThresholds()
    {
        var options = new IdentityServiceOptions();

        Assert.Empty(options.Validate());
        Assert.Equal(600, options.Tokens.AccessTokenSeconds);
        Assert.Equal(14, options.Tokens.RefreshTokenDays);
        Assert.Equal(30, options.Tokens.ReuseLeewaySeconds);
        Assert.Equal(10, options.RateLimit.PermitPerMinute);
        Assert.Equal(5, options.Lockout.MaxFailedAttempts);
        Assert.Equal(15, options.Lockout.Minutes);
    }

    [Fact]
    public async Task MissingConnectionString_FailsTheStartup_InDevelopment()
    {
        await using var host = new IdentityHost("Development", connectionString: "", nats.Url);

        var error = Record.Exception(() => host.Start());

        Assert.NotNull(error);
        Assert.Contains(Messages(error), message => message.Contains("ConnectionStrings:Identity", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Production_WithoutAnEncryptionKey_FailsTheStartup_AndNeverUsesTheDevelopmentStore()
    {
        var directory = TempDirectory.NewPath();
        try
        {
            await using var database = await TemporaryDatabase.CreateAsync(db);
            await using var host = new IdentityHost(
                "Production", database.ServiceConnectionString, nats.Url, keyStore: new DevelopmentKeyStore(directory), withTokenKey: false);

            var error = Record.Exception(() => host.Start());

            Assert.NotNull(error);
            Assert.Contains(Messages(error), message => message.Contains("Identity:TokenEncryption", StringComparison.Ordinal));
            Assert.False(Directory.Exists(directory), "Fuori da Development nessuna chiave di sviluppo.");
        }
        finally
        {
            TempDirectory.Delete(directory);
        }
    }

    // ------------------------------------------------------------------------------------------ chiavi di cifratura

    [Fact]
    public async Task TokenProtector_IsRegistered_WithTheConfiguredKey()
    {
        await using var host = IdentityHost.Development(db, nats);
        host.Start();

        var protector = host.Services.GetRequiredService<TokenProtector>();
        var (ciphertext, keyId) = protector.Protect("token", "contesto");

        Assert.Equal(TestKeys.DefaultKeyId, keyId);
        Assert.Equal("token", protector.Unprotect(ciphertext, keyId, "contesto"));
    }

    [Fact]
    public async Task TwoHosts_HaveDifferentEphemeralKeys_NothingIsHardCoded()
    {
        await using var first = IdentityHost.Development(db, nats);
        await using var second = IdentityHost.Development(db, nats);
        first.Start();
        second.Start();

        var (ciphertext, keyId) = first.Services.GetRequiredService<TokenProtector>().Protect("token", "contesto");

        Assert.Throws<TokenProtectionException>(
            () => second.Services.GetRequiredService<TokenProtector>().Unprotect(ciphertext, keyId, "contesto"));
    }

    [Fact]
    public async Task Development_WithoutConfiguredKey_GeneratesTheKeyOnceInTheStore_AndReusesItAtTheSecondStart()
    {
        var directory = TempDirectory.NewPath();
        var keyFile = Path.Combine(directory, DevelopmentKeyStore.TokenKeyFileName);
        try
        {
            string keyId;
            byte[] ciphertext;
            await using (var first = IdentityHost.Development(db, nats, keyStore: new DevelopmentKeyStore(directory), withTokenKey: false))
            {
                first.Start();
                (ciphertext, keyId) = first.Services.GetRequiredService<TokenProtector>().Protect("token", "contesto");
            }

            var created = File.ReadAllBytes(keyFile);
            var writtenAt = File.GetLastWriteTimeUtc(keyFile);
            Assert.Equal(32, created.Length);

            await using (var second = IdentityHost.Development(db, nats, keyStore: new DevelopmentKeyStore(directory), withTokenKey: false))
            {
                second.Start();
                var protector = second.Services.GetRequiredService<TokenProtector>();

                Assert.Equal("token", protector.Unprotect(ciphertext, keyId, "contesto"));   // stessa chiave
            }

            Assert.Equal(created, File.ReadAllBytes(keyFile));                                // non riscritta
            Assert.Equal(writtenAt, File.GetLastWriteTimeUtc(keyFile));
            Assert.Equal([DevelopmentKeyStore.TokenKeyFileName], Directory.GetFiles(directory).Select(Path.GetFileName));
        }
        finally
        {
            TempDirectory.Delete(directory);
        }
    }

    [Fact]
    public async Task Development_RegistersTheDevelopmentKeyStore_OutsideAndForbiddingTheRepository()
    {
        // Senza sostituire l'archivio (nessun I/O: la chiave e' configurata): verifica il cablaggio di Program.cs.
        await using var host = IdentityHost.Development(db, nats, realKeyStore: true);
        host.Start();

        var store = host.Services.GetRequiredService<DevelopmentKeyStore>();

        Assert.Equal("identity-dev", Path.GetFileName(store.Directory));
        Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), store.Directory, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            Path.GetFullPath(RepositoryRoot.Path).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(store.ForbiddenRoot!).TrimEnd(Path.DirectorySeparatorChar),
            ignoreCase: OperatingSystem.IsWindows());
    }

    [Fact]
    public async Task Production_DoesNotRegisterTheDevelopmentKeyStore()
    {
        await using var database = await TemporaryDatabase.CreateAsync(db);
        await using var host = new IdentityHost(
            "Production", database.ServiceConnectionString, nats.Url, realKeyStore: true);
        host.Start();

        Assert.Null(host.Services.GetService<DevelopmentKeyStore>());
    }

    [Fact]
    public async Task Development_WithoutConfiguredKey_NeverWritesInsideTheRepository()
    {
        var directory = TempDirectory.NewPath();
        var before = RepositoryFiles();
        try
        {
            await using var host = IdentityHost.Development(db, nats, keyStore: new DevelopmentKeyStore(directory), withTokenKey: false);
            host.Start();

            Assert.True(File.Exists(Path.Combine(directory, DevelopmentKeyStore.TokenKeyFileName)));
            Assert.False(Path.GetFullPath(directory).StartsWith(Path.GetFullPath(RepositoryRoot.Path), StringComparison.OrdinalIgnoreCase));
            Assert.Equal(before, RepositoryFiles());   // nessun file nuovo nel repository (token-key e simili)
        }
        finally
        {
            TempDirectory.Delete(directory);
        }
    }

    // File di chiavi nel repository: radice (solo il livello) e cartella del servizio (senza bin e obj, che non sono sorgenti).
    private static List<string> RepositoryFiles() =>
        Directory.EnumerateFiles(RepositoryRoot.Path, "token-key*", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(
                Path.Combine(RepositoryRoot.Path, "src", "services", "identity"), "token-key*", SearchOption.AllDirectories))
            .Order(StringComparer.Ordinal)
            .ToList();
}
