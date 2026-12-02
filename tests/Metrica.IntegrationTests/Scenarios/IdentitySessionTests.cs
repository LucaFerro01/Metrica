using System.Net;
using System.Text.RegularExpressions;
using Metrica.IntegrationTests.Files;
using Metrica.IntegrationTests.Support;
using Metrica.TestInfrastructure;

namespace Metrica.IntegrationTests.Scenarios;

/// <summary>AC-003, AC-005, AC-007, AC-010 e AC-011: sessione del gateway, rinnovo, CSRF, cambio password e uscita con i servizi veri.</summary>
[Collection(E2eCollection.Name)]
[Trait("Category", "Identity")]
public sealed partial class IdentitySessionTests(TimescaleFixture db, NatsFixture nats)
{
    /// <summary>Piu' dei 5 secondi dell'access token degli scenari (tolleranza dell'orologio 0).</summary>
    private static readonly TimeSpan PastAccessToken = TimeSpan.FromSeconds(6.5);

    [GeneratedRegex(@"eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}")]
    private static partial Regex JwtShape();

    [Fact]
    public async Task Ac003_WithoutASession_ApiIs401_AndAfterSignIn_TheCookieIsHttpOnly_NoTokenReachesTheBrowser_AndTheReturnPathIsKept()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, new SystemOptions { SignInDefaultUser = false });
        var browser = system.Session;

        var anonymousList = await browser.GetAsync("/api/activities");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousList.Status);
        Assert.Empty(anonymousList.Body);
        Assert.False(anonymousList.IsRedirect);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.UploadAsync(GatewayApi.UploadPath, "x.gpx", [1, 2, 3])).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.SessionAsync()).Status);

        var register = await browser.PostIdentityAsync("account/register", new { email = browser.Email, password = browser.Password, displayName = browser.DisplayName });
        Assert.Equal(HttpStatusCode.Created, register.Status);
        var outcome = await browser.BeginLoginAsync("/attivita?pagina=2");

        // Si torna alla pagina richiesta.
        Assert.Equal("/attivita?pagina=2", outcome.Last.Location);
        // Il cookie di sessione e' HttpOnly e il suo valore non e' un token.
        var setCookie = outcome.Last.SetCookie(BrowserSession.SessionCookie);
        Assert.NotNull(setCookie);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(JwtShape(), browser.Cookie(BrowserSession.SessionCookie)!);

        // Tutti i cookie che il browser ha ricevuto in tutto il flusso sono HttpOnly (e senza token).
        foreach (var header in outcome.Responses.Concat([register]).SelectMany(r => r.SetCookies))
        {
            Assert.Contains("httponly", header, StringComparison.OrdinalIgnoreCase);
        }

        // Nessun token in nessuna risposta vista dal browser: corpi, intestazioni, cookie; neanche in quelle di dopo.
        var session = await browser.SessionAsync();
        Expect.Status(HttpStatusCode.OK, session);
        var list = await system.Api.ListAsync();
        Expect.Status(HttpStatusCode.OK, list);
        foreach (var response in outcome.Responses.Concat([register, session, list]))
        {
            Assert.DoesNotMatch(JwtShape(), response.Body);
            Assert.DoesNotContain(response.Headers.Values.SelectMany(v => v).Concat(response.SetCookies), v => JwtShape().IsMatch(v));
            Assert.DoesNotContain("access_token", response.Body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("refresh_token", response.Body, StringComparison.OrdinalIgnoreCase);
        }

        Assert.All(browser.Cookies.Values, v => Assert.DoesNotMatch(JwtShape(), v));
        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac005_ExpiredAccessToken_IsRenewedTransparently_AndTheCallSucceeds()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats);
        int TokenCalls() => system.Identity.Requests.All.Count(r => r.Method == "POST" && r.PathAndQuery.StartsWith("/connect/token", StringComparison.Ordinal));
        Assert.Equal(1, TokenCalls());   // lo scambio del codice dell'accesso
        var tokensBefore = (await system.Db.OidcTokenStatusesAsync(system.UserId, "refresh_token")).Count;

        await Task.Delay(PastAccessToken);   // l'access token da 5 s e' scaduto
        var seen = system.Activities.Requests.Count;
        Expect.Status(HttpStatusCode.OK, await system.Api.ListAsync());
        Assert.Equal(2, TokenCalls());   // un rinnovo, non un nuovo accesso

        // Il servizio ha ricevuto un access token nuovo (valido), e il refresh token e' ruotato: ne esiste uno nuovo valido.
        Assert.Contains(system.Activities.Requests.Since(seen), r => r.Header("Authorization")?.StartsWith("Bearer ", StringComparison.Ordinal) == true);
        var refresh = await system.Db.OidcTokenStatusesAsync(system.UserId, "refresh_token");
        Assert.True(refresh.Count > tokensBefore, "il rinnovo non ha emesso un nuovo refresh token");
        Assert.Contains("valid", refresh);
        system.AssertNoErrorsSince(0);
    }

    [Fact]
    public async Task Ac005_ReusingARotatedRefreshToken_OutsideTheLeeway_RevokesTheAuthorization()
    {
        await using var system = await EndToEndSystem.StartAsync(
            db, nats, new SystemOptions { Identity = new Dictionary<string, string> { ["Identity:Tokens:ReuseLeewaySeconds"] = "0" } });
        var oidc = new ManualOidc(system, system.Session);

        var first = await oidc.AuthorizeAsync();
        var rotated = await oidc.RefreshAsync(first.RefreshToken);
        Expect.Status(HttpStatusCode.OK, rotated);
        var second = oidc.ReadRegistered(rotated);
        Assert.NotEqual(first.RefreshToken, second.RefreshToken);

        // Il refresh token gia' ruotato, riusato fuori tolleranza, e' rifiutato...
        var reuse = await oidc.RefreshAsync(first.RefreshToken);
        Assert.Equal(HttpStatusCode.BadRequest, reuse.Status);
        Assert.Equal("invalid_grant", reuse.Document.GetProperty("error").GetString());

        // ...e con lui l'autorizzazione e' revocata: neanche quello nuovo, che era valido un attimo prima, rinnova piu'.
        var afterwards = await oidc.RefreshAsync(second.RefreshToken);
        Assert.Equal(HttpStatusCode.BadRequest, afterwards.Status);
        Assert.Contains("revoked", await system.Db.OidcAuthorizationStatusesAsync(system.UserId));
        // La revoca e' dell'autorizzazione di quel flusso: la sessione del gateway (un'altra autorizzazione) non ne risente.
        Assert.Equal(1, (await system.Db.OidcTokenStatusesAsync(system.UserId, "refresh_token")).Count(t => t == "valid"));
        await Task.Delay(PastAccessToken);
        Expect.Status(HttpStatusCode.OK, await system.Api.ListAsync());
    }

    [Fact]
    public async Task TokenEndpointAndInternalPaths_AreNotReachableThroughTheGateway_AndIdentityIsNotContacted()
    {
        // strava-sync T04 (DEC-016): lo scambio del token si fa solo dall'indirizzo interno di identity.
        await using var system = await EndToEndSystem.StartAsync(db, nats);
        var before = system.Identity.Requests.All.Count();

        var token = await system.Session.SendAsync(HttpMethod.Post, "/api/identity/connect/token", null, csrf: true);
        var revocation = await system.Session.SendAsync(HttpMethod.Post, "/api/identity/connect/revocation", null, csrf: true);
        var internalPath = await system.Session.GetAsync("/api/identity/internal/strava/tokens");

        Assert.Equal(HttpStatusCode.NotFound, token.Status);
        Assert.Equal(HttpStatusCode.NotFound, revocation.Status);
        Assert.Equal(HttpStatusCode.NotFound, internalPath.Status);
        Assert.Equal(before, system.Identity.Requests.All.Count());
    }

    [Fact]
    public async Task Ac005_WhenIdentityRevokesTheAuthorization_TheGatewaySessionCannotRenew_AndApiIs401()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats);
        Expect.Status(HttpStatusCode.OK, await system.Api.ListAsync());

        // Il refresh token del gateway non si puo' riusare dal test (resta sul server): si riproduce l'effetto della revoca per
        // riuso (autorizzazione e token revocati su identity, provato sopra con un flusso fatto a mano) e si guarda il gateway.
        await system.Db.RevokeAllOidcAsync(system.UserId);
        await Task.Delay(PastAccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await system.Api.ListAsync()).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await system.Session.SessionAsync()).Status);
    }

    [Fact]
    public async Task Ac007_PostWithTheSessionCookieButWithoutTheHeader_Is403_AndNothingIsSaved_WithTheHeaderItIs202()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats);
        var file = new GpxTrack { Seed = Guid.NewGuid(), Points = 60, Start = new DateTimeOffset(2024, 6, 1, 6, 0, 0, TimeSpan.Zero) }.Build();
        system.Protect(file.Probes);

        var without = await system.Session.UploadAsync(GatewayApi.UploadPath, file.FileName, file.Content, csrf: false);
        Expect.Status(HttpStatusCode.Forbidden, without);
        Assert.Equal("urn:metrica:problem:csrf-required", without.ProblemType);
        Assert.DoesNotContain(system.Ingestion.Requests.All, r => r.Method == "POST");
        Assert.Equal(0L, await system.Db.UploadCountAsync());
        Assert.Empty(await system.Db.OutboxAsync());

        // Anche logout e le route di identity: stessa regola, e la sessione resta viva.
        Assert.Equal(HttpStatusCode.Forbidden, (await system.Session.LogoutAsync(csrf: false)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await system.Session.PostIdentityAsync("account/logout", new { }, csrf: false)).Status);
        Expect.Status(HttpStatusCode.OK, await system.Api.ListAsync());

        var with = await system.UploadAsync(file);
        Expect.Status(HttpStatusCode.Accepted, with);
        await system.Api.WaitForActivityAsync(file.Sha256);
        Assert.Equal(1L, await system.Db.UploadCountAsync(system.UserId));
        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac010_ChangingThePassword_RevokesTheOtherSession_TheNewPasswordWorks_TheOldOneDoesNot()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats);
        var first = system.Session;
        var second = system.NewBrowser(first.Email, first.Password);
        Assert.Equal(HttpStatusCode.NoContent, (await second.SignInAsync()).Status);
        Assert.Equal(first.UserId, second.UserId);
        Expect.Status(HttpStatusCode.OK, await second.GetAsync("/api/activities"));
        const string newPassword = "nuova-password-0123456789";

        // Rifiuti: password troppo corta, password attuale errata (nulla cambia).
        var weak = await first.PostIdentityAsync("account/password", new { currentPassword = first.Password, newPassword = "corta" });
        Assert.Equal(HttpStatusCode.BadRequest, weak.Status);
        Assert.Equal("urn:metrica:problem:weak-password", weak.ProblemType);
        var badCurrent = await first.PostIdentityAsync("account/password", new { currentPassword = "attuale-sbagliata-123", newPassword });
        Assert.Equal(HttpStatusCode.BadRequest, badCurrent.Status);
        Assert.Equal("urn:metrica:problem:current-password-wrong", badCurrent.ProblemType);
        Assert.Contains("valid", await system.Db.OidcTokenStatusesAsync(system.UserId, "refresh_token"));

        var changed = await first.PostIdentityAsync("account/password", new { currentPassword = first.Password, newPassword });
        Assert.Equal(HttpStatusCode.NoContent, changed.Status);

        // Tutti i refresh token dell'utente sono revocati: la seconda sessione, scaduto l'access token, non si rinnova piu'.
        Assert.DoesNotContain("valid", await system.Db.OidcTokenStatusesAsync(system.UserId, "refresh_token"));
        await Task.Delay(PastAccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.GetAsync("/api/activities")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.SessionAsync()).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await first.GetAsync("/api/activities")).Status);

        // Il nuovo accesso funziona con la nuova password e non con la vecchia.
        var oldPassword = await system.NewBrowser(first.Email).SignInAsync(first.Password);
        Assert.Equal(HttpStatusCode.BadRequest, oldPassword.Status);
        var fresh = system.NewBrowser(first.Email);
        Assert.Equal(HttpStatusCode.NoContent, (await fresh.SignInAsync(newPassword)).Status);
        Assert.Equal(system.UserId, fresh.UserId);
        Expect.Status(HttpStatusCode.OK, await fresh.GetAsync("/api/activities"));
        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac011_SignOut_DeletesTheCookie_ApiIs401_AndTheRefreshTokenIsRevoked_ButAnotherSessionSurvives()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats);
        var other = system.NewBrowser(system.Session.Email, system.Session.Password);
        Assert.Equal(HttpStatusCode.NoContent, (await other.SignInAsync()).Status);
        Assert.Equal(2, (await system.Db.OidcTokenStatusesAsync(system.UserId, "refresh_token")).Count(s => s == "valid"));
        Assert.NotNull(system.Session.Cookie(BrowserSession.SessionCookie));

        var oldCookie = system.Session.Cookie(BrowserSession.SessionCookie)!;
        var logout = await system.Session.LogoutAsync();
        Assert.Equal(HttpStatusCode.NoContent, logout.Status);

        // Il cookie e' eliminato (il server lo scade) e il browser non lo ha piu'.
        var deleted = logout.SetCookie(BrowserSession.SessionCookie);
        Assert.NotNull(deleted);
        Assert.Matches(@"(?i)expires=\w{3}, \d{2} \w{3} (19|20[01])\d", deleted!);
        Assert.Null(system.Session.Cookie(BrowserSession.SessionCookie));

        // Anche reinviando a mano il vecchio cookie (access token ancora valido) la sessione lato server non esiste piu'.
        var replay = await system.Session.GetAsync("/api/activities", ("Cookie", $"{BrowserSession.SessionCookie}={oldCookie}"));
        Assert.Equal(HttpStatusCode.Unauthorized, replay.Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await system.Api.ListAsync()).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await system.Session.SessionAsync()).Status);

        // Il refresh token di quella sessione e' revocato su identity (revoca ricevuta e stato nel database); l'altra sessione resta valida (REQ-005).
        Assert.Contains(system.Identity.Requests.All, r => r.Method == "POST" && r.PathAndQuery.StartsWith("/connect/revocation", StringComparison.Ordinal));
        var statuses = await system.Db.OidcTokenStatusesAsync(system.UserId, "refresh_token");
        Assert.Equal(1, statuses.Count(s => s == "valid"));
        await Task.Delay(PastAccessToken);
        Expect.Status(HttpStatusCode.OK, await other.GetAsync("/api/activities"));
        system.AssertLogsContainNoPersonalData();
    }
}
