using Microsoft.Extensions.DependencyInjection;
using Metrica.Contracts;
using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// Collegamento e scollegamento di Strava (REQ-010, REQ-011; AC-009): da un account con password, atleta gia' collegato
/// ad altri, scollegamento solo con un'altra via di accesso, account nati da Strava che aggiungono email e password.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Strava")]
public sealed class StravaLinkTests(TimescaleFixture db, NatsFixture nats)
{
    // ------------------------------------------------------------------------------------------ collegamento

    [Fact]
    public async Task Link_FromAnAccountWithAPassword_LinksStrava_KeepsTheSession_AndPublishesConnectionLinked()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (account, browser) = await system.RegisterWithBrowserAsync();

        var flow = await system.RunAsync(browser, "/external/strava/link?returnUrl=%2Fprofilo");

        Assert.Equal(302, flow.Callback?.Code);
        Assert.Equal("/profilo", flow.Callback!.Header("Location"));
        var me = (await browser.GetAsync("/account/me")).Json();
        Assert.Equal(account.Id, me.GetProperty("id").GetGuid());   // nessun nuovo utente
        Assert.True(me.GetProperty("stravaLinked").GetBoolean());
        Assert.True(me.GetProperty("hasPassword").GetBoolean());
        Assert.Equal(account.Email, me.GetProperty("email").GetString());
        Assert.Equal(account.DisplayName, me.GetProperty("displayName").GetString());   // il nome di Strava non lo sostituisce

        Assert.Equal(account.Id, await StravaDb.UserOfAthleteAsync(system.AdminConnectionString, athlete.AthleteId));
        var row = await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, account.Id);
        var protector = system.Accounts.Host.Services.GetRequiredService<TokenProtector>();
        Assert.Equal(athlete.AccessToken, protector.Unprotect(row!.AccessTokenEnc, row.KeyId, $"strava:{account.Id:D}:access"));

        // Solo ConnectionLinked (la registrazione e' quella con password di prima): nessun UserRegistered(strava).
        var outbox = await AccountsDb.OutboxOfUserAsync(system.AdminConnectionString, account.Id);
        Assert.Equal(2, outbox.Count);
        var registered = Assert.Single(outbox, e => e.Type == EventNames.UserRegistered);
        Assert.Contains("\"method\":\"password\"", registered.Payload, StringComparison.Ordinal);
        var linked = Assert.Single(outbox, e => e.Type == EventNames.ConnectionLinked);
        Assert.Contains("\"provider\":\"strava\"", linked.Payload, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/external/strava/link")]
    [InlineData("/external/strava/link?returnUrl=%2Fprofilo")]
    public async Task Link_WithoutASession_Is401Unauthenticated_AndDoesNotContactStrava(string path)
    {
        await using var system = await StravaSystem.StartAsync(db, nats);

        var reply = await system.NewBrowser().GetAsync(path);

        Assert.Equal(401, reply.Code);
        Assert.Equal("urn:metrica:problem:unauthenticated", reply.ProblemType);
        Assert.Null(reply.Header("Location"));
        Assert.Empty(system.Strava.AuthorizeRequests);
    }

    [Fact]
    public async Task Link_WithAnInvalidReturnUrl_Is400()
    {
        await using var system = await StravaSystem.StartAsync(db, nats);
        var (_, browser) = await system.RegisterWithBrowserAsync();

        var reply = await browser.GetAsync("/external/strava/link?returnUrl=" + Uri.EscapeDataString("//evil.example"));

        Assert.Equal(400, reply.Code);
        Assert.Equal("urn:metrica:problem:invalid-return-url", reply.ProblemType);
        Assert.Empty(system.Strava.AuthorizeRequests);
    }

    [Fact]
    public async Task Link_WhenTheSessionIsGoneAtTheCallback_RedirectsToTheProfileWithStravaSession_AndLinksNothing()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (_, browser) = await system.RegisterWithBrowserAsync();
        var (_, callbackPath) = await system.PrepareAsync(browser, "/external/strava/link");
        browser.DropCookie(AccountClient.CookieName);

        var reply = await browser.GetAsync(callbackPath!);

        AssertProfileError(reply, "strava-session");
        Assert.Equal(0, await StravaDb.CountLoginsOfAthleteAsync(system.AdminConnectionString, athlete.AthleteId));
        Assert.Equal(0, await StravaDb.CountConnectionsOfAthleteAsync(system.AdminConnectionString, athlete.AthleteId));
    }

    [Fact]
    public async Task Link_WhenTheSessionAtTheCallbackIsAnotherUsers_RedirectsToTheProfileWithStravaSession_AndLinksNothing()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (_, starter) = await system.RegisterWithBrowserAsync();
        var (other, otherBrowser) = await system.RegisterWithBrowserAsync();
        var (_, callbackPath) = await system.PrepareAsync(starter, "/external/strava/link");

        // Nello stesso browser, tra l'avvio e il ritorno, la sessione passa a un altro utente.
        starter.CopySessionFrom(otherBrowser);
        var reply = await starter.GetAsync(callbackPath!);

        AssertProfileError(reply, "strava-session");
        Assert.Equal(0, await StravaDb.CountLoginsOfAthleteAsync(system.AdminConnectionString, athlete.AthleteId));
        Assert.Equal(0, await StravaDb.CountLoginsOfUserAsync(system.AdminConnectionString, other.Id));
    }

    [Fact]
    public async Task Link_OfAnAthleteAlreadyLinkedToAnotherUser_RedirectsToTheProfileWithStravaAlreadyLinked_AndChangesNothing()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (owner, _, _) = await system.SignInAsync();
        var ownerBefore = await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, owner);
        var (account, browser) = await system.RegisterWithBrowserAsync();
        var outboxBefore = await AccountsDb.OutboxOfUserAsync(system.AdminConnectionString, account.Id);

        system.Strava.NextAthlete = athlete with { AccessToken = "acc-intruso-" + Guid.NewGuid().ToString("N") };
        var flow = await system.RunAsync(browser, "/external/strava/link");

        AssertProfileError(flow.Callback!, "strava-already-linked");

        // Il proprietario conserva collegamento e token; l'altro utente resta senza Strava e con la sua sessione.
        Assert.Equal(owner, await StravaDb.UserOfAthleteAsync(system.AdminConnectionString, athlete.AthleteId));
        var ownerAfter = await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, owner);
        Assert.Equal(ownerBefore!.AccessTokenEnc, ownerAfter!.AccessTokenEnc);
        Assert.Equal(ownerBefore.RefreshTokenEnc, ownerAfter.RefreshTokenEnc);
        Assert.Null(await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, account.Id));
        Assert.Equal(0, await StravaDb.CountLoginsOfUserAsync(system.AdminConnectionString, account.Id));
        var me = (await browser.GetAsync("/account/me")).Json();
        Assert.Equal(account.Id, me.GetProperty("id").GetGuid());
        Assert.False(me.GetProperty("stravaLinked").GetBoolean());
        Assert.Equal(outboxBefore.Count, (await AccountsDb.OutboxOfUserAsync(system.AdminConnectionString, account.Id)).Count);
        Assert.Single(await AccountsDb.OutboxOfUserAsync(system.AdminConnectionString, owner), e => e.Type == EventNames.ConnectionLinked);
    }

    [Fact]
    public async Task Link_OfAnotherAthlete_WhenTheUserIsAlreadyLinked_RedirectsToTheProfileWithStravaAlreadyLinked_AndKeepsTheFirstLink()
    {
        var first = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: first);
        var (account, browser) = await system.RegisterWithBrowserAsync();
        Assert.Equal(302, (await system.RunAsync(browser, "/external/strava/link")).Callback?.Code);
        var before = await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, account.Id);

        var other = TestStravaServer.NewAthlete();
        system.Strava.NextAthlete = other;
        var flow = await system.RunAsync(browser, "/external/strava/link");

        AssertProfileError(flow.Callback!, "strava-already-linked");
        Assert.Equal(account.Id, await StravaDb.UserOfAthleteAsync(system.AdminConnectionString, first.AthleteId));
        Assert.Null(await StravaDb.UserOfAthleteAsync(system.AdminConnectionString, other.AthleteId));
        var after = await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, account.Id);
        Assert.Equal(before!.AccessTokenEnc, after!.AccessTokenEnc);
        Assert.Equal(first.AthleteId, after.AthleteId);
    }

    [Fact]
    public async Task Link_OfTheSameAthleteAgain_RefreshesTheTokens_WithoutASecondEvent()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (account, browser) = await system.RegisterWithBrowserAsync();
        Assert.Equal(302, (await system.RunAsync(browser, "/external/strava/link")).Callback?.Code);

        var renewed = athlete with { AccessToken = "acc-rinnovato-" + Guid.NewGuid().ToString("N") };
        system.Strava.NextAthlete = renewed;
        var flow = await system.RunAsync(browser, "/external/strava/link");

        Assert.Equal(302, flow.Callback?.Code);
        var row = await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, account.Id);
        var protector = system.Accounts.Host.Services.GetRequiredService<TokenProtector>();
        Assert.Equal(renewed.AccessToken, protector.Unprotect(row!.AccessTokenEnc, row.KeyId, $"strava:{account.Id:D}:access"));
        Assert.Single(await AccountsDb.OutboxOfUserAsync(system.AdminConnectionString, account.Id), e => e.Type == EventNames.ConnectionLinked);
    }

    [Fact]
    public async Task ASignInWithStrava_ByAnAthleteLinkedToAPasswordAccount_OpensThatAccount()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (account, linker) = await system.RegisterWithBrowserAsync();
        Assert.Equal(302, (await system.RunAsync(linker, "/external/strava/link")).Callback?.Code);

        var (userId, _, _) = await system.SignInAsync();

        Assert.Equal(account.Id, userId);
        Assert.Single(await AccountsDb.OutboxOfUserAsync(system.AdminConnectionString, account.Id), e => e.Type == EventNames.UserRegistered);
    }

    // ------------------------------------------------------------------------------------------ errori del collegamento: reindirizzamento al Profilo

    /// <summary>302 a un percorso locale fisso con un codice di una lista chiusa; nessun cookie di sessione toccato.</summary>
    private static void AssertProfileError(Reply reply, string code)
    {
        Assert.Equal(302, reply.Code);
        Assert.Equal("/profilo?error=" + code, reply.Header("Location"));
        Assert.Null(reply.ProblemType);
        Assert.DoesNotContain(reply.SetCookies, c => c.StartsWith(AccountClient.CookieName + "=", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(StravaAuthorizeBehavior.Deny, StravaTokenBehavior.Normal, "strava-denied")]
    [InlineData(StravaAuthorizeBehavior.Approve, StravaTokenBehavior.ServerError, "strava-unavailable")]
    [InlineData(StravaAuthorizeBehavior.Approve, StravaTokenBehavior.TooManyRequests, "strava-unavailable")]
    [InlineData(StravaAuthorizeBehavior.Approve, StravaTokenBehavior.MissingAthlete, "strava-unavailable")]
    public async Task Link_WhenStravaDeniesOrIsUnavailable_RedirectsToTheProfile_AndKeepsTheSession(
        StravaAuthorizeBehavior authorize, StravaTokenBehavior token, string error)
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (account, browser) = await system.RegisterWithBrowserAsync();
        system.Strava.AuthorizeBehavior = authorize;
        system.Strava.TokenBehavior = token;

        var flow = await system.RunAsync(browser, "/external/strava/link?returnUrl=%2Fprofilo");

        AssertProfileError(flow.Callback!, error);
        Assert.Equal(0, await StravaDb.CountLoginsOfUserAsync(system.AdminConnectionString, account.Id));
        Assert.Equal(0, await StravaDb.CountLoginsOfAthleteAsync(system.AdminConnectionString, athlete.AthleteId));
        Assert.Equal(200, (await browser.GetAsync("/account/me")).Code);
    }

    [Fact]
    public async Task Link_Errors_NeverRedirectOutsideTheFixedLocalPath_WhateverTheRequestCarries()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (_, browser) = await system.RegisterWithBrowserAsync();
        var (_, callbackPath) = await system.PrepareAsync(browser, "/external/strava/link?returnUrl=%2Fprofilo");
        browser.DropCookie(AccountClient.CookieName);

        var reply = await browser.GetAsync(callbackPath! + "&returnUrl=" + Uri.EscapeDataString("https://evil.example/") + "&error_description=%2F%2Fevil.example");

        var location = reply.Header("Location")!;
        Assert.Equal(302, reply.Code);
        Assert.StartsWith("/profilo?error=strava-", location, StringComparison.Ordinal);
        Assert.DoesNotContain("evil", location, StringComparison.Ordinal);
        Assert.DoesNotContain("//", location, StringComparison.Ordinal);
        Assert.DoesNotContain("state=", location, StringComparison.Ordinal);
        Assert.DoesNotContain("code=", location, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SignIn_Errors_StillRedirectToTheLoginPage_NotToTheProfile()
    {
        await using var system = await StravaSystem.StartAsync(db, nats);
        system.Strava.AuthorizeBehavior = StravaAuthorizeBehavior.Deny;

        var flow = await system.RunAsync(system.NewBrowser(), "/external/strava/start");

        Assert.Equal("/accedi?error=strava-denied", flow.Callback!.Header("Location"));
    }

    // ------------------------------------------------------------------------------------------ scollegamento

    [Fact]
    public async Task Unlink_WithAPassword_DeletesTheLoginAndTheTokens_AndPublishesConnectionRevoked()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (account, browser) = await system.RegisterWithBrowserAsync();
        Assert.Equal(302, (await system.RunAsync(browser, "/external/strava/link")).Callback?.Code);

        var reply = await browser.DeleteAsync("/external/strava");

        Assert.Equal(204, reply.Code);
        Assert.Empty(reply.Body);
        Assert.Equal(0, await StravaDb.CountLoginsOfUserAsync(system.AdminConnectionString, account.Id));
        Assert.Null(await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, account.Id));
        Assert.Equal(0, await StravaDb.CountLoginsOfAthleteAsync(system.AdminConnectionString, athlete.AthleteId));
        var me = (await browser.GetAsync("/account/me")).Json();
        Assert.False(me.GetProperty("stravaLinked").GetBoolean());

        var outbox = await AccountsDb.OutboxOfUserAsync(system.AdminConnectionString, account.Id);
        var revoked = Assert.Single(outbox, e => e.Type == EventNames.ConnectionRevoked);
        Assert.Equal(EventNames.ConnectionRevokedSubject, revoked.Subject);
        Assert.Contains("\"provider\":\"strava\"", revoked.Payload, StringComparison.Ordinal);
        Assert.DoesNotContain(athlete.AccessToken, revoked.Payload, StringComparison.Ordinal);

        // Lo stesso account puo' accedere ancora con la password e l'atleta si puo' collegare di nuovo (anche ad altri).
        Assert.Equal(204, (await system.Accounts.Client.NewSession().PostAsync("/account/login", new { email = account.Email, password = account.Password })).Code);
        Assert.Equal(0, await StravaDb.RowsContainingAsync(system.AdminConnectionString, athlete.AccessToken));
    }

    [Fact]
    public async Task Unlink_Twice_IsIdempotent_WithASingleEvent()
    {
        await using var system = await StravaSystem.StartAsync(db, nats);
        var (account, browser) = await system.RegisterWithBrowserAsync();
        Assert.Equal(302, (await system.RunAsync(browser, "/external/strava/link")).Callback?.Code);

        Assert.Equal(204, (await browser.DeleteAsync("/external/strava")).Code);
        Assert.Equal(204, (await browser.DeleteAsync("/external/strava")).Code);

        Assert.Single(await AccountsDb.OutboxOfUserAsync(system.AdminConnectionString, account.Id), e => e.Type == EventNames.ConnectionRevoked);
    }

    [Fact]
    public async Task Unlink_WithoutASession_Is401()
    {
        await using var system = await StravaSystem.StartAsync(db, nats);

        var reply = await system.NewBrowser().DeleteAsync("/external/strava");

        Assert.Equal(401, reply.Code);
        Assert.Equal("urn:metrica:problem:unauthenticated", reply.ProblemType);
    }

    [Fact]
    public async Task Unlink_OfAnAccountBornFromStravaWithoutAPassword_Is409_AndDeletesNothing()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (userId, browser, _) = await system.SignInAsync();
        var before = await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, userId);

        var reply = await browser.DeleteAsync("/external/strava");

        Assert.Equal(409, reply.Code);
        Assert.Equal("urn:metrica:problem:strava-last-login", reply.ProblemType);
        Assert.Equal(userId, await StravaDb.UserOfAthleteAsync(system.AdminConnectionString, athlete.AthleteId));
        var after = await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, userId);
        Assert.Equal(before!.AccessTokenEnc, after!.AccessTokenEnc);
        Assert.Empty(await StravaDb.EventsAsync(system.AdminConnectionString, userId, EventNames.ConnectionRevoked));
    }

    [Fact]
    public async Task AnAccountBornFromStrava_CanAddEmailAndPassword_AndThenUnlink()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (userId, browser, _) = await system.SignInAsync();
        var email = Unique.Email();
        var password = Unique.Password();

        var credentials = await browser.PostAsync("/account/credentials", new { email, password });
        Assert.Equal(200, credentials.Code);
        var unlink = await browser.DeleteAsync("/external/strava");

        Assert.Equal(204, unlink.Code);
        Assert.Null(await StravaDb.UserOfAthleteAsync(system.AdminConnectionString, athlete.AthleteId));
        Assert.Null(await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, userId));
        Assert.Single(await StravaDb.EventsAsync(system.AdminConnectionString, userId, EventNames.ConnectionRevoked));

        // L'account sopravvive e si usa con email e password (la sessione della Strava e' ancora valida dopo `credentials`).
        var me = (await browser.GetAsync("/account/me")).Json();
        Assert.Equal(userId, me.GetProperty("id").GetGuid());
        Assert.True(me.GetProperty("hasPassword").GetBoolean());
        Assert.False(me.GetProperty("stravaLinked").GetBoolean());
        Assert.Equal(204, (await system.Accounts.Client.NewSession().PostAsync("/account/login", new { email, password })).Code);
    }

    [Fact]
    public async Task Unlink_ConcurrentWithALink_LeavesAConsistentState()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (account, browser) = await system.RegisterWithBrowserAsync();
        Assert.Equal(302, (await system.RunAsync(browser, "/external/strava/link")).Callback?.Code);
        system.Strava.TokenDelay = TimeSpan.FromMilliseconds(200);
        var (_, callbackPath) = await system.PrepareAsync(browser, "/external/strava/link");

        var replies = await Task.WhenAll(browser.GetAsync(callbackPath!), browser.DeleteAsync("/external/strava"));

        Assert.All(replies, r => Assert.Contains(r.Code, new[] { 204, 302 }));
        // Qualunque sia l'ordine, login e connessione ci sono entrambi o mancano entrambi: mai righe parziali.
        var logins = await StravaDb.CountLoginsOfUserAsync(system.AdminConnectionString, account.Id);
        var connections = await StravaDb.CountConnectionsOfAthleteAsync(system.AdminConnectionString, athlete.AthleteId);
        Assert.Equal(logins, connections);
        Assert.DoesNotContain(system.Logs.Entries, e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Error);
    }
}
