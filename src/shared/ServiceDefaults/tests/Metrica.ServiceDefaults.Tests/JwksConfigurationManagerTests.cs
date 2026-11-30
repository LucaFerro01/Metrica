using System.Net;
using System.Security.Cryptography;
using Metrica.TestInfrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Metrica.ServiceDefaults.Tests;

/// <summary>
/// Cache, ricarica per <c>kid</c> sconosciuto e comportamento in caso di errore del gestore delle chiavi (DEC-006).
/// Il tempo e' quello di un orologio manuale: le soglie (5 minuti, 30 secondi, 1 secondo) si provano senza attese.
/// </summary>
[Trait("Category", "Auth")]
public sealed class JwksConfigurationManagerTests
{
    private const string Issuer = "http://localhost:5173/api/identity";

    private static AuthOptions Options(TestJwksServer server, string? baseAddress = null) =>
        new() { Issuer = Issuer, BackchannelAddress = baseAddress ?? server.BaseAddress };

    private static JwksConfigurationManager Manager(
        TestJwksServer server,
        TimeProvider time,
        InMemoryLoggerProvider? logs = null,
        TimeSpan? requestTimeout = null,
        string? baseAddress = null,
        HttpClient? client = null)
    {
        var factory = LoggerFactory.Create(b => { if (logs is not null) b.AddProvider(logs); });
        // Per difetto lo stesso client di produzione (nessun redirect, timeout): i test provano la configurazione vera.
        return new JwksConfigurationManager(
            Options(server, baseAddress), client ?? JwksConfigurationManager.CreateHttpClient(), time,
            factory.CreateLogger("Test"), requestTimeout, disposeHttpClient: true);
    }

    /// <summary>Gestore HTTP finto: serve un documento e permette al test di agganciarsi a ogni richiesta.</summary>
    private sealed class StubHandler(Func<int, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(Interlocked.Increment(ref _calls));
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Failure() => new(HttpStatusCode.InternalServerError);

    [Theory]
    [InlineData("http://127.0.0.1:5083", true)]
    [InlineData("http://localhost:5083/", true)]
    [InlineData("https://identity.internal.example", false)]
    public async Task TheRequest_CarriesForwardedProtoHttps_OnlyOnAnHttpBackchannel(string address, bool expected)
    {
        using var key = new TestTokenIssuer();
        string? header = null;
        var stub = new StubHandler(_ => Task.FromResult(Json(TestTokenIssuer.JwksJsonFor(key))));
        var capturing = new HeaderCapture(stub, request =>
            header = request.Headers.TryGetValues("X-Forwarded-Proto", out var values) ? string.Join(',', values) : null);
        await using var server = await TestJwksServer.StartAsync(key);
        using var manager = Manager(
            server, new ManualTimeProvider(), baseAddress: address, client: JwksConfigurationManager.CreateHttpClient(capturing));

        await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Equal(expected ? "https" : null, header);
    }

    private sealed class HeaderCapture(HttpMessageHandler inner, Action<HttpRequestMessage> capture) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            capture(request);
            return base.SendAsync(request, cancellationToken);
        }
    }

    [Fact]
    public async Task FirstCall_DownloadsKeys_AndFixesTheIssuer()
    {
        using var key = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(key);
        using var manager = Manager(server, new ManualTimeProvider());

        var configuration = await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Equal(Issuer, configuration.Issuer);
        var signingKey = Assert.Single(configuration.SigningKeys);
        Assert.Equal(key.KeyId, signingKey.KeyId);
        Assert.Equal(1, server.RequestCount);
    }

    [Fact]
    public async Task WithinTheCacheLifetime_DoesNotDownloadAgain()
    {
        using var key = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(key);
        var time = new ManualTimeProvider();
        using var manager = Manager(server, time);

        await manager.GetConfigurationAsync(CancellationToken.None);
        time.Advance(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(59));
        await manager.GetConfigurationAsync(CancellationToken.None);
        await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Equal(1, server.RequestCount);
    }

    [Fact]
    public async Task AfterTheCacheLifetime_DownloadsAgainOnce()
    {
        using var key = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(key);
        var time = new ManualTimeProvider();
        using var manager = Manager(server, time);

        await manager.GetConfigurationAsync(CancellationToken.None);
        time.Advance(TimeSpan.FromMinutes(5));
        await manager.GetConfigurationAsync(CancellationToken.None);
        await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Equal(2, server.RequestCount);
    }

    [Fact]
    public async Task ConcurrentFirstCalls_ShareASingleDownload()
    {
        using var key = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(key);
        using var manager = Manager(server, new ManualTimeProvider());

        var results = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => manager.GetConfigurationAsync(CancellationToken.None)));

        Assert.All(results, configuration => Assert.Single(configuration.SigningKeys));
        Assert.Equal(1, server.RequestCount);
    }

    [Fact]
    public async Task RequestRefresh_After30Seconds_ReloadsExactlyOnce_AndPicksUpTheNewKey()
    {
        using var oldKey = new TestTokenIssuer();
        using var newKey = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(oldKey);
        var time = new ManualTimeProvider();
        using var manager = Manager(server, time);
        await manager.GetConfigurationAsync(CancellationToken.None);

        server.UseKeys(newKey);
        time.Advance(TimeSpan.FromSeconds(30));
        manager.RequestRefresh();
        manager.RequestRefresh(); // ripetuta: un solo ricaricamento
        var reloaded = await manager.GetConfigurationAsync(CancellationToken.None);
        await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Equal(2, server.RequestCount);
        Assert.Equal(newKey.KeyId, Assert.Single(reloaded.SigningKeys).KeyId);
    }

    [Fact]
    public async Task RequestRefresh_Before30Seconds_DoesNotReload_ThenReloadsAsSoonAsAllowed()
    {
        using var oldKey = new TestTokenIssuer();
        using var newKey = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(oldKey);
        var time = new ManualTimeProvider();
        using var manager = Manager(server, time);
        await manager.GetConfigurationAsync(CancellationToken.None);

        server.UseKeys(newKey);
        time.Advance(TimeSpan.FromSeconds(29));
        for (var i = 0; i < 5; i++)
        {
            manager.RequestRefresh();
            var cached = await manager.GetConfigurationAsync(CancellationToken.None);
            Assert.Equal(oldKey.KeyId, Assert.Single(cached.SigningKeys).KeyId);
        }

        Assert.Equal(1, server.RequestCount);

        time.Advance(TimeSpan.FromSeconds(1));
        var reloaded = await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Equal(2, server.RequestCount);
        Assert.Equal(newKey.KeyId, Assert.Single(reloaded.SigningKeys).KeyId);
    }

    [Fact]
    public async Task DownloadFails_WithCache_KeepsServingTheCachedKeys_AndRetriesNoMoreThanEvery30Seconds()
    {
        using var key = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(key);
        var time = new ManualTimeProvider();
        using var manager = Manager(server, time);
        await manager.GetConfigurationAsync(CancellationToken.None);

        server.Behavior = JwksBehavior.ServerError;
        time.Advance(TimeSpan.FromMinutes(6));
        for (var i = 0; i < 5; i++)
        {
            var configuration = await manager.GetConfigurationAsync(CancellationToken.None);
            Assert.Equal(key.KeyId, Assert.Single(configuration.SigningKeys).KeyId);
        }

        Assert.Equal(2, server.RequestCount); // il primo download e un solo tentativo fallito

        time.Advance(TimeSpan.FromSeconds(30));
        await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Equal(3, server.RequestCount);
    }

    [Fact]
    public async Task ServerUnreachable_WithCache_KeepsServingTheCachedKeys()
    {
        using var key = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(key);
        var time = new ManualTimeProvider();
        using var manager = Manager(server, time);
        await manager.GetConfigurationAsync(CancellationToken.None);

        await server.StopAsync();
        time.Advance(TimeSpan.FromMinutes(6));
        var configuration = await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Equal(key.KeyId, Assert.Single(configuration.SigningKeys).KeyId);
    }

    [Fact]
    public async Task DownloadFails_WithoutCache_ReturnsNoKeys_AndRetriesAfterOneSecond()
    {
        using var key = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(key);
        server.Behavior = JwksBehavior.ServerError;
        var time = new ManualTimeProvider();
        using var manager = Manager(server, time);

        var first = await manager.GetConfigurationAsync(CancellationToken.None);
        var second = await manager.GetConfigurationAsync(CancellationToken.None);

        // Nessuna chiave: nessun token si puo' verificare (401 per chiunque). Non e' un'eccezione: JwtBearer la farebbe 500.
        Assert.Empty(first.SigningKeys);
        Assert.Empty(second.SigningKeys);
        Assert.Equal(Issuer, first.Issuer);
        Assert.Equal(1, server.RequestCount); // nessuna raffica contro un servizio che non risponde

        server.Behavior = JwksBehavior.Normal;
        time.Advance(TimeSpan.FromSeconds(1));
        var configuration = await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Equal(2, server.RequestCount);
        Assert.Single(configuration.SigningKeys);
    }

    [Theory]
    [InlineData(JwksBehavior.InvalidJson)]
    [InlineData(JwksBehavior.EmptyKeySet)]
    [InlineData(JwksBehavior.ServerError)]
    public async Task BadResponse_WithoutCache_IsAFailure_AndGivesNoKeys(JwksBehavior behavior)
    {
        using var key = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(key);
        server.Behavior = behavior;
        using var manager = Manager(server, new ManualTimeProvider());

        var configuration = await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Empty(configuration.SigningKeys);
    }

    [Theory]
    [InlineData(JwksBehavior.InvalidJson)]
    [InlineData(JwksBehavior.EmptyKeySet)]
    public async Task BadResponse_WithCache_DoesNotReplaceTheCachedKeys(JwksBehavior behavior)
    {
        using var key = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(key);
        var time = new ManualTimeProvider();
        using var manager = Manager(server, time);
        await manager.GetConfigurationAsync(CancellationToken.None);

        server.Behavior = behavior;
        time.Advance(TimeSpan.FromMinutes(6));
        var configuration = await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Equal(2, server.RequestCount);
        Assert.Equal(key.KeyId, Assert.Single(configuration.SigningKeys).KeyId);
    }

    [Fact]
    public async Task OnlyRsaKeysAreKept()
    {
        using var key = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(key);
        var rsa = System.Text.Json.JsonDocument.Parse(key.JwksJson).RootElement.GetProperty("keys")[0].GetRawText();
        server.UseRawJson($"{{\"keys\":[{{\"kty\":\"oct\",\"kid\":\"simmetrica\",\"k\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\"}},{rsa}]}}");
        using var manager = Manager(server, new ManualTimeProvider());

        var configuration = await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Equal(key.KeyId, Assert.Single(configuration.SigningKeys).KeyId);
    }

    [Fact]
    public async Task Hanging_Server_IsAbandonedAfterTheTimeout()
    {
        using var key = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(key);
        server.Behavior = JwksBehavior.Hang;
        using var manager = Manager(server, new ManualTimeProvider(), requestTimeout: TimeSpan.FromMilliseconds(300));

        var started = System.Diagnostics.Stopwatch.StartNew();
        var configuration = await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Empty(configuration.SigningKeys);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(5), $"il timeout non ha interrotto la richiesta ({started.Elapsed})");
        Assert.Equal(1, server.RequestCount);
    }

    [Fact]
    public void DefaultRequestTimeout_Is5Seconds() =>
        Assert.Equal(TimeSpan.FromSeconds(5), JwksConfigurationManager.DefaultRequestTimeout);

    [Fact]
    public async Task CallerCancellation_IsNotAFailureAndDoesNotStartTheBackoff()
    {
        using var key = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(key);
        server.Behavior = JwksBehavior.Hang;
        var time = new ManualTimeProvider();
        using var manager = Manager(server, time);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.GetConfigurationAsync(cancellation.Token));

        server.Behavior = JwksBehavior.Normal;
        var configuration = await manager.GetConfigurationAsync(CancellationToken.None); // subito, senza attendere 1 s

        Assert.Single(configuration.SigningKeys);
    }

    [Fact]
    public async Task Logs_NeverContainTheAddressOrItsCredentials()
    {
        using var key = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(key);
        var logs = new InMemoryLoggerProvider();
        var withCredentials = server.BaseAddress.Replace("http://", "http://utente:zzcred-riservato@", StringComparison.Ordinal);
        var time = new ManualTimeProvider();
        using var manager = Manager(server, time, logs, baseAddress: withCredentials);
        await manager.GetConfigurationAsync(CancellationToken.None);

        await server.StopAsync();
        time.Advance(TimeSpan.FromMinutes(6));
        await manager.GetConfigurationAsync(CancellationToken.None); // fallisce: connessione rifiutata, usa la cache

        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Warning); // il fallimento e' stato registrato...
        Assert.All(logs.Entries, e =>
        {
            Assert.DoesNotContain("zzcred-riservato", e.AllText); // ...ma senza credenziali
            Assert.DoesNotContain("utente", e.AllText);
            Assert.DoesNotContain(".well-known", e.AllText);
            Assert.DoesNotContain("127.0.0.1", e.AllText);
        });
    }

    [Fact]
    public async Task Configuration_IsUsableAsSigningKeyForTokensOfTheIssuer()
    {
        using var key = new TestTokenIssuer(issuer: Issuer);
        await using var server = await TestJwksServer.StartAsync(key);
        using var manager = Manager(server, new ManualTimeProvider());
        var configuration = await manager.GetConfigurationAsync(CancellationToken.None);
        var token = key.Create(Guid.NewGuid(), "metrica-test-api");

        var result = await new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler().ValidateTokenAsync(token,
            new TokenValidationParameters
            {
                ValidIssuer = configuration.Issuer,
                ValidAudience = "metrica-test-api",
                IssuerSigningKeys = configuration.SigningKeys,
            });

        Assert.True(result.IsValid, result.Exception?.Message);
    }

    // --- DEC-020: tetto sulla risposta, nessun redirect ---------------------------------------------------------

    [Fact]
    public async Task ResponseOverOneMebibyte_IsRejected_AsAFailedDownload()
    {
        using var key = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(key);
        server.Behavior = JwksBehavior.Oversized; // documento valido, ma seguito da oltre 1 MiB di spazi
        using var manager = Manager(server, new ManualTimeProvider());

        var configuration = await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Empty(configuration.SigningKeys);
        Assert.Equal(1, server.RequestCount);
    }

    [Fact]
    public async Task ResponseOverOneMebibyte_WithCache_KeepsTheCachedKeys()
    {
        using var key = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(key);
        var time = new ManualTimeProvider();
        using var manager = Manager(server, time);
        await manager.GetConfigurationAsync(CancellationToken.None);

        server.Behavior = JwksBehavior.Oversized;
        time.Advance(TimeSpan.FromMinutes(6));
        var configuration = await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Equal(2, server.RequestCount);
        Assert.Equal(key.KeyId, Assert.Single(configuration.SigningKeys).KeyId);
    }

    [Fact]
    public async Task ResponseWithoutContentLength_OverOneMebibyte_IsRejectedWhileReading()
    {
        var oversized = new string(' ', JwksConfigurationManager.MaxResponseBytes + 1);
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(oversized))), // senza Content-Length
        }));
        using var key = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(key);
        using var manager = Manager(server, new ManualTimeProvider(), client: JwksConfigurationManager.CreateHttpClient(handler));

        var configuration = await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Empty(configuration.SigningKeys);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Redirect_IsNotFollowed_AndIsAFailedDownload()
    {
        using var key = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(key);
        server.Behavior = JwksBehavior.Redirect;
        using var manager = Manager(server, new ManualTimeProvider());

        var configuration = await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Empty(configuration.SigningKeys);
        Assert.Equal(1, server.RequestCount);
        Assert.Equal(0, server.RedirectedRequestCount); // il bersaglio del redirect non e' mai stato contattato
    }

    // --- DEC-020: chiavi malformate ------------------------------------------------------------------------------

    public static TheoryData<string, string> MalformedRsaKeys => new()
    {
        { "senza modulo", "{\"kty\":\"RSA\",\"use\":\"sig\",\"kid\":\"rotta\",\"e\":\"AQAB\"}" },
        { "senza esponente", "{\"kty\":\"RSA\",\"use\":\"sig\",\"kid\":\"rotta\",\"n\":\"AQAB\"}" },
        { "modulo troppo corto (debole)", "{\"kty\":\"RSA\",\"use\":\"sig\",\"kid\":\"rotta\",\"n\":\"AQABAQAB\",\"e\":\"AQAB\"}" },
        { "modulo non base64url", "{\"kty\":\"RSA\",\"use\":\"sig\",\"kid\":\"rotta\",\"n\":\"!!!non base64!!!\",\"e\":\"AQAB\"}" },
    };

    [Theory]
    [MemberData(nameof(MalformedRsaKeys))]
    public async Task DocumentWithAMalformedRsaKey_IsRejectedWhole_AndTheGoodKeysStay(string caseName, string badKey)
    {
        _ = caseName;
        using var good = new TestTokenIssuer();
        using var next = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(good);
        var time = new ManualTimeProvider();
        using var manager = Manager(server, time);
        await manager.GetConfigurationAsync(CancellationToken.None);

        // Il documento nuovo ha una chiave buona e una malformata: non deve essere accettato nemmeno in parte.
        var nextKey = System.Text.Json.JsonDocument.Parse(next.JwksJson).RootElement.GetProperty("keys")[0].GetRawText();
        server.UseRawJson($"{{\"keys\":[{nextKey},{badKey}]}}");
        time.Advance(TimeSpan.FromMinutes(6));
        var configuration = await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Equal(2, server.RequestCount);
        Assert.Equal(good.KeyId, Assert.Single(configuration.SigningKeys).KeyId);
    }

    [Fact]
    public async Task DocumentWithAMalformedRsaKey_WithoutCache_GivesNoKeys()
    {
        using var good = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(good);
        var goodKey = System.Text.Json.JsonDocument.Parse(good.JwksJson).RootElement.GetProperty("keys")[0].GetRawText();
        server.UseRawJson($"{{\"keys\":[{goodKey},{{\"kty\":\"RSA\",\"kid\":\"rotta\",\"e\":\"AQAB\"}}]}}");
        using var manager = Manager(server, new ManualTimeProvider());

        var configuration = await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Empty(configuration.SigningKeys);
    }

    // --- DEC-020: dimensione minima delle chiavi RSA (2048 bit, come la chiave di firma di identity, DEC-009) -------------

    /// <summary>Emittente con una chiave RSA della dimensione indicata (fornita come PEM al costruttore).</summary>
    private static TestTokenIssuer IssuerWithKeyOfBits(int bits)
    {
        using var rsa = RSA.Create(bits);
        return new TestTokenIssuer(rsa.ExportPkcs8PrivateKeyPem());
    }

    [Fact]
    public async Task Rsa2048Key_IsAccepted()
    {
        using var key = IssuerWithKeyOfBits(2048);
        await using var server = await TestJwksServer.StartAsync(key);
        using var manager = Manager(server, new ManualTimeProvider());

        var configuration = await manager.GetConfigurationAsync(CancellationToken.None);

        var signingKey = Assert.IsType<RsaSecurityKey>(Assert.Single(configuration.SigningKeys));
        Assert.Equal(2048, signingKey.Parameters.Modulus!.Length * 8);
        Assert.Equal(key.KeyId, signingKey.KeyId);
    }

    [Fact]
    public async Task Rsa1024Key_IsRejected_AndThePreviousKeysStay()
    {
        using var good = new TestTokenIssuer();
        using var weak = IssuerWithKeyOfBits(1024);
        await using var server = await TestJwksServer.StartAsync(good);
        var time = new ManualTimeProvider();
        using var manager = Manager(server, time);
        await manager.GetConfigurationAsync(CancellationToken.None);

        server.UseKeys(weak); // documento valido ma con la sola chiave da 1024 bit
        time.Advance(TimeSpan.FromMinutes(6));
        var configuration = await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Equal(2, server.RequestCount); // il documento e' stato scaricato e poi rifiutato
        Assert.Equal(good.KeyId, Assert.Single(configuration.SigningKeys).KeyId);
    }

    [Fact]
    public async Task Rsa1024Key_NextToAGoodOne_RejectsTheWholeDocument()
    {
        using var good = new TestTokenIssuer();
        using var next = new TestTokenIssuer();
        using var weak = IssuerWithKeyOfBits(1024);
        await using var server = await TestJwksServer.StartAsync(good);
        var time = new ManualTimeProvider();
        using var manager = Manager(server, time);
        await manager.GetConfigurationAsync(CancellationToken.None);

        server.UseKeys(next, weak);
        time.Advance(TimeSpan.FromMinutes(6));
        var configuration = await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Equal(good.KeyId, Assert.Single(configuration.SigningKeys).KeyId); // nemmeno la chiave buona del documento nuovo
    }

    [Fact]
    public async Task Rsa1024Key_WithLeadingZerosInTheModulus_IsRejected_NotCountedByByteLength()
    {
        // Modulo da 1024 bit riempito di zeri iniziali fino a 258 byte (lunghezza apparente 2064 bit): resta una chiave debole.
        using var good = new TestTokenIssuer();
        using var weak = IssuerWithKeyOfBits(1024);
        var element = System.Text.Json.Nodes.JsonNode.Parse(weak.JwksJson)!["keys"]![0]!.AsObject();
        var modulus = Microsoft.IdentityModel.Tokens.Base64UrlEncoder.DecodeBytes((string)element["n"]!);
        element["n"] = Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode([.. new byte[258 - modulus.Length], .. modulus]);
        await using var server = await TestJwksServer.StartAsync(good);
        var time = new ManualTimeProvider();
        using var manager = Manager(server, time);
        await manager.GetConfigurationAsync(CancellationToken.None);

        server.UseRawJson($"{{\"keys\":[{element.ToJsonString()}]}}");
        time.Advance(TimeSpan.FromMinutes(6));
        var configuration = await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Equal(2, server.RequestCount);
        Assert.Equal(good.KeyId, Assert.Single(configuration.SigningKeys).KeyId); // il documento e' stato rifiutato
    }

    [Fact]
    public async Task Rsa1024Key_WithoutCache_GivesNoKeys()
    {
        using var weak = IssuerWithKeyOfBits(1024);
        await using var server = await TestJwksServer.StartAsync(weak);
        using var manager = Manager(server, new ManualTimeProvider());

        var configuration = await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Empty(configuration.SigningKeys);
    }

    // --- DEC-020: ritentativi e richieste di ricarica ------------------------------------------------------------

    [Fact]
    public async Task SlowFailure_WithoutCache_TimesTheRetryFromTheEndOfTheAttempt()
    {
        // Il tentativo "dura" 10 s di orologio e fallisce: l'attesa di 1 s parte da DOPO il fallimento, non dall'inizio.
        var time = new ManualTimeProvider();
        var handler = new StubHandler(_ =>
        {
            time.Advance(TimeSpan.FromSeconds(10));
            return Task.FromResult(Failure());
        });
        using var key = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(key);
        using var manager = Manager(server, time, client: JwksConfigurationManager.CreateHttpClient(handler));

        await manager.GetConfigurationAsync(CancellationToken.None);
        await manager.GetConfigurationAsync(CancellationToken.None);
        await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Equal(1, handler.Calls);

        time.Advance(TimeSpan.FromSeconds(1));
        await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task SlowFailure_WithCache_TimesTheRetryFromTheEndOfTheAttempt()
    {
        using var key = new TestTokenIssuer();
        var time = new ManualTimeProvider();
        var handler = new StubHandler(call =>
        {
            if (call == 1)
            {
                return Task.FromResult(Json(key.JwksJson));
            }

            time.Advance(TimeSpan.FromSeconds(40)); // il tentativo fallito dura piu' dell'intervallo minimo
            return Task.FromResult(Failure());
        });
        await using var server = await TestJwksServer.StartAsync(key);
        using var manager = Manager(server, time, client: JwksConfigurationManager.CreateHttpClient(handler));
        await manager.GetConfigurationAsync(CancellationToken.None);

        time.Advance(TimeSpan.FromMinutes(6));
        for (var i = 0; i < 4; i++)
        {
            Assert.Single((await manager.GetConfigurationAsync(CancellationToken.None)).SigningKeys);
        }

        Assert.Equal(2, handler.Calls); // il primo caricamento e un solo tentativo fallito, non uno a richiesta
    }

    [Fact]
    public async Task RequestsQueuedBehindAHangingDownload_DoNotEachStartTheirOwn()
    {
        using var key = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(key);
        server.Behavior = JwksBehavior.Hang;
        using var manager = Manager(server, new ManualTimeProvider(), requestTimeout: TimeSpan.FromMilliseconds(400));

        var started = System.Diagnostics.Stopwatch.StartNew();
        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => manager.GetConfigurationAsync(CancellationToken.None)));

        Assert.All(results, configuration => Assert.Empty(configuration.SigningKeys));
        Assert.Equal(1, server.RequestCount);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(3), $"le richieste in coda hanno fatto un download ciascuna ({started.Elapsed})");
    }

    [Fact]
    public async Task RefreshRequestedDuringADownload_IsNotLost()
    {
        using var key = new TestTokenIssuer();
        var time = new ManualTimeProvider();
        JwksConfigurationManager? manager = null;
        var handler = new StubHandler(call =>
        {
            if (call == 1)
            {
                manager!.RequestRefresh(); // un kid sconosciuto arriva mentre si sta scaricando
            }

            return Task.FromResult(Json(key.JwksJson));
        });
        await using var server = await TestJwksServer.StartAsync(key);
        manager = Manager(server, time, client: JwksConfigurationManager.CreateHttpClient(handler));
        using var owned = manager;

        await manager.GetConfigurationAsync(CancellationToken.None); // primo caricamento, con la richiesta arrivata durante
        await manager.GetConfigurationAsync(CancellationToken.None); // troppo presto (< 30 s): nessuna ricarica
        Assert.Equal(1, handler.Calls);

        time.Advance(TimeSpan.FromSeconds(30));
        await manager.GetConfigurationAsync(CancellationToken.None); // la richiesta era rimasta in attesa

        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task CallerCancellationDuringARequestedRefresh_KeepsTheRefreshPending()
    {
        // Una richiesta di ricarica (kid sconosciuto) non si perde se il chiamante che l'ha avviata rinuncia al download.
        using var oldKey = new TestTokenIssuer();
        using var newKey = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(oldKey);
        var time = new ManualTimeProvider();
        using var manager = Manager(server, time);
        await manager.GetConfigurationAsync(CancellationToken.None);
        server.UseKeys(newKey);
        time.Advance(TimeSpan.FromSeconds(30));
        manager.RequestRefresh();
        server.Behavior = JwksBehavior.Hang;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.GetConfigurationAsync(cancellation.Token));

        server.Behavior = JwksBehavior.Normal;
        var reloaded = await manager.GetConfigurationAsync(CancellationToken.None); // la cache e' giovane: ricarica solo per la richiesta rimasta

        Assert.Equal(newKey.KeyId, Assert.Single(reloaded.SigningKeys).KeyId);
    }

    [Fact]
    public async Task IntervalsAreMeasuredWithTheMonotonicClock_NotTheWallClock()
    {
        // L'ora UTC salta indietro di un'ora (correzione dell'orologio): cache e intervalli non ne risentono.
        using var key = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(key);
        var time = new SkewedWallClock();
        using var manager = Manager(server, time);

        await manager.GetConfigurationAsync(CancellationToken.None);
        time.JumpWallClock(TimeSpan.FromHours(-1));
        await manager.GetConfigurationAsync(CancellationToken.None);
        time.JumpWallClock(TimeSpan.FromDays(1));
        await manager.GetConfigurationAsync(CancellationToken.None);

        Assert.Equal(1, server.RequestCount);
    }

    private sealed class SkewedWallClock : TimeProvider
    {
        private TimeSpan _offset;

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _offset;

        public void JumpWallClock(TimeSpan by) => _offset += by;
    }
}
