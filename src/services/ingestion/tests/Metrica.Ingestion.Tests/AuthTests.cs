using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Metrica.Contracts;
using Metrica.TestInfrastructure;

namespace Metrica.Ingestion.Tests;

/// <summary>
/// Autenticazione con token firmati da <c>identity</c> (REQ-015, REQ-016, DEC-007, DEC-008) sull'host reale di
/// <c>ingestion</c>, SENZA <c>Dev:UserId</c> (salvo dove il test lo dice): l'utente viene solo da un token valido per
/// l'audience <c>metrica-ingestion</c>. Le chiavi sono quelle di un <see cref="TestTokenIssuer"/> servite da un
/// <see cref="TestJwksServer"/> in processo.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Auth")]
public sealed class AuthTests(TimescaleFixture db, NatsFixture nats)
{
    private static Dictionary<string, string?> AuthSettings(TestTokenIssuer issuer, TestJwksServer jwks) => new()
    {
        ["Auth:Issuer"] = issuer.Issuer,
        ["Auth:BackchannelAddress"] = jwks.BaseAddress,
    };

    /// <summary>
    /// <c>POST /uploads</c> con un file nuovo, il token (se presente) e, se richiesto, l'identita' di un'altra persona
    /// in query, intestazione e campi del form.
    /// </summary>
    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, string? token, Guid? impostor = null, byte[]? content = null)
    {
        var fields = impostor is { } victim
            ? new Dictionary<string, string> { ["userId"] = victim.ToString(), ["user_id"] = victim.ToString() }
            : null;
        using var form = UploadRequests.Form("a.gpx", content ?? UploadSamples.Run(), fields);
        using var request = new HttpRequestMessage(HttpMethod.Post, impostor is { } v ? $"/uploads?userId={v}" : "/uploads") { Content = form };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (impostor is { } victimId)
        {
            request.Headers.Add("X-User-Id", victimId.ToString());
        }

        return await client.SendAsync(request);
    }

    /// <summary>Host in Development senza identita' fissa: valgono solo i token.</summary>
    private IngestionHost TokenHost(TestTokenIssuer issuer, TestJwksServer jwks) =>
        IngestionHost.Development(db, nats, startupSettings: AuthSettings(issuer, jwks), withoutDevUser: true);

    [Fact]
    public async Task ValidToken_UploadsForTheUserOfTheToken_AndTwoTokensAreIsolated()
    {
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var host = TokenHost(issuer, jwks);
        using var client = host.Start();
        var content = UploadSamples.Run(); // lo stesso file: la deduplicazione e' per utente

        using var forAlice = await UploadAsync(client, issuer.Create(alice, ApiAudiences.Ingestion), content: content);
        var aliceUploads = await UploadDb.UploadsAsync(db, alice);
        var bobBefore = await UploadDb.UploadsAsync(db, bob);
        using var forBob = await UploadAsync(client, issuer.Create(bob, ApiAudiences.Ingestion), content: content);

        Assert.Equal(HttpStatusCode.Accepted, forAlice.StatusCode);
        Assert.Equal(alice, Assert.Single(aliceUploads).UserId);
        Assert.Empty(bobBefore); // il caricamento di Alice non ha toccato Bob
        Assert.Equal(HttpStatusCode.Accepted, forBob.StatusCode); // per Bob il file e' nuovo (non e' un duplicato di Alice)
        Assert.Equal(bob, Assert.Single(await UploadDb.UploadsAsync(db, bob)).UserId);
        Assert.Equal(alice, Assert.Single(await UploadDb.OutboxAsync(db, alice)).Envelope.UserId);
        Assert.Equal(bob, Assert.Single(await UploadDb.OutboxAsync(db, bob)).Envelope.UserId);
    }

    [Fact]
    public async Task EveryDefectiveOrMissingToken_Returns401_WritesNothing_EvenWithUserIdAndXUserIdOfTheVictim()
    {
        var (victim, caller) = (Guid.NewGuid(), Guid.NewGuid());
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var host = TokenHost(issuer, jwks);
        using var client = host.Start();

        // Controllo: lo stesso host accetta un token valido, quindi i 401 qui sotto sono dovuti ai difetti.
        using var control = await UploadAsync(client, issuer.Create(caller, ApiAudiences.Ingestion));
        Assert.Equal(HttpStatusCode.Accepted, control.StatusCode);

        var tokens = new List<(string Case, string? Token)> { ("assente", null), ("spazzatura", "abc") };
        tokens.AddRange(Enum.GetValues<TokenDefect>().Where(d => d != TokenDefect.None)
            .Select(d => (d.ToString(), (string?)issuer.Create(victim, ApiAudiences.Ingestion, defect: d))));
        tokens.Add(("audience dell'altro servizio", issuer.Create(victim, ApiAudiences.Activities)));
        foreach (var (name, token) in tokens)
        {
            using var response = await UploadAsync(client, token, impostor: victim);

            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{name}: atteso 401, ricevuto {(int)response.StatusCode}");
        }

        await UploadDb.AssertNothingWrittenAsync(db, victim);
    }

    [Fact]
    public async Task ValidTokenOfTheOtherServicesAudience_IsRejected_WhileTheOwnAudienceIsAccepted()
    {
        var user = Guid.NewGuid();
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var host = TokenHost(issuer, jwks);
        using var client = host.Start();

        using var other = await UploadAsync(client, issuer.Create(user, ApiAudiences.Activities));
        await UploadDb.AssertNothingWrittenAsync(db, user);
        using var own = await UploadAsync(client, issuer.Create(user, ApiAudiences.Ingestion));

        Assert.Equal(HttpStatusCode.Unauthorized, other.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, own.StatusCode);
    }

    [Fact]
    public async Task WithDevUserId_TheFixedUserIsUsedAsBefore_AndTokensAreIgnored()
    {
        var (fixedUser, other) = (Guid.NewGuid(), Guid.NewGuid());
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        // Dev:UserId esplicito (UseSetting) in Development, con anche la sezione Auth valida: vince l'identita' fissa.
        await using var host = IngestionHost.Development(db, nats, userId: fixedUser, startupSettings: AuthSettings(issuer, jwks));
        using var client = host.Start();

        using var noToken = await UploadAsync(client, null);
        using var withOtherUsersToken = await UploadAsync(client, issuer.Create(other, ApiAudiences.Ingestion));

        Assert.Equal(HttpStatusCode.Accepted, noToken.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, withOtherUsersToken.StatusCode);
        Assert.Equal(2, (await UploadDb.UploadsAsync(db, fixedUser)).Count);
        await UploadDb.AssertNothingWrittenAsync(db, other);
        Assert.Equal(0, jwks.RequestCount); // l'identita' fissa non contatta identity
    }

    [Fact]
    public async Task Development_WithoutDevUserIdAndWithoutAuth_FailsStartup_NamingTheKeys()
    {
        // I file reali portano la sezione Auth: la si svuota per provare l'avvio senza nessuna delle due configurazioni.
        var blank = new Dictionary<string, string?> { ["Auth:Issuer"] = "", ["Auth:BackchannelAddress"] = "" };
        await using var host = IngestionHost.Development(db, nats, startupSettings: blank, withoutDevUser: true);

        var failure = Assert.ThrowsAny<Exception>(() => host.Start());

        Assert.Contains("Dev:UserId", failure.ToString());
        Assert.Contains("Auth:Issuer", failure.ToString());
    }

    [Fact]
    public async Task Production_WithoutAuth_Returns401Always_EvenWithDevUserIdAndAValidLookingToken()
    {
        var user = Guid.NewGuid();
        using var issuer = new TestTokenIssuer();
        await using var database = await TemporaryDatabase.CreateAsync(db);
        // Dev:UserId configurato (ignorato fuori da Development) e nessuna sezione Auth: schema Deny.
        await using var host = new IngestionHost("Production", database.ServiceConnectionString, nats.Url, userId: user);
        using var client = host.Start();

        foreach (var token in new[] { null, issuer.Create(user, ApiAudiences.Ingestion), "abc" })
        {
            using var response = await UploadAsync(client, token, impostor: user);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        Assert.Equal(0, await database.CountTablesAsync("ingestion"));
    }

    [Fact]
    public async Task Production_WithAuth_AcceptsValidTokens_AndRejectsDefectiveOnes()
    {
        var user = Guid.NewGuid();
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var database = await TemporaryDatabase.CreateAsync(db);
        await using var host = new IngestionHost(
            "Production", database.ServiceConnectionString, nats.Url, startupSettings: AuthSettings(issuer, jwks));
        using var client = host.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddTransient<IStartupFilter, ProtectedEndpointStartupFilter>()))
            .CreateClient();

        using var valid = await Send(client, issuer.Create(user, ApiAudiences.Ingestion));
        using var expired = await Send(client, issuer.Create(user, ApiAudiences.Ingestion, defect: TokenDefect.Expired));
        using var otherAudience = await Send(client, issuer.Create(user, ApiAudiences.Activities));
        using var none = await Send(client, null);

        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        Assert.Equal(user.ToString(), await valid.Content.ReadAsStringAsync()); // l'utente del token
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, otherAudience.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
        Assert.Equal(0, await database.CountTablesAsync("ingestion")); // fuori da Development nessuna migrazione

        static Task<HttpResponseMessage> Send(HttpClient client, string? token)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, ProtectedEndpointStartupFilter.MePath);
            if (token is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            return client.SendAsync(request);
        }
    }

    [Fact]
    public async Task HealthLive_IsReachableWithoutToken_InJwtMode()
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var host = TokenHost(issuer, jwks);
        using var client = host.Start();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
    }

    [Fact]
    public async Task OpenApi_InProductionWithAuth_Returns404()
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var database = await TemporaryDatabase.CreateAsync(db);
        await using var host = new IngestionHost(
            "Production", database.ServiceConnectionString, nats.Url, startupSettings: AuthSettings(issuer, jwks));
        using var client = host.Start();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/openapi/v1.json")).StatusCode);
    }

    [Fact]
    public void WithoutDevUser_TogetherWithAUserId_IsRejectedByTheHost()
    {
        Assert.Throws<ArgumentException>(() => IngestionHost.Development(db, nats, userId: Guid.NewGuid(), withoutDevUser: true));
    }
}
