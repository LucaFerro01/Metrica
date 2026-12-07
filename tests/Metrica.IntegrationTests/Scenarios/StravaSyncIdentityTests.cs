using System.Net;
using System.Text;
using Metrica.Contracts;
using Metrica.IntegrationTests.Support;
using Metrica.TestInfrastructure;

namespace Metrica.IntegrationTests.Scenarios;

/// <summary>
/// strava-sync T14, i token Strava e il confine dell'endpoint interno di identity con il gateway, identity, ingestion e il finto Strava
/// veri: AC-007 (rinnovo concorrente, token cifrati, rifiuto definitivo = «da ricollegare» e sincronizzazione ferma), AC-008 (endpoint
/// interno e <c>/connect/token</c> non raggiungibili dal gateway; token utente, anonimi e chiamanti non autorizzati rifiutati).
/// </summary>
[Collection(E2eCollection.Name)]
[Trait("Category", StravaSyncSupport.Category)]
public sealed class StravaSyncIdentityTests(TimescaleFixture db, NatsFixture nats)
{
    [Fact]
    public async Task Ac007_TwoConcurrentRequests_RenewOnce_TheNewTokensAreStoredEncrypted_AndARejectedRenewalStopsTheSync()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, StravaSyncSupport.Options);
        var strava = system.Strava!;
        var athlete = system.NewStravaAthlete();
        await system.LinkStravaAsync(athlete);
        await system.WaitForSyncAsync("completed");   // storico vuoto: nessun'altra richiesta di token in corso
        var bearer = await system.ServiceTokenAsync();

        // L'access token scade (tempo simulato nel database) e due chiamanti di servizio lo chiedono insieme: Strava e' lenta a rispondere,
        // quindi le due richieste si sovrappongono davvero.
        await system.Db.ExpireStravaAccessTokenAsync(system.UserId);
        var requestsBefore = strava.RefreshRequestCount;
        var grantsBefore = strava.RefreshGrants.Count;
        strava.RefreshDelay = TimeSpan.FromMilliseconds(600);
        var both = await Task.WhenAll(system.InternalTokensAsync(bearer, system.UserId), system.InternalTokensAsync(bearer, system.UserId));
        strava.RefreshDelay = TimeSpan.Zero;

        Assert.All(both, r => Expect.Status(HttpStatusCode.OK, r));
        var tokens = both.Select(r => r.Document.GetProperty("accessToken").GetString()!).ToList();
        system.Secrets.AddSecret("access token rinnovato", tokens[0]);
        Assert.Equal(tokens[0], tokens[1]);
        Assert.NotEqual(athlete.AccessToken, tokens[0]);
        Assert.Equal(1, strava.RefreshRequestCount - requestsBefore);   // UN solo rinnovo presso Strava
        var grant = Assert.Single(strava.RefreshGrants.Skip(grantsBefore));
        Assert.Equal(grant.AccessToken, tokens[0]);
        Assert.Equal(athlete.RefreshToken, grant.OldRefreshToken);   // Strava ruota: il vecchio refresh token e' stato consumato
        system.Secrets.AddSecret("refresh token ruotato", grant.RefreshToken);
        Assert.All(both, r => Assert.True(r.Document.GetProperty("expiresAt").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddHours(1)));
        Assert.Equal(athlete.AthleteId, both[0].Document.GetProperty("athleteId").GetInt64());

        // Salvati cifrati: ne' il nuovo access token ne' il nuovo refresh token ne' i vecchi sono in chiaro da nessuna parte nel database.
        var stored = (await system.Db.StravaConnectionOfAsync(system.UserId))!;
        Assert.True(stored.ExpiresAt > DateTimeOffset.UtcNow.AddHours(1), "la nuova scadenza non e' stata salvata");
        foreach (var plain in new[] { grant.AccessToken, grant.RefreshToken, athlete.AccessToken, athlete.RefreshToken })
        {
            Assert.False(await system.Db.IdentityContainsTextAsync(plain), "un token di Strava e' in chiaro nel database di identity");
        }

        Assert.True(stored.AccessTokenEnc.AsSpan().IndexOf(Encoding.UTF8.GetBytes(grant.AccessToken)) < 0);
        Assert.Equal("active", await system.Db.StravaConnectionStatusOfAsync(system.UserId));

        // Strava rifiuta il rinnovo (refresh token revocato): il collegamento passa a «da ricollegare»...
        strava.RefreshBehavior = StravaRefreshBehavior.BadRequest;
        await system.Db.ExpireStravaAccessTokenAsync(system.UserId);
        var denied = await system.InternalTokensAsync(bearer, system.UserId);
        Expect.Status(HttpStatusCode.Conflict, denied);
        Assert.EndsWith("reauth-required", denied.ProblemType, StringComparison.Ordinal);
        Assert.Equal("reauth_required", await system.Db.StravaConnectionStatusOfAsync(system.UserId));
        Assert.Equal("reauth_required", await system.StravaConnectionStatusAsync());   // lo vede l'utente nel profilo

        // ...e la sincronizzazione si ferma: una risincronizzazione chiesta dall'utente non importa nulla e dichiara l'errore.
        var requestsAtDenial = strava.ApiRequestCount;
        var resync = await system.Session.SendAsync(HttpMethod.Post, "/api/ingestion/strava/sync");
        Expect.Status(HttpStatusCode.Accepted, resync);
        var error = await system.WaitForSyncAsync("error");
        Assert.Equal("reauth-required", error.ErrorCode);
        Assert.Equal(requestsAtDenial, strava.ApiRequestCount);   // nemmeno una richiesta a Strava con un token inutilizzabile
        Assert.Equal(0, await system.Db.SyncJobCountAsync(state: "queued"));
        Assert.Equal(0, await system.Db.SyncJobCountAsync(state: "running"));

        // Ricollegando lo stesso atleta (token nuovi) identity torna «active» e la sincronizzazione riparte da sola.
        strava.RefreshBehavior = StravaRefreshBehavior.Normal;
        await system.LinkStravaAsync(system.RenewedTokens(athlete));
        Assert.Equal("active", await system.StravaConnectionStatusAsync());
        await system.WaitForSyncAsync("completed");

        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac008_TheInternalEndpointAndConnectToken_AreNotReachableThroughTheGateway_AndOtherCallersAreRejected()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, StravaSyncSupport.Options);
        var athlete = system.NewStravaAthlete();
        await system.LinkStravaAsync(athlete);
        await system.WaitForSyncAsync("completed");
        using var anonymous = new ServiceClient(system.Gateway.Address);
        var csrf = (BrowserSession.CsrfHeader, "1");
        var json = new StringContent(UserBody(system.UserId), Encoding.UTF8, "application/json");
        var athletePath = $"/internal/strava/athletes/{athlete.AthleteId}";

        // Attraverso il gateway (con la sessione dell'utente e senza): 404 sui percorsi interni e sugli endpoint OIDC non destinati al browser.
        var viaGateway = new List<ApiResponse>
        {
            await system.Session.GetAsync("/api/identity" + athletePath),
            await anonymous.GetAsync("/api/identity" + athletePath),
            await system.Session.SendAsync(HttpMethod.Post, "/api/identity/internal/strava/tokens", new { userId = system.UserId }),
            await system.Session.SendAsync(HttpMethod.Post, "/api/identity/internal/strava/deauthorized", new { athleteId = athlete.AthleteId }),
            await anonymous.SendAsync(HttpMethod.Post, "/api/identity/internal/strava/tokens", json, csrf),
            await anonymous.GetAsync("/api/identity/INTERNAL/strava/athletes/1"),
            await anonymous.GetAsync("/api/identity//internal/strava/athletes/1"),
            await anonymous.GetAsync("/api/identity/x/../internal/strava/athletes/1"),
        };
        // Anche alla radice del gateway (senza il prefisso /api/identity): nessuna rotta.
        foreach (var rootPath in new[] { "/internal/strava/tokens", "/connect/token", "/connect/introspect" })
        {
            viaGateway.Add(await anonymous.SendAsync(HttpMethod.Post, rootPath, ClientCredentialsForm(system), csrf));
        }

        foreach (var path in new[] { "/connect/token", "/connect/revocation", "/connect/introspect", "/connect/token/" })
        {
            viaGateway.Add(await anonymous.SendAsync(HttpMethod.Post, "/api/identity" + path, ClientCredentialsForm(system), csrf));
        }

        Assert.All(viaGateway, r => Assert.True(r.Status == HttpStatusCode.NotFound, $"atteso 404, ricevuto {(int)r.Status}"));
        Assert.All(viaGateway, r => Assert.DoesNotContain(athlete.AccessToken, r.Body, StringComparison.Ordinal));

        // Direttamente su identity: senza credenziali, con un token utente, con un token di un altro chiamante o di un'altra audience: rifiutati.
        using var identity = new ServiceClient(system.Identity.Address);
        var userToken = system.TokenHeader(system.UserId, ApiAudiences.Identity);
        var wrongAudience = system.TokenHeader(system.UserId, ApiAudiences.Ingestion);
        var otherCaller = ("Authorization", "Bearer " + system.Tokens.CreateService("metrica-altro-servizio", ApiAudiences.Identity));
        var ingestionOtherAudience = ("Authorization", "Bearer " + system.Tokens.CreateService("metrica-ingestion", ApiAudiences.Activities));
        var ingestionWithoutScope = ("Authorization", "Bearer " + system.Tokens.CreateService("metrica-ingestion", ApiAudiences.Identity, scope: "openid"));
        var rejected = new List<ApiResponse> { await identity.GetAsync(athletePath) };
        foreach (var header in new[] { userToken, wrongAudience, otherCaller, ingestionOtherAudience, ingestionWithoutScope })
        {
            rejected.Add(await identity.GetAsync(athletePath, header));
            rejected.Add(await identity.SendAsync(HttpMethod.Post, "/internal/strava/tokens", new StringContent(UserBody(system.UserId), Encoding.UTF8, "application/json"), header));
        }

        Assert.All(rejected, r => Assert.True(r.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, $"atteso 401/403, ricevuto {(int)r.Status}"));
        Assert.All(rejected, r => Assert.DoesNotContain(athlete.AccessToken, r.Body, StringComparison.Ordinal));

        // client_credentials con un segreto sbagliato o con un client sconosciuto: nessun token.
        var wrongSecret = "segreto-sbagliato-" + Guid.NewGuid().ToString("N");
        system.Secrets.AddSecret("segreto sbagliato del client di servizio", wrongSecret);
        var badSecret = await identity.SendAsync(HttpMethod.Post, "/connect/token", ClientCredentialsForm(system, secret: wrongSecret));
        var badClient = await identity.SendAsync(HttpMethod.Post, "/connect/token", ClientCredentialsForm(system, clientId: "metrica-sconosciuto"));
        Assert.All(new[] { badSecret, badClient }, r => Assert.True((int)r.Status is >= 400 and < 500, $"atteso 4xx, ricevuto {(int)r.Status}"));
        Assert.All(new[] { badSecret, badClient }, r => Assert.DoesNotContain("access_token", r.Body, StringComparison.Ordinal));

        // Controllo positivo: il token di servizio vero (come lo chiede ingestion) passa, e riceve solo cio' che serve.
        var bearer = await system.ServiceTokenAsync();
        var found = await identity.GetAsync(athletePath, ("Authorization", "Bearer " + bearer));
        Expect.Status(HttpStatusCode.OK, found);
        Assert.Equal(system.UserId, found.Document.GetProperty("userId").GetGuid());
        Assert.Single(found.Document.EnumerateObject());
        var tokens = await system.InternalTokensAsync(bearer, system.UserId);
        Expect.Status(HttpStatusCode.OK, tokens);
        Assert.Equal(athlete.AccessToken, tokens.Document.GetProperty("accessToken").GetString());
        Assert.Contains("no-store", string.Join(',', tokens.HeaderValues("Cache-Control")), StringComparison.Ordinal);

        // Nessun token (Strava, di servizio, utente) ne' segreto nei log dei quattro servizi.
        system.Secrets.AddSecret("token di servizio", bearer);
        system.AssertLogsContainNoPersonalData();
    }

    private static string UserBody(Guid userId) => $"{{\"userId\":\"{userId}\"}}";

    private static FormUrlEncodedContent ClientCredentialsForm(EndToEndSystem system, string? secret = null, string clientId = "metrica-ingestion") =>
        new(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = clientId,
            ["client_secret"] = secret ?? system.IngestionClientSecret,
            ["scope"] = "identity-internal",
        });
}
