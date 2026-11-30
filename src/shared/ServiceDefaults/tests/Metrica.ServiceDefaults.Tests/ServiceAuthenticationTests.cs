using System.Net;
using System.Net.Http.Json;
using Metrica.TestInfrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Metrica.ServiceDefaults.Tests;

/// <summary>
/// <c>AddServiceAuthentication</c> (REQ-015, REQ-016, DEC-006, DEC-007, DEC-008): validazione dei token firmati,
/// identita' fissa solo esplicita e in Development, chiusura per difetto fuori da Development.
/// </summary>
[Trait("Category", "Auth")]
public sealed class ServiceAuthenticationTests
{
    private static readonly Guid User = AuthTestApp.UserId;
    private static readonly Guid Other = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    /// <summary>Categoria con cui <c>AddServiceAuthentication</c> registra l'avviso di autenticazione chiusa (schema Deny).</summary>
    private const string DenyWarningCategory = "Metrica.ServiceDefaults.ServiceAuthentication";

    public static TheoryData<string, TokenDefect> DefectsByEnvironment()
    {
        var data = new TheoryData<string, TokenDefect>();
        foreach (var environment in new[] { "Production", "Development" })
        {
            foreach (var defect in Enum.GetValues<TokenDefect>().Where(d => d != TokenDefect.None))
            {
                data.Add(environment, defect);
            }
        }

        return data;
    }

    // --- token validi e difettosi -------------------------------------------------------------------------------

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task ValidToken_ReturnsTheSubjectAsUserId(string environment)
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var app = await AuthTestApp.StartAsync(environment, AuthTestApp.AuthConfiguration(issuer, jwks));
        using var client = app.GetTestClient();

        var response = await client.SendAsync(AuthTestApp.Get("/me", issuer.Create(User, AuthTestApp.Audience)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(User.ToString(), await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ValidToken_KeepsTheOriginalClaimNames_NoInboundMapping()
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var app = await AuthTestApp.StartAsync("Production", AuthTestApp.AuthConfiguration(issuer, jwks));
        using var client = app.GetTestClient();

        var claims = await client.SendAsync(AuthTestApp.Get("/claims", issuer.Create(User, AuthTestApp.Audience, name: "Anna")));

        var types = (await claims.Content.ReadAsStringAsync()).Split(',');
        Assert.Contains("sub", types);
        Assert.Contains("name", types);
        Assert.DoesNotContain(types, type => type.StartsWith("http://schemas.", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(DefectsByEnvironment))]
    public async Task DefectiveToken_Returns401_WhileAValidOneIsAccepted(string environment, TokenDefect defect)
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var app = await AuthTestApp.StartAsync(environment, AuthTestApp.AuthConfiguration(issuer, jwks));
        using var client = app.GetTestClient();

        // Controllo: lo stesso host accetta un token valido, quindi il 401 e' dovuto al difetto.
        var control = await client.SendAsync(AuthTestApp.Get("/me", issuer.Create(User, AuthTestApp.Audience)));
        var defective = await client.SendAsync(
            AuthTestApp.Get("/me", issuer.Create(User, AuthTestApp.Audience, defect: defect)));

        Assert.Equal(HttpStatusCode.OK, control.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, defective.StatusCode);
        Assert.Contains(defective.Headers.WwwAuthenticate, h => h.Scheme == "Bearer");
        Assert.DoesNotContain(User.ToString(), await defective.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ExpiredToken_IsRejectedEvenWithTheDefaultSkew()
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var app = await AuthTestApp.StartAsync("Production", AuthTestApp.AuthConfiguration(issuer, jwks));
        using var client = app.GetTestClient();

        // Scaduto da 2 minuti: oltre la tolleranza predefinita di 30 s.
        var token = issuer.Create(User, AuthTestApp.Audience, lifetime: TimeSpan.FromMinutes(-2));
        var response = await client.SendAsync(AuthTestApp.Get("/me", token));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public async Task NoToken_Returns401(string environment)
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var app = await AuthTestApp.StartAsync(environment, AuthTestApp.AuthConfiguration(issuer, jwks));
        using var client = app.GetTestClient();

        var response = await client.GetAsync("/me");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains(response.Headers.WwwAuthenticate, h => h.Scheme == "Bearer");
    }

    [Fact]
    public async Task Challenge_IsOpaque_NoReasonOfTheRejectionReachesTheCaller()
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var app = await AuthTestApp.StartAsync("Production", AuthTestApp.AuthConfiguration(issuer, jwks));
        using var client = app.GetTestClient();

        foreach (var defect in new[] { TokenDefect.Expired, TokenDefect.WrongAudience, TokenDefect.WrongIssuer, TokenDefect.SignedByOtherKey })
        {
            var response = await client.SendAsync(AuthTestApp.Get("/me", issuer.Create(User, AuthTestApp.Audience, defect: defect)));

            var challenge = Assert.Single(response.Headers.WwwAuthenticate);
            Assert.Equal("Bearer", challenge.Scheme);
            Assert.Equal("error=\"invalid_token\"", challenge.Parameter);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync());
        }

        var none = await client.GetAsync("/me");
        Assert.Equal("Bearer", Assert.Single(none.Headers.WwwAuthenticate).ToString());
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("a.b.c")]
    [InlineData("..")]
    [InlineData("eyJhbGciOiJSUzI1NiJ9.e30.")]
    public async Task MalformedToken_Returns401(string token)
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var app = await AuthTestApp.StartAsync("Production", AuthTestApp.AuthConfiguration(issuer, jwks));
        using var client = app.GetTestClient();

        var response = await client.SendAsync(AuthTestApp.Get("/me", token));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ValidToken_InTheWrongPlace_Returns401()
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var app = await AuthTestApp.StartAsync("Production", AuthTestApp.AuthConfiguration(issuer, jwks));
        using var client = app.GetTestClient();
        var token = issuer.Create(User, AuthTestApp.Audience);

        var inQuery = await client.GetAsync($"/me?access_token={token}");
        var basic = await client.SendAsync(AuthTestApp.Get("/me", token, scheme: "Basic"));
        using var cookie = new HttpRequestMessage(HttpMethod.Get, "/me");
        cookie.Headers.Add("Cookie", $"access_token={token}");
        var inCookie = await client.SendAsync(cookie);

        Assert.Equal(HttpStatusCode.Unauthorized, inQuery.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, basic.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, inCookie.StatusCode);
    }

    [Fact]
    public async Task Token_IsAcceptedOnlyForTheAudienceOfTheService()
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var ingestion = await AuthTestApp.StartAsync(
            "Production", AuthTestApp.AuthConfiguration(issuer, jwks), audience: "metrica-ingestion");
        await using var activities = await AuthTestApp.StartAsync(
            "Production", AuthTestApp.AuthConfiguration(issuer, jwks), audience: "metrica-activities");
        using var ingestionClient = ingestion.GetTestClient();
        using var activitiesClient = activities.GetTestClient();
        var forIngestion = issuer.Create(User, "metrica-ingestion");

        var accepted = await ingestionClient.SendAsync(AuthTestApp.Get("/me", forIngestion));
        var rejected = await activitiesClient.SendAsync(AuthTestApp.Get("/me", forIngestion));

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
    }

    [Fact]
    public async Task Token_WithTheCorrectKeyAndKeyId_ButAnotherIssuerKeySet_Returns401()
    {
        // Le chiavi sono quelle del server JWKS configurato: un emittente con un'altra chiave non passa
        // nemmeno con lo stesso issuer.
        using var trusted = new TestTokenIssuer();
        using var stranger = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(trusted);
        await using var app = await AuthTestApp.StartAsync("Production", AuthTestApp.AuthConfiguration(trusted, jwks));
        using var client = app.GetTestClient();

        var response = await client.SendAsync(AuthTestApp.Get("/me", stranger.Create(User, AuthTestApp.Audience)));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // --- `kid` mancante e chiavi duplicate nel JWKS: nessun bypass -------------------------------------------------------

    [Fact]
    public async Task TokenWithoutKeyId_IsVerifiedAgainstTheTrustedKeysOnly()
    {
        // Senza `kid` la libreria prova tutte le chiavi del JWKS: un token firmato da una chiave fidata vale (non e' un
        // bypass: la firma e' verificata), uno firmato da qualunque altra chiave no.
        using var trusted = new TestTokenIssuer();
        using var stranger = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(trusted);
        await using var app = await AuthTestApp.StartAsync("Production", AuthTestApp.AuthConfiguration(trusted, jwks));
        using var client = app.GetTestClient();

        var signedByTrusted = await client.SendAsync(
            AuthTestApp.Get("/me", trusted.Create(User, AuthTestApp.Audience, omitKeyId: true)));
        var signedByStranger = await client.SendAsync(
            AuthTestApp.Get("/me", stranger.Create(User, AuthTestApp.Audience, omitKeyId: true)));
        var strangerWithOwnKeyId = await client.SendAsync(
            AuthTestApp.Get("/me", stranger.Create(User, AuthTestApp.Audience)));

        Assert.Equal(HttpStatusCode.OK, signedByTrusted.StatusCode);
        Assert.Equal(User.ToString(), await signedByTrusted.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, signedByStranger.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, strangerWithOwnKeyId.StatusCode);
    }

    [Fact]
    public async Task TokenWithoutKeyId_StillFailsOnEveryOtherDefect()
    {
        // L'assenza di `kid` non allenta nessun altro controllo (audience, issuer, scadenza, tipo, algoritmo).
        using var trusted = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(trusted);
        await using var app = await AuthTestApp.StartAsync("Production", AuthTestApp.AuthConfiguration(trusted, jwks));
        using var client = app.GetTestClient();

        foreach (var defect in new[] { TokenDefect.WrongAudience, TokenDefect.WrongIssuer, TokenDefect.Expired, TokenDefect.WrongType, TokenDefect.WrongAlgorithm })
        {
            var response = await client.SendAsync(
                AuthTestApp.Get("/me", trusted.Create(User, AuthTestApp.Audience, defect: defect, omitKeyId: true)));

            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"difetto {defect}: {(int)response.StatusCode}");
        }
    }

    /// <summary>
    /// JWKS di prova in cui ogni chiave e' elencata con il <c>kid</c> indicato (anche uno uguale ad altri): serve a provare
    /// documenti con chiavi duplicate.
    /// </summary>
    private static string JwksWithKeyIds(params (TestTokenIssuer Key, string KeyId)[] entries)
    {
        var keys = entries.Select(entry =>
        {
            var key = System.Text.Json.Nodes.JsonNode.Parse(entry.Key.JwksJson)!["keys"]![0]!.AsObject();
            key["kid"] = entry.KeyId;
            return key.ToJsonString();
        });
        return $"{{\"keys\":[{string.Join(',', keys)}]}}";
    }

    [Theory]
    [InlineData(false)] // la stessa chiave elencata due volte
    [InlineData(true)] // due chiavi diverse con lo stesso `kid`
    public async Task DuplicateKeysInTheJwks_AreNotABypass_OnlyKeysOfTheDocumentVerify(bool secondKeyIsDifferent)
    {
        using var first = new TestTokenIssuer();
        using var second = new TestTokenIssuer();
        using var stranger = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(first);
        jwks.UseRawJson(JwksWithKeyIds((first, first.KeyId), (secondKeyIsDifferent ? second : first, first.KeyId)));
        await using var app = await AuthTestApp.StartAsync("Production", AuthTestApp.AuthConfiguration(first, jwks));
        using var client = app.GetTestClient();

        var firstKey = await client.SendAsync(AuthTestApp.Get("/me", first.Create(User, AuthTestApp.Audience)));
        var secondKey = await client.SendAsync(AuthTestApp.Get("/me", second.Create(User, AuthTestApp.Audience)));
        var strangerOwnKeyId = await client.SendAsync(AuthTestApp.Get("/me", stranger.Create(User, AuthTestApp.Audience)));
        // Un'altra chiave con il `kid` condiviso dalle voci del documento.
        var forgedKeyId = await client.SendAsync(
            AuthTestApp.Get("/me", first.Create(User, AuthTestApp.Audience, defect: TokenDefect.ForgedKeyId)));
        var withoutKeyId = await client.SendAsync(
            AuthTestApp.Get("/me", stranger.Create(User, AuthTestApp.Audience, omitKeyId: true)));

        Assert.Equal(HttpStatusCode.OK, firstKey.StatusCode);
        // La chiave `second` e' fidata solo se e' nel documento (anche con il `kid` di un'altra voce).
        Assert.Equal(secondKeyIsDifferent ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, secondKey.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, strangerOwnKeyId.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, forgedKeyId.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, withoutKeyId.StatusCode);
    }

    // --- tempo ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ClockSkewZero_TokenExpiringInOneSecond_IsRejectedAfterTwoSeconds()
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var app = await AuthTestApp.StartAsync(
            "Production", AuthTestApp.AuthConfiguration(issuer, jwks, clockSkewSeconds: 0));
        using var client = app.GetTestClient();
        var shortLived = issuer.Create(User, AuthTestApp.Audience, lifetime: TimeSpan.FromSeconds(1));
        var control = issuer.Create(User, AuthTestApp.Audience, lifetime: TimeSpan.FromMinutes(1));

        await Task.Delay(TimeSpan.FromMilliseconds(2200));
        var expired = await client.SendAsync(AuthTestApp.Get("/me", shortLived));
        var stillValid = await client.SendAsync(AuthTestApp.Get("/me", control));

        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
        Assert.Equal(HttpStatusCode.OK, stillValid.StatusCode);
    }

    [Fact]
    public async Task DefaultClockSkew_TokenExpiredTwoSecondsAgo_IsStillAccepted()
    {
        // Prova che la tolleranza viene davvero da AuthOptions (30 s predefiniti) e non e' fissa a zero.
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var app = await AuthTestApp.StartAsync("Production", AuthTestApp.AuthConfiguration(issuer, jwks));
        using var client = app.GetTestClient();
        var shortLived = issuer.Create(User, AuthTestApp.Audience, lifetime: TimeSpan.FromSeconds(1));

        await Task.Delay(TimeSpan.FromMilliseconds(2200));
        var response = await client.SendAsync(AuthTestApp.Get("/me", shortLived));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ConfiguredClockSkew_IsReadFromAuthOptions()
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var app = await AuthTestApp.StartAsync(
            "Production", AuthTestApp.AuthConfiguration(issuer, jwks, clockSkewSeconds: 120));
        using var client = app.GetTestClient();

        var token = issuer.Create(User, AuthTestApp.Audience, lifetime: TimeSpan.FromSeconds(-90)); // scaduto da 90 s
        var response = await client.SendAsync(AuthTestApp.Get("/me", token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // --- chiavi: rotazione e indisponibilita' --------------------------------------------------------------------

    [Fact]
    public async Task Rotation_NewKeyId_ReloadsOnce_FirstRequestMayFail_SecondSucceeds()
    {
        using var oldKey = new TestTokenIssuer();
        using var newKey = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(oldKey);
        var time = new ManualTimeProvider();
        await using var app = await AuthTestApp.StartAsync(
            "Production",
            AuthTestApp.AuthConfiguration(oldKey, jwks),
            builder => builder.Services.AddSingleton<TimeProvider>(time));
        using var client = app.GetTestClient();

        var beforeRotation = await client.SendAsync(AuthTestApp.Get("/me", oldKey.Create(User, AuthTestApp.Audience)));
        jwks.UseKeys(newKey);
        time.Advance(TimeSpan.FromSeconds(31));
        var tokenWithNewKid = newKey.Create(User, AuthTestApp.Audience);
        var first = await client.SendAsync(AuthTestApp.Get("/me", tokenWithNewKid));
        var second = await client.SendAsync(AuthTestApp.Get("/me", tokenWithNewKid));
        var third = await client.SendAsync(AuthTestApp.Get("/me", tokenWithNewKid));
        var retiredKey = await client.SendAsync(AuthTestApp.Get("/me", oldKey.Create(User, AuthTestApp.Audience)));

        Assert.Equal(HttpStatusCode.OK, beforeRotation.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, first.StatusCode); // il kid e' sconosciuto: 401 e richiesta di ricarica
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(HttpStatusCode.OK, third.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, retiredKey.StatusCode); // la chiave ritirata non vale piu'
        Assert.Equal(2, jwks.RequestCount); // il caricamento iniziale e una sola ricarica
    }

    [Fact]
    public async Task Rotation_UnknownKeyIdFlood_ReloadsAtMostOnceEvery30Seconds()
    {
        using var knownKey = new TestTokenIssuer();
        using var strangerKey = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(knownKey);
        var time = new ManualTimeProvider();
        await using var app = await AuthTestApp.StartAsync(
            "Production",
            AuthTestApp.AuthConfiguration(knownKey, jwks),
            builder => builder.Services.AddSingleton<TimeProvider>(time));
        using var client = app.GetTestClient();
        await client.SendAsync(AuthTestApp.Get("/me", knownKey.Create(User, AuthTestApp.Audience)));

        time.Advance(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 10; i++)
        {
            var response = await client.SendAsync(
                AuthTestApp.Get("/me", strangerKey.Create(User, AuthTestApp.Audience)));
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        Assert.Equal(1, jwks.RequestCount); // entro 30 s dal caricamento nessuna ricarica

        time.Advance(TimeSpan.FromSeconds(20));
        for (var i = 0; i < 10; i++)
        {
            await client.SendAsync(AuthTestApp.Get("/me", strangerKey.Create(User, AuthTestApp.Audience)));
        }

        Assert.Equal(2, jwks.RequestCount); // poi una sola ricarica, non una per richiesta
    }

    [Fact]
    public async Task JwksUnreachable_WithCachedKeys_KeepsAcceptingTokens_ButNotUnknownOnes()
    {
        using var knownKey = new TestTokenIssuer();
        using var unknownKey = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(knownKey);
        var time = new ManualTimeProvider();
        await using var app = await AuthTestApp.StartAsync(
            "Production",
            AuthTestApp.AuthConfiguration(knownKey, jwks),
            builder => builder.Services.AddSingleton<TimeProvider>(time));
        using var client = app.GetTestClient();
        var warmUp = await client.SendAsync(AuthTestApp.Get("/me", knownKey.Create(User, AuthTestApp.Audience)));

        await jwks.StopAsync();
        time.Advance(TimeSpan.FromMinutes(6)); // cache scaduta e server spento
        var known = await client.SendAsync(AuthTestApp.Get("/me", knownKey.Create(User, AuthTestApp.Audience)));
        var unknown = await client.SendAsync(AuthTestApp.Get("/me", unknownKey.Create(User, AuthTestApp.Audience)));
        var missing = await client.GetAsync("/me");

        Assert.Equal(HttpStatusCode.OK, warmUp.StatusCode);
        Assert.Equal(HttpStatusCode.OK, known.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
    }

    [Fact]
    public async Task JwksUnreachable_WithoutCachedKeys_Returns401_AndRecoversWhenItComesBack()
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await jwks.StopAsync();
        var time = new ManualTimeProvider();
        await using var app = await AuthTestApp.StartAsync(
            "Production",
            AuthTestApp.AuthConfiguration(issuer, jwks),
            builder => builder.Services.AddSingleton<TimeProvider>(time));
        using var client = app.GetTestClient();

        var down = await client.SendAsync(AuthTestApp.Get("/me", issuer.Create(User, AuthTestApp.Audience)));
        var noToken = await client.GetAsync("/me");
        await jwks.RestartAsync();
        var tooSoon = await client.SendAsync(AuthTestApp.Get("/me", issuer.Create(User, AuthTestApp.Audience)));
        var requestsBeforeBackoffEnds = jwks.RequestCount;
        time.Advance(TimeSpan.FromSeconds(2));
        var recovered = await client.SendAsync(AuthTestApp.Get("/me", issuer.Create(User, AuthTestApp.Audience)));

        Assert.Equal(HttpStatusCode.Unauthorized, down.StatusCode); // senza chiavi: mai accesso
        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, tooSoon.StatusCode);
        Assert.Equal(0, requestsBeforeBackoffEnds);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
    }

    [Theory]
    [InlineData(JwksBehavior.ServerError)]
    [InlineData(JwksBehavior.InvalidJson)]
    [InlineData(JwksBehavior.EmptyKeySet)]
    public async Task JwksBadResponse_WithoutCachedKeys_Returns401(JwksBehavior behavior)
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        jwks.Behavior = behavior;
        await using var app = await AuthTestApp.StartAsync("Production", AuthTestApp.AuthConfiguration(issuer, jwks));
        using var client = app.GetTestClient();

        var response = await client.SendAsync(AuthTestApp.Get("/me", issuer.Create(User, AuthTestApp.Audience)));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // --- identita' fissa e chiusura per difetto -----------------------------------------------------------------

    [Fact]
    public async Task Development_WithDevUserId_UsesTheFixedUser_AndNeverContactsIdentity()
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        var configuration = AuthTestApp.Merge(TestApp.WithDevUser(), AuthTestApp.AuthConfiguration(issuer, jwks));
        await using var app = await AuthTestApp.StartAsync("Development", configuration);
        using var client = app.GetTestClient();
        var schemes = app.Services.GetRequiredService<IAuthenticationSchemeProvider>();

        var noToken = await client.GetAsync("/me");
        var withToken = await client.SendAsync(AuthTestApp.Get("/me", issuer.Create(Other, AuthTestApp.Audience)));
        var withGarbage = await client.SendAsync(AuthTestApp.Get("/me", "abc"));

        Assert.Equal(TestApp.DevUserId.ToString(), await noToken.Content.ReadAsStringAsync());
        Assert.Equal(TestApp.DevUserId.ToString(), await withToken.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, withGarbage.StatusCode);
        Assert.Equal("DevelopmentIdentity", (await schemes.GetDefaultAuthenticateSchemeAsync())?.Name);
        Assert.Null(await schemes.GetSchemeAsync(JwtBearerDefaults.AuthenticationScheme));
        Assert.Equal(0, jwks.RequestCount);
    }

    [Fact]
    public async Task Development_WithDevUserIdOnly_UsesTheFixedUser_WithoutAuthSection()
    {
        await using var app = await AuthTestApp.StartAsync("Development", TestApp.WithDevUser());
        using var client = app.GetTestClient();

        Assert.Equal(TestApp.DevUserId.ToString(), await client.GetStringAsync("/me"));
    }

    [Fact]
    public async Task Development_WithoutDevUserId_UsesJwtBearer()
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var app = await AuthTestApp.StartAsync("Development", AuthTestApp.AuthConfiguration(issuer, jwks));
        using var client = app.GetTestClient();
        var schemes = app.Services.GetRequiredService<IAuthenticationSchemeProvider>();

        var response = await client.GetAsync("/me");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Bearer", (await schemes.GetDefaultAuthenticateSchemeAsync())?.Name);
        Assert.Null(await schemes.GetSchemeAsync("DevelopmentIdentity"));
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("Test")]
    public async Task NonDevelopment_DevUserId_IsIgnored_WithoutAuth_Always401(string environment)
    {
        using var issuer = new TestTokenIssuer();
        await using var app = await AuthTestApp.StartAsync(environment, TestApp.WithDevUser());
        using var client = app.GetTestClient();
        var schemes = app.Services.GetRequiredService<IAuthenticationSchemeProvider>();

        var noToken = await client.GetAsync("/me");
        var spoofed = await client.GetAsync($"/me?userId={Other}");
        var withToken = await client.SendAsync(AuthTestApp.Get("/me", issuer.Create(User, AuthTestApp.Audience)));

        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, spoofed.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, withToken.StatusCode);
        Assert.DoesNotContain(TestApp.DevUserId.ToString(), await noToken.Content.ReadAsStringAsync());
        Assert.Null(await schemes.GetSchemeAsync("DevelopmentIdentity"));
        Assert.Equal("Deny", (await schemes.GetDefaultAuthenticateSchemeAsync())?.Name);
        Assert.Equal("Deny", (await schemes.GetDefaultChallengeSchemeAsync())?.Name);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("Test")]
    public async Task NonDevelopment_DevUserId_IsIgnored_EvenWithAuth(string environment)
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        var configuration = AuthTestApp.Merge(TestApp.WithDevUser(), AuthTestApp.AuthConfiguration(issuer, jwks));
        await using var app = await AuthTestApp.StartAsync(environment, configuration);
        using var client = app.GetTestClient();
        var schemes = app.Services.GetRequiredService<IAuthenticationSchemeProvider>();

        var noToken = await client.GetAsync("/me");
        var withToken = await client.SendAsync(AuthTestApp.Get("/me", issuer.Create(User, AuthTestApp.Audience)));

        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);
        Assert.Equal(User.ToString(), await withToken.Content.ReadAsStringAsync()); // l'utente del token, non quello fisso
        Assert.Null(await schemes.GetSchemeAsync("DevelopmentIdentity"));
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task NonDevelopment_WithoutAuth_StartsAndAlwaysReturns401_UnprotectedStaysReachable(string environment)
    {
        using var issuer = new TestTokenIssuer();
        await using var app = await AuthTestApp.StartAsync(environment);
        using var client = app.GetTestClient();
        var schemes = app.Services.GetRequiredService<IAuthenticationSchemeProvider>();

        var noToken = await client.GetAsync("/me");
        var withToken = await client.SendAsync(AuthTestApp.Get("/me", issuer.Create(User, AuthTestApp.Audience)));
        var open = await client.GetAsync("/open");

        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, withToken.StatusCode);
        Assert.Equal(HttpStatusCode.OK, open.StatusCode);
        Assert.Equal("Deny", (await schemes.GetDefaultAuthenticateSchemeAsync())?.Name);
        Assert.Null(await schemes.GetSchemeAsync(JwtBearerDefaults.AuthenticationScheme));
    }

    [Fact]
    public void Development_WithoutDevUserIdAndWithoutAuth_FailsStartupNamingBothKeys()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => AuthTestApp.CreateBuilder("Development"));

        Assert.Contains("Dev:UserId", ex.Message);
        Assert.Contains("Auth:Issuer", ex.Message);
        Assert.Contains("Auth:BackchannelAddress", ex.Message);
    }

    [Fact]
    public void Development_EmptyDevUserIdAndNoAuth_FailsStartup()
    {
        var configuration = new Dictionary<string, string?> { ["Dev:UserId"] = "" };

        var ex = Assert.Throws<InvalidOperationException>(() => AuthTestApp.CreateBuilder("Development", configuration));

        Assert.Contains("Dev:UserId", ex.Message);
    }

    [Theory]
    [InlineData("non-un-uuid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public async Task Development_InvalidDevUserId_FailsStartup_EvenWithAValidAuthSection(string value)
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        var configuration = AuthTestApp.AuthConfiguration(issuer, jwks);
        configuration["Dev:UserId"] = value;

        var ex = Assert.Throws<InvalidOperationException>(() => AuthTestApp.CreateBuilder("Development", configuration));

        Assert.Contains("Dev:UserId", ex.Message);
    }

    [Fact]
    public void NonDevelopment_InvalidDevUserId_IsIgnored_DoesNotFail()
    {
        AuthTestApp.CreateBuilder("Production", new Dictionary<string, string?> { ["Dev:UserId"] = "xx" });
    }

    public static TheoryData<string, string, string> InvalidAuthSections()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var environment in new[] { "Development", "Production" })
        {
            data.Add(environment, "Auth:Issuer", "non un uri");
            data.Add(environment, "Auth:BackchannelAddress", "ftp://127.0.0.1/jwks");
            data.Add(environment, "Auth:ClockSkewSeconds", "121");
            data.Add(environment, "Auth:Refuso", "x");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(InvalidAuthSections))]
    public void InvalidAuthSection_FailsStartup_NeverSilentlyOpen(string environment, string key, string value)
    {
        var configuration = new Dictionary<string, string?>
        {
            ["Auth:Issuer"] = "http://localhost:5173/api/identity",
            ["Auth:BackchannelAddress"] = "http://127.0.0.1:5083",
        };
        configuration[key] = value;

        var ex = Assert.Throws<InvalidOperationException>(() => AuthTestApp.CreateBuilder(environment, configuration));

        Assert.Contains("Auth", ex.Message);
    }

    [Fact]
    public void AudienceIsRequired()
    {
        var builder = TestApp.CreateBuilder("Production");

        Assert.Throws<ArgumentException>(() => builder.AddServiceAuthentication(""));
        Assert.Throws<ArgumentNullException>(() => builder.AddServiceAuthentication(null!));
    }

    [Fact]
    public async Task JwtBearer_IsConfiguredStrictly()
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var app = await AuthTestApp.StartAsync(
            "Production", AuthTestApp.AuthConfiguration(issuer, jwks, clockSkewSeconds: 45));

        var options = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<JwtBearerOptions>>()
            .Get(JwtBearerDefaults.AuthenticationScheme);
        var parameters = options.TokenValidationParameters;

        Assert.False(options.MapInboundClaims);
        Assert.Equal(new[] { "RS256" }, parameters.ValidAlgorithms);
        Assert.Equal(new[] { "at+jwt" }, parameters.ValidTypes);
        Assert.Equal(issuer.Issuer, parameters.ValidIssuer);
        Assert.Equal(AuthTestApp.Audience, parameters.ValidAudience);
        Assert.Equal(TimeSpan.FromSeconds(45), parameters.ClockSkew);
        Assert.True(parameters.ValidateIssuer && parameters.ValidateAudience && parameters.ValidateLifetime);
        Assert.True(parameters.RequireExpirationTime && parameters.RequireSignedTokens && parameters.ValidateIssuerSigningKey);
        Assert.IsType<JwksConfigurationManager>(options.ConfigurationManager);
    }

    // --- DEC-020: trasporto del canale delle chiavi ---------------------------------------------------------------

    private static Dictionary<string, string?> WithBackchannel(string address) => new()
    {
        ["Auth:Issuer"] = "https://identity.example/api/identity",
        ["Auth:BackchannelAddress"] = address,
    };

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void NonDevelopment_PlainHttpBackchannelToANonLoopbackHost_FailsStartupNamingTheKey(string environment)
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            AuthTestApp.CreateBuilder(environment, WithBackchannel("http://identity.internal:5083")));

        Assert.Contains("Auth:BackchannelAddress", ex.Message);
    }

    [Theory]
    [InlineData("https://identity.internal:8443")]
    [InlineData("http://127.0.0.1:5083")]
    [InlineData("http://localhost:5083")]
    [InlineData("http://[::1]:5083")]
    public void NonDevelopment_HttpsOrLoopbackBackchannel_Starts(string address)
    {
        AuthTestApp.CreateBuilder("Production", WithBackchannel(address));
    }

    [Fact]
    public void Development_PlainHttpBackchannelToANonLoopbackHost_Starts()
    {
        AuthTestApp.CreateBuilder("Development", WithBackchannel("http://identity.internal:5083"));
    }

    // --- DEC-020: tipo del token e audience ----------------------------------------------------------------------

    [Fact]
    public async Task AudienceAsArray_ContainingTheRightAudience_IsAccepted()
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var app = await AuthTestApp.StartAsync("Production", AuthTestApp.AuthConfiguration(issuer, jwks));
        using var client = app.GetTestClient();

        var accepted = await client.SendAsync(
            AuthTestApp.Get("/me", issuer.Create(User, AuthTestApp.Audience, audienceAsArray: true)));
        var rejected = await client.SendAsync(
            AuthTestApp.Get("/me", issuer.Create(User, "metrica-un-altro-servizio", audienceAsArray: true)));

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode); // l'array non contiene l'audience di questo servizio
    }

    // --- DEC-020: avviso quando l'autenticazione e' chiusa --------------------------------------------------------

    [Fact]
    public async Task NonDevelopment_WithoutAuth_LogsAStartupWarning_WithoutSensitiveValues()
    {
        var logs = new InMemoryLoggerProvider();
        await using var app = await AuthTestApp.StartAsync(
            "Production", TestApp.WithDevUser(), b => b.Logging.AddProvider(logs));

        var warning = Assert.Single(logs.Entries, e => e.Category == DenyWarningCategory && e.Level == LogLevel.Warning);

        Assert.Contains("Auth:Issuer", warning.Message);
        Assert.Contains("Auth:BackchannelAddress", warning.Message);
        Assert.DoesNotContain(TestApp.DevUserId.ToString(), warning.AllText); // nessun valore di configurazione
    }

    [Fact]
    public async Task WithAuth_NoDenyWarning()
    {
        var logs = new InMemoryLoggerProvider();
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var app = await AuthTestApp.StartAsync(
            "Production", AuthTestApp.AuthConfiguration(issuer, jwks), b => b.Logging.AddProvider(logs));

        // Solo la categoria dell'avviso Deny: altri componenti possono registrare avvisi che non c'entrano.
        Assert.DoesNotContain(logs.Entries, e => e.Category == DenyWarningCategory && e.Level >= LogLevel.Warning);
    }
}
