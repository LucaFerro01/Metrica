using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Metrica.Contracts;
using Metrica.TestInfrastructure;

namespace Metrica.Activities.Tests;

/// <summary>
/// Autenticazione con token firmati da <c>identity</c> (REQ-015, REQ-016, DEC-007, DEC-008) sull'host reale di
/// <c>activities</c>, SENZA <c>Dev:UserId</c> (salvo dove il test lo dice): l'utente viene solo dal token valido per
/// l'audience <c>metrica-activities</c>. Le chiavi sono quelle di un <see cref="TestTokenIssuer"/> servite da un
/// <see cref="TestJwksServer"/> in processo.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Auth")]
public sealed class AuthTests(TimescaleFixture db, NatsFixture nats)
{
    private static readonly DateTimeOffset Base = new(2026, 3, 1, 6, 0, 0, TimeSpan.Zero);

    private static Dictionary<string, string?> AuthSettings(TestTokenIssuer issuer, TestJwksServer jwks) => new()
    {
        ["Auth:Issuer"] = issuer.Issuer,
        ["Auth:BackchannelAddress"] = jwks.BaseAddress,
    };

    private static HttpRequestMessage Get(string path, string? token, params (string Name, string Value)[] headers)
    {
        var request = ApiData.Get(path, headers);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return request;
    }

    private static async Task<ActivityListPage> ReadPageAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"atteso 200, ricevuto {(int)response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<ActivityListPage>(body, ApiData.Json)!;
    }

    /// <summary>Host in Development senza identita' fissa: valgono solo i token.</summary>
    private ActivitiesHost TokenHost(TestTokenIssuer issuer, TestJwksServer jwks) =>
        ActivitiesHost.Development(db, nats, startupSettings: AuthSettings(issuer, jwks), withoutDevUser: true);

    [Fact]
    public async Task ValidToken_SeesOnlyTheActivitiesOfItsUser_AndTwoTokensAreIsolated()
    {
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        var aliceActivities = Enumerable.Range(0, 2).Select(i => SeedActivity.New(alice, Sport.Run, Base.AddHours(i))).ToArray();
        var bobActivities = Enumerable.Range(0, 3).Select(i => SeedActivity.New(bob, Sport.Ride, Base.AddHours(i))).ToArray();
        await ApiData.InsertAsync(db, [.. aliceActivities, .. bobActivities]);
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var host = TokenHost(issuer, jwks);
        using var client = host.Start();
        var aliceToken = issuer.Create(alice, ApiAudiences.Activities);
        var bobToken = issuer.Create(bob, ApiAudiences.Activities);

        var aliceList = await ReadPageAsync(await client.SendAsync(Get("/activities?pageSize=100", aliceToken)));
        var bobList = await ReadPageAsync(await client.SendAsync(Get("/activities?pageSize=100", bobToken)));

        Assert.Equal(ApiData.ExpectedOrder(aliceActivities), aliceList.Items.Select(i => i.Id));
        Assert.Equal(ApiData.ExpectedOrder(bobActivities), bobList.Items.Select(i => i.Id));
        // Il proprio dettaglio e' 200, quello dell'altro utente e' 404 come un id inesistente.
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Get($"/activities/{aliceActivities[0].Id}", aliceToken))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Get($"/activities/{bobActivities[0].Id}", aliceToken))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Get($"/activities/{aliceActivities[0].Id}", bobToken))).StatusCode);
    }

    [Fact]
    public async Task EveryDefectiveOrMissingToken_Returns401_WithoutData_EvenWithUserIdAndXUserIdOfTheVictim()
    {
        var (victim, caller) = (Guid.NewGuid(), Guid.NewGuid());
        var victimActivity = SeedActivity.New(victim, Sport.Run, Base);
        var callerActivity = SeedActivity.New(caller, Sport.Run, Base);
        await ApiData.InsertAsync(db, victimActivity, callerActivity);
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var host = TokenHost(issuer, jwks);
        using var client = host.Start();

        // Controllo: lo stesso host accetta un token valido, quindi i 401 qui sotto sono dovuti ai difetti.
        var control = await ReadPageAsync(await client.SendAsync(Get("/activities", issuer.Create(caller, ApiAudiences.Activities))));
        Assert.Equal(callerActivity.Id, Assert.Single(control.Items).Id);

        var tokens = new List<(string Case, string? Token)> { ("assente", null), ("spazzatura", "abc") };
        tokens.AddRange(Enum.GetValues<TokenDefect>().Where(d => d != TokenDefect.None)
            .Select(d => (d.ToString(), (string?)issuer.Create(victim, ApiAudiences.Activities, defect: d))));
        tokens.Add(("audience dell'altro servizio", issuer.Create(victim, ApiAudiences.Ingestion)));
        foreach (var (name, token) in tokens)
        {
            foreach (var path in new[] { $"/activities?userId={victim}", $"/activities/{victimActivity.Id}?userId={victim}" })
            {
                using var response = await client.SendAsync(Get(path, token, ("X-User-Id", victim.ToString())));
                var body = await response.Content.ReadAsStringAsync();

                Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{name}: atteso 401, ricevuto {(int)response.StatusCode}");
                Assert.DoesNotContain(victimActivity.ExternalId, body);
                Assert.DoesNotContain(victimActivity.Id.ToString(), body);
            }
        }
    }

    [Fact]
    public async Task ValidTokenOfTheOtherServicesAudience_IsRejected_WhileTheOwnAudienceIsAccepted()
    {
        var user = Guid.NewGuid();
        await ApiData.InsertAsync(db, SeedActivity.New(user, Sport.Run, Base));
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var host = TokenHost(issuer, jwks);
        using var client = host.Start();

        var other = await client.SendAsync(Get("/activities", issuer.Create(user, ApiAudiences.Ingestion)));
        var own = await client.SendAsync(Get("/activities", issuer.Create(user, ApiAudiences.Activities)));

        Assert.Equal(HttpStatusCode.Unauthorized, other.StatusCode);
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
    }

    [Fact]
    public async Task WithDevUserId_TheFixedUserIsUsedAsBefore_AndTokensAreIgnored()
    {
        var (fixedUser, other) = (Guid.NewGuid(), Guid.NewGuid());
        var fixedActivity = SeedActivity.New(fixedUser, Sport.Run, Base);
        await ApiData.InsertAsync(db, fixedActivity, SeedActivity.New(other, Sport.Run, Base));
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        // Dev:UserId esplicito (UseSetting) in Development, con anche la sezione Auth valida: vince l'identita' fissa.
        await using var host = ActivitiesHost.Development(db, nats, userId: fixedUser, startupSettings: AuthSettings(issuer, jwks));
        using var client = host.Start();

        var noToken = await ReadPageAsync(await client.SendAsync(Get("/activities", null)));
        var withOtherUsersToken = await ReadPageAsync(await client.SendAsync(Get("/activities", issuer.Create(other, ApiAudiences.Activities))));

        Assert.Equal(fixedActivity.Id, Assert.Single(noToken.Items).Id);
        Assert.Equal(fixedActivity.Id, Assert.Single(withOtherUsersToken.Items).Id);
        Assert.Equal(0, jwks.RequestCount); // l'identita' fissa non contatta identity
    }

    [Fact]
    public async Task Development_WithoutDevUserIdAndWithoutAuth_FailsStartup_NamingTheKeys()
    {
        // I file reali portano la sezione Auth: la si svuota per provare l'avvio senza nessuna delle due configurazioni.
        var blank = new Dictionary<string, string?> { ["Auth:Issuer"] = "", ["Auth:BackchannelAddress"] = "" };
        await using var host = ActivitiesHost.Development(db, nats, startupSettings: blank, withoutDevUser: true);

        var failure = Assert.ThrowsAny<Exception>(() => host.Start());

        Assert.Contains("Dev:UserId", failure.ToString());
        Assert.Contains("Auth:Issuer", failure.ToString());
    }

    [Fact]
    public async Task Production_WithoutAuth_Returns401Always_EvenWithDevUserIdAndAValidLookingToken()
    {
        var user = Guid.NewGuid();
        var activity = SeedActivity.New(user, Sport.Run, Base);
        await ApiData.InsertAsync(db, activity);
        using var issuer = new TestTokenIssuer();
        // Dev:UserId configurato (ignorato fuori da Development) e nessuna sezione Auth: schema Deny.
        await using var host = new ActivitiesHost("Production", db.ConnectionStringFor("activities"), nats.Url, userId: user);
        using var client = host.Start();

        foreach (var token in new[] { null, issuer.Create(user, ApiAudiences.Activities), "abc" })
        {
            using var response = await client.SendAsync(Get($"/activities?userId={user}", token, ("X-User-Id", user.ToString())));
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.DoesNotContain(activity.Id.ToString(), body);
        }
    }

    [Fact]
    public async Task Production_WithAuth_AcceptsValidTokens_AndRejectsDefectiveOnes()
    {
        var user = Guid.NewGuid();
        var activity = SeedActivity.New(user, Sport.Run, Base);
        await ApiData.InsertAsync(db, activity);
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var host = new ActivitiesHost(
            "Production", db.ConnectionStringFor("activities"), nats.Url, startupSettings: AuthSettings(issuer, jwks));
        using var client = host.Start();

        var valid = await ReadPageAsync(await client.SendAsync(Get("/activities", issuer.Create(user, ApiAudiences.Activities))));
        var expired = await client.SendAsync(Get("/activities", issuer.Create(user, ApiAudiences.Activities, defect: TokenDefect.Expired)));
        var none = await client.SendAsync(Get("/activities", null));

        Assert.Equal(activity.Id, Assert.Single(valid.Items).Id);
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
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
        await using var host = new ActivitiesHost(
            "Production", db.ConnectionStringFor("activities"), nats.Url, startupSettings: AuthSettings(issuer, jwks));
        using var client = host.Start();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/openapi/v1.json")).StatusCode);
    }

    [Fact]
    public void WithoutDevUser_TogetherWithAUserId_IsRejectedByTheHost()
    {
        Assert.Throws<ArgumentException>(() => ActivitiesHost.Development(db, nats, userId: Guid.NewGuid(), withoutDevUser: true));
    }
}
