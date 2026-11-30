using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Metrica.Contracts;
using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// Accesso e registrazione con Strava (REQ-009, REQ-012, REQ-024, REQ-026; AC-008; DEC-004, DEC-005, DEC-013, DEC-014,
/// DEC-017) contro un finto Strava in processo: redirect_uri e scope, primo accesso, accessi successivi, token cifrati,
/// consenso negato, state manomesso, provider non disponibile, concorrenza, cookie.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Strava")]
public sealed class StravaSignInTests(TimescaleFixture db, NatsFixture nats)
{
    // ------------------------------------------------------------------------------------------ redirect_uri e scope

    [Fact]
    public async Task Start_SendsStravaTheConfiguredRedirectUri_TheExactScope_AndAState_AndTheCodeExchangeTheSameRedirectUri()
    {
        await using var system = await StravaSystem.StartAsync(db, nats);

        var flow = await system.RunAsync(system.NewBrowser(), "/external/strava/start?returnUrl=%2Fhome");

        Assert.Equal(302, flow.Callback?.Code);
        Assert.StartsWith(system.Strava.AuthorizeEndpoint + "?", flow.Start.Header("Location"), StringComparison.Ordinal);
        var request = Assert.Single(system.Strava.AuthorizeRequests);
        Assert.Equal(StravaSystem.ExpectedRedirectUri, request["redirect_uri"]);
        Assert.Equal("read,activity:read_all", request["scope"]);
        Assert.Equal("code", request["response_type"]);
        Assert.Equal(StravaSystem.ClientId, request["client_id"]);
        Assert.False(string.IsNullOrWhiteSpace(request["state"]));
        Assert.DoesNotContain("code_challenge", request.Keys);   // PKCE disattivato (DEC-005)

        // Lo scambio del codice porta lo stesso redirect_uri, il secret nel corpo e il tipo di concessione.
        var token = Assert.Single(system.Strava.TokenRequests);
        Assert.Equal(StravaSystem.ExpectedRedirectUri, token.Form["redirect_uri"]);
        Assert.Equal(StravaSystem.ClientSecret, token.Form["client_secret"]);
        Assert.Equal(StravaSystem.ClientId, token.Form["client_id"]);
        Assert.Equal("authorization_code", token.Form["grant_type"]);
        Assert.StartsWith("application/x-www-form-urlencoded", token.ContentType, StringComparison.Ordinal);
        Assert.DoesNotContain("code_verifier", token.Form.Keys);
    }

    [Fact]
    public async Task TheRedirectUri_NeverComesFromTheRequest_NotFromHostNorFromForwardedHost()
    {
        await using var system = await StravaSystem.StartAsync(db, nats);
        var hostile = new[] { ("Host", "evil.example"), ("X-Forwarded-Host", "evil.example") };

        var flow = await system.RunAsync(system.NewBrowser(), "/external/strava/start", hostile);

        Assert.Equal(302, flow.Callback?.Code);
        var request = Assert.Single(system.Strava.AuthorizeRequests);
        Assert.Equal(StravaSystem.ExpectedRedirectUri, request["redirect_uri"]);
        var token = Assert.Single(system.Strava.TokenRequests);
        Assert.Equal(StravaSystem.ExpectedRedirectUri, token.Form["redirect_uri"]);
    }

    [Fact]
    public async Task Start_WithoutCredentialsOverridingTheEndpoints_UsesTheStravaAddresses()
    {
        await using var system = await StravaSystem.StartAsync(
            db,
            nats,
            settings: new Dictionary<string, string?>
            {
                ["Strava:AuthorizationEndpoint"] = null,
                ["Strava:TokenEndpoint"] = null,
            });

        var options = system.Accounts.Host.Services.GetRequiredService<IOptions<StravaOptions>>().Value;
        var start = await system.NewBrowser().GetAsync("/external/strava/start");

        Assert.Equal("https://www.strava.com/oauth/authorize", options.AuthorizationEndpoint);
        Assert.Equal("https://www.strava.com/oauth/token", options.TokenEndpoint);
        Assert.Equal(302, start.Code);
        Assert.StartsWith("https://www.strava.com/oauth/authorize?", start.Header("Location"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheOAuthScheme_IsConfiguredAsDecided()
    {
        await using var system = await StravaSystem.StartAsync(db, nats);
        var services = system.Accounts.Host.Services;

        var scheme = await services.GetRequiredService<IAuthenticationSchemeProvider>().GetSchemeAsync("Strava");
        var oauth = services.GetRequiredService<IOptionsMonitor<OAuthOptions>>().Get("Strava");
        var external = services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get("metrica.external");

        Assert.Equal(typeof(StravaOAuthHandler), scheme!.HandlerType);
        Assert.False(oauth.UsePkce);
        Assert.False(oauth.SaveTokens);
        Assert.Equal("/external/strava/callback", oauth.CallbackPath.Value);
        Assert.Equal("metrica.external", oauth.SignInScheme);
        Assert.Equal(["read,activity:read_all"], oauth.Scope);
        Assert.Equal(SameSiteMode.Lax, oauth.CorrelationCookie.SameSite);
        Assert.Equal(CookieSecurePolicy.SameAsRequest, oauth.CorrelationCookie.SecurePolicy);
        Assert.True(oauth.CorrelationCookie.HttpOnly);
        // Contratto con il gateway (CredentialBoundary): solo i cookie con questo prefisso arrivano a identity (trovato da T11).
        Assert.Equal(".AspNetCore.Correlation.Strava.", oauth.CorrelationCookie.Name);

        Assert.Equal("metrica.external", external.Cookie.Name);
        Assert.Equal(SameSiteMode.Lax, external.Cookie.SameSite);
        Assert.True(external.Cookie.HttpOnly);
        Assert.Equal(TimeSpan.FromMinutes(10), external.ExpireTimeSpan);
    }

    // ------------------------------------------------------------------------------------------ primo accesso

    [Fact]
    public async Task FirstSignIn_CreatesTheUser_WithoutEmailOrPassword_SignsIn_AndPublishesTheTwoEvents()
    {
        var athlete = TestStravaServer.NewAthlete("Mario", "Rossi");
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);

        var (userId, browser, flow) = await system.SignInAsync(returnUrl: "/attivita?x=1");

        Assert.Equal("/attivita?x=1", flow.Callback!.Header("Location"));
        Assert.True(browser.HasIdentitySession);

        // Utente senza email ne' password, con il nome preso da Strava; user_name = id in formato "D" (DEC-013).
        var row = await system.Accounts.UserAsync(userId);
        Assert.Equal(userId.ToString("D"), row.UserName);
        Assert.Null(row.Email);
        Assert.Null(row.NormalizedEmail);
        Assert.Null(row.PasswordHash);
        Assert.Equal("Mario Rossi", row.DisplayName);
        Assert.True(row.LockoutEnabled);

        var me = (await browser.GetAsync("/account/me")).Json();
        Assert.Equal("Mario Rossi", me.GetProperty("displayName").GetString());
        Assert.Equal(JsonValueKind.Null, me.GetProperty("email").ValueKind);
        Assert.False(me.GetProperty("hasPassword").GetBoolean());
        Assert.True(me.GetProperty("stravaLinked").GetBoolean());

        // Collegamento in user_logins (provider Strava, chiave = id atleta).
        Assert.Equal(userId, await StravaDb.UserOfAthleteAsync(system.AdminConnectionString, athlete.AthleteId));
        Assert.Equal(1, await StravaDb.CountLoginsOfUserAsync(system.AdminConnectionString, userId));

        // Eventi nella stessa transazione: UserRegistered(strava) e ConnectionLinked(strava), con i soli campi previsti.
        var outbox = await AccountsDb.OutboxOfUserAsync(system.AdminConnectionString, userId);
        Assert.Equal(2, outbox.Count);
        var registered = Assert.Single(outbox, e => e.Type == EventNames.UserRegistered);
        var linked = Assert.Single(outbox, e => e.Type == EventNames.ConnectionLinked);
        Assert.Equal(EventNames.UserRegisteredSubject, registered.Subject);
        Assert.Equal(EventNames.ConnectionLinkedSubject, linked.Subject);
        AssertEnvelope(registered.Payload, userId, "method", RegistrationMethods.Strava);
        AssertEnvelope(linked.Payload, userId, "provider", ConnectionProviders.Strava);

        // Nessun dato personale (nome, token, id atleta) negli eventi.
        foreach (var (_, _, payload) in outbox)
        {
            Assert.DoesNotContain("Mario", payload, StringComparison.Ordinal);
            Assert.DoesNotContain(athlete.AccessToken, payload, StringComparison.Ordinal);
            Assert.DoesNotContain(athlete.RefreshToken, payload, StringComparison.Ordinal);
            Assert.DoesNotContain(athlete.AthleteId.ToString(), payload, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("   ", "  \t ")]
    public async Task FirstSignIn_WithAnEmptyName_UsesTheFallbackName(string? first, string? last)
    {
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: TestStravaServer.NewAthlete(first, last));

        var (userId, _, _) = await system.SignInAsync();

        Assert.Equal("Atleta Strava", (await system.Accounts.UserAsync(userId)).DisplayName);
    }

    [Theory]
    [InlineData("Mario", null, "Mario")]
    [InlineData(null, "Rossi", "Rossi")]
    [InlineData("  Mario ", " Rossi  ", "Mario Rossi")]
    public async Task FirstSignIn_BuildsTheNameFromFirstAndLastName_Trimmed(string? first, string? last, string expected)
    {
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: TestStravaServer.NewAthlete(first, last));

        var (userId, _, _) = await system.SignInAsync();

        Assert.Equal(expected, (await system.Accounts.UserAsync(userId)).DisplayName);
    }

    [Fact]
    public async Task FirstSignIn_CutsALongNameTo60Characters_WithoutATrailingSpace()
    {
        var first = new string('a', 59);   // "aaaa... bbbb": il taglio a 60 cadrebbe subito dopo lo spazio
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: TestStravaServer.NewAthlete(first, new string('b', 40)));

        var (userId, _, _) = await system.SignInAsync();

        var name = (await system.Accounts.UserAsync(userId)).DisplayName;
        Assert.Equal(first, name);   // 59 'a' + spazio + 'b' = 61: tagliato a 60 e ripulito
        Assert.True(name.Length <= AppUser.DisplayNameMaxLength);
    }

    [Fact]
    public async Task FirstSignIn_WithAControlCharacterInTheName_StoresACleanName()
    {
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: TestStravaServer.NewAthlete("Ma\u0001rio\n", "Ro\u0007ssi"));

        var (userId, _, _) = await system.SignInAsync();

        var name = (await system.Accounts.UserAsync(userId)).DisplayName;
        Assert.DoesNotContain(name, char.IsControl);
        Assert.NotEmpty(name);
    }

    // ------------------------------------------------------------------------------------------ accessi successivi

    [Fact]
    public async Task SecondSignIn_IsTheSameUser_NoDuplicate_NoSecondUserRegistered_AndTheTokensAreUpdated()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (first, _, _) = await system.SignInAsync();
        var before = await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, first);

        var renewed = athlete with
        {
            AccessToken = "acc-nuovo-" + Guid.NewGuid().ToString("N"),
            RefreshToken = "ref-nuovo-" + Guid.NewGuid().ToString("N"),
            ExpiresAt = athlete.ExpiresAt + 3600,
            FirstName = "Altro",   // il nome cambiato su Strava non riscrive il profilo
        };
        var (second, browser, _) = await system.SignInAsync(renewed);

        Assert.Equal(first, second);
        Assert.Equal(1, await StravaDb.CountLoginsOfAthleteAsync(system.AdminConnectionString, athlete.AthleteId));
        Assert.Equal(1, await StravaDb.CountConnectionsOfAthleteAsync(system.AdminConnectionString, athlete.AthleteId));
        Assert.Equal("Mario Rossi", (await system.Accounts.UserAsync(first)).DisplayName);

        var outbox = await AccountsDb.OutboxOfUserAsync(system.AdminConnectionString, first);
        Assert.Single(outbox, e => e.Type == EventNames.UserRegistered);
        Assert.Single(outbox, e => e.Type == EventNames.ConnectionLinked);   // nessun secondo evento
        Assert.True(browser.HasIdentitySession);

        // I token cifrati sono quelli nuovi; la data di collegamento resta quella del primo accesso.
        var after = await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, first);
        var protector = system.Accounts.Host.Services.GetRequiredService<TokenProtector>();
        Assert.Equal(renewed.AccessToken, protector.Unprotect(after!.AccessTokenEnc, after.KeyId, $"strava:{first:D}:access"));
        Assert.Equal(renewed.RefreshToken, protector.Unprotect(after.RefreshTokenEnc, after.KeyId, $"strava:{first:D}:refresh"));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(renewed.ExpiresAt), after.ExpiresAt);
        Assert.Equal(before!.LinkedAt, after.LinkedAt);
    }

    // ------------------------------------------------------------------------------------------ token cifrati

    [Fact]
    public async Task TheStoredTokens_AreEncrypted_AndDecryptToTheExpectedValuesWithTheCurrentKeyId()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);

        var (userId, _, _) = await system.SignInAsync();

        var row = await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, userId);
        Assert.NotNull(row);
        Assert.Equal(athlete.AthleteId, row.AthleteId);

        // Nessun token in chiaro nei byte, ne' in nessun'altra colonna del servizio.
        foreach (var token in new[] { athlete.AccessToken, athlete.RefreshToken })
        {
            var bytes = Encoding.UTF8.GetBytes(token);
            Assert.False(row.AccessTokenEnc.AsSpan().IndexOf(bytes) >= 0, "access_token_enc contiene un token in chiaro");
            Assert.False(row.RefreshTokenEnc.AsSpan().IndexOf(bytes) >= 0, "refresh_token_enc contiene un token in chiaro");
            Assert.Equal(0, await StravaDb.RowsContainingAsync(system.AdminConnectionString, token));
        }

        // Si decifrano al valore atteso con la chiave in uso e il contesto dell'utente e della colonna.
        Assert.Equal(TestKeys.DefaultKeyId, row.KeyId);
        var protector = system.Accounts.Host.Services.GetRequiredService<TokenProtector>();
        Assert.Equal(athlete.AccessToken, protector.Unprotect(row.AccessTokenEnc, row.KeyId, $"strava:{userId:D}:access"));
        Assert.Equal(athlete.RefreshToken, protector.Unprotect(row.RefreshTokenEnc, row.KeyId, $"strava:{userId:D}:refresh"));
        Assert.Throws<TokenProtectionException>(() => protector.Unprotect(row.AccessTokenEnc, row.KeyId, $"strava:{userId:D}:refresh"));

        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(athlete.ExpiresAt), row.ExpiresAt);
        Assert.Equal("read,activity:read_all", row.Scope);
    }

    [Fact]
    public async Task WhenStravaDoesNotReturnTheScope_TheRequestedScopeIsStored_NeverAPartialRow()
    {
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: TestStravaServer.NewAthlete(scope: null));

        var (userId, _, _) = await system.SignInAsync();

        var row = await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, userId);
        Assert.Equal("read,activity:read_all", row!.Scope);
        Assert.NotEmpty(row.KeyId);
    }

    // ------------------------------------------------------------------------------------------ rifiuti e provider non disponibile

    [Theory]
    [InlineData(StravaAuthorizeBehavior.Deny, StravaTokenBehavior.Normal, "strava-denied")]
    [InlineData(StravaAuthorizeBehavior.WrongState, StravaTokenBehavior.Normal, "strava-denied")]
    [InlineData(StravaAuthorizeBehavior.MissingState, StravaTokenBehavior.Normal, "strava-denied")]
    [InlineData(StravaAuthorizeBehavior.Approve, StravaTokenBehavior.TooManyRequests, "strava-unavailable")]
    [InlineData(StravaAuthorizeBehavior.Approve, StravaTokenBehavior.ServerError, "strava-unavailable")]
    [InlineData(StravaAuthorizeBehavior.Approve, StravaTokenBehavior.AbortConnection, "strava-unavailable")]
    [InlineData(StravaAuthorizeBehavior.Approve, StravaTokenBehavior.InvalidBody, "strava-unavailable")]
    [InlineData(StravaAuthorizeBehavior.Approve, StravaTokenBehavior.MissingAthlete, "strava-unavailable")]
    public async Task AFailedFlow_CreatesNothing_NoSession_AndRedirectsToALocalErrorPage(
        StravaAuthorizeBehavior authorize, StravaTokenBehavior token, string error)
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        system.Strava.AuthorizeBehavior = authorize;
        system.Strava.TokenBehavior = token;
        var browser = system.NewBrowser();

        var flow = await system.RunAsync(browser, "/external/strava/start?returnUrl=%2Fhome");

        Assert.Equal(302, flow.Callback?.Code);
        Assert.Equal("/accedi?error=" + error, flow.Callback!.Header("Location"));
        Assert.False(browser.HasIdentitySession);
        Assert.Null(browser.CookieValue("metrica.external"));
        Assert.DoesNotContain(flow.Callback.SetCookies, c => c.StartsWith(AccountClient.CookieName + "=", StringComparison.Ordinal)
            && !c.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, await StravaDb.CountLoginsOfAthleteAsync(system.AdminConnectionString, athlete.AthleteId));
        Assert.Equal(0, await StravaDb.CountConnectionsOfAthleteAsync(system.AdminConnectionString, athlete.AthleteId));
        Assert.Equal(401, (await browser.GetAsync("/account/me")).Code);
    }

    [Theory]
    [InlineData("/external/strava/callback")]
    [InlineData("/external/strava/callback?code=abc")]
    [InlineData("/external/strava/callback?code=abc&state=garbage")]
    [InlineData("/external/strava/callback?state=garbage&error=access_denied")]
    [InlineData("/external/strava/callback?error=server_error&error_description=x")]
    public async Task ACallbackWithoutAValidStateAndCorrelationCookie_CreatesNothing(string path)
    {
        await using var system = await StravaSystem.StartAsync(db, nats);
        var browser = system.NewBrowser();

        var reply = await browser.GetAsync(path);

        Assert.Equal(302, reply.Code);
        Assert.Equal("/accedi?error=strava-denied", reply.Header("Location"));
        Assert.False(browser.HasIdentitySession);
        Assert.Empty(system.Strava.TokenRequests);   // nessuno scambio del codice senza uno state valido
    }

    [Fact]
    public async Task ReplayingTheCallback_AfterASuccess_CreatesNothingMoreAndDoesNotExchangeTheCodeAgain()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var browser = system.NewBrowser();
        var (flow, callbackPath) = await system.PrepareAsync(browser, "/external/strava/start");
        Assert.Equal(302, (await browser.GetAsync(callbackPath!)).Code);
        var requests = system.Strava.TokenRequests.Count;

        var replay = await browser.GetAsync(callbackPath!);   // lo stesso indirizzo, senza piu' il cookie di correlazione

        Assert.Equal(302, replay.Code);
        Assert.Equal("/accedi?error=strava-denied", replay.Header("Location"));
        Assert.Equal(requests, system.Strava.TokenRequests.Count);
        Assert.Equal(1, await StravaDb.CountLoginsOfAthleteAsync(system.AdminConnectionString, athlete.AthleteId));
        Assert.NotNull(flow.Authorize);
    }

    [Fact]
    public async Task ASuccessfulSignIn_AfterAFailedOne_Works()
    {
        await using var system = await StravaSystem.StartAsync(db, nats);
        system.Strava.TokenBehavior = StravaTokenBehavior.ServerError;
        var failed = await system.RunAsync(system.NewBrowser(), "/external/strava/start");
        Assert.Equal("/accedi?error=strava-unavailable", failed.Callback!.Header("Location"));

        system.Strava.TokenBehavior = StravaTokenBehavior.Normal;
        var (userId, _, _) = await system.SignInAsync();

        Assert.NotEqual(Guid.Empty, userId);
    }

    [Fact]
    public async Task AnExistingUserThatIsLockedOut_DoesNotGetASession_AndNothingChanges()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (userId, _, _) = await system.SignInAsync();
        var before = await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, userId);
        await AccountsDb.ExecuteAsync(
            system.AdminConnectionString,
            "UPDATE identity.users SET lockout_end = now() + interval '1 hour' WHERE id = @id",
            ("id", userId));

        system.Strava.NextAthlete = athlete with { AccessToken = "acc-bloccato-" + Guid.NewGuid().ToString("N") };
        var browser = system.NewBrowser();
        var flow = await system.RunAsync(browser, "/external/strava/start");

        Assert.Equal("/accedi?error=strava-denied", flow.Callback!.Header("Location"));
        Assert.False(browser.HasIdentitySession);
        var after = await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, userId);
        Assert.Equal(before!.AccessTokenEnc, after!.AccessTokenEnc);
    }

    // ------------------------------------------------------------------------------------------ returnUrl

    public static TheoryData<string> InvalidReturnUrls =>
    [
        "https://evil.example/",
        "http://evil.example",
        "//evil.example",
        "///evil.example",
        "/\\evil.example",
        "\\\\evil.example",
        "evil.example",
        "javascript:alert(1)",
        "/ok\r\nSet-Cookie: x=1",
        "/a\tb",
        "/a\u0001b",
        "/a\u007fb",
        "/a\u0085b",
        "/a\nb",
        " /spazio-iniziale",
        new string('a', 3000).Insert(0, "/"),
    ];

    [Theory]
    [MemberData(nameof(InvalidReturnUrls))]
    public async Task Start_WithAnInvalidReturnUrl_IsRejected_BeforeAnyRedirectOrCookie(string returnUrl)
    {
        await using var system = await StravaSystem.StartAsync(db, nats);
        var browser = system.NewBrowser();

        var reply = await browser.GetAsync("/external/strava/start?returnUrl=" + Uri.EscapeDataString(returnUrl));

        Assert.Equal(400, reply.Code);
        Assert.Equal("urn:metrica:problem:invalid-return-url", reply.ProblemType);
        Assert.Null(reply.Header("Location"));
        Assert.Empty(reply.SetCookies);
        Assert.Empty(system.Strava.AuthorizeRequests);
    }

    [Fact]
    public async Task Start_WithAnEncodedControlCharacterInTheReturnUrl_IsRejected()
    {
        await using var system = await StravaSystem.StartAsync(db, nats);

        var reply = await system.NewBrowser().GetAsync("/external/strava/start?returnUrl=/x%0d%0aSet-Cookie:%20a=b");

        Assert.Equal(400, reply.Code);
        Assert.Equal("urn:metrica:problem:invalid-return-url", reply.ProblemType);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/home")]
    [InlineData("/attivita/12?tab=mappa#top")]
    [InlineData("/a/b%20c")]
    public async Task Start_WithALocalPath_RedirectsThereAfterTheSignIn(string returnUrl)
    {
        await using var system = await StravaSystem.StartAsync(db, nats);

        var (_, _, flow) = await system.SignInAsync(returnUrl: returnUrl);

        Assert.Equal(returnUrl, flow.Callback!.Header("Location"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("?returnUrl=")]
    public async Task Start_WithoutAReturnUrl_RedirectsToTheRoot(string query)
    {
        await using var system = await StravaSystem.StartAsync(db, nats);
        var browser = system.NewBrowser();

        var flow = await system.RunAsync(browser, "/external/strava/start" + query);

        Assert.Equal("/", flow.Callback!.Header("Location"));
    }

    // ------------------------------------------------------------------------------------------ concorrenza

    [Fact]
    public async Task TwoConcurrentCallbacksOfTheSameNewAthlete_CreateASingleUser()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        system.Strava.TokenDelay = TimeSpan.FromMilliseconds(400);   // gli scambi del codice si sovrappongono
        var one = system.NewBrowser();
        var two = system.NewBrowser();
        var (_, pathOne) = await system.PrepareAsync(one, "/external/strava/start?returnUrl=%2Fa");
        var (_, pathTwo) = await system.PrepareAsync(two, "/external/strava/start?returnUrl=%2Fb");

        var replies = await Task.WhenAll(one.GetAsync(pathOne!), two.GetAsync(pathTwo!));

        Assert.All(replies, r => Assert.Equal(302, r.Code));
        Assert.Equal(["/a", "/b"], replies.Select(r => r.Header("Location")!).Order(StringComparer.Ordinal));
        var userId = await StravaDb.UserOfAthleteAsync(system.AdminConnectionString, athlete.AthleteId);
        Assert.NotNull(userId);
        Assert.Equal(1, await StravaDb.CountLoginsOfAthleteAsync(system.AdminConnectionString, athlete.AthleteId));
        Assert.Equal(1, await StravaDb.CountConnectionsOfAthleteAsync(system.AdminConnectionString, athlete.AthleteId));

        // Due sessioni dello stesso utente; un solo UserRegistered e un solo ConnectionLinked.
        foreach (var browser in new[] { one, two })
        {
            Assert.Equal(userId, (await browser.GetAsync("/account/me")).Json().GetProperty("id").GetGuid());
        }

        var outbox = await AccountsDb.OutboxOfUserAsync(system.AdminConnectionString, userId!.Value);
        Assert.Single(outbox, e => e.Type == EventNames.UserRegistered);
        Assert.Single(outbox, e => e.Type == EventNames.ConnectionLinked);
        Assert.DoesNotContain(system.Logs.Entries, e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Error);
    }

    // ------------------------------------------------------------------------------------------ cookie

    [Fact]
    public async Task Cookies_OfTheWholeFlow_AreLax_HttpOnly_AndNeverSameSiteNone()
    {
        await using var system = await StravaSystem.StartAsync(db, nats);
        var browser = system.NewBrowser();

        var flow = await system.RunAsync(browser, "/external/strava/start");

        var correlation = flow.Start.SetCookies.Select(SetCookie.Parse).ToList();
        Assert.NotEmpty(correlation);   // il cookie di correlazione parte dallo start
        Assert.All(correlation, cookie =>
        {
            Assert.Equal("lax", cookie.Get("samesite")?.ToLowerInvariant());
            Assert.True(cookie.Has("httponly"));
            Assert.False(cookie.Has("secure"));   // richiesta http: SecurePolicy SameAsRequest
            // Contratto con il gateway e con il browser (trovato da T11): il nome inizia come CredentialBoundary si aspetta e il
            // percorso e' quello PUBBLICO del callback (prefisso di Auth:Issuer compreso), altrimenti il browser non lo rimanda.
            Assert.StartsWith(".AspNetCore.Correlation.Strava.", cookie.Name, StringComparison.Ordinal);
            Assert.Equal("/api/identity/external/strava/callback", cookie.Get("path"));
        });
        Assert.DoesNotContain(
            browser.AllSetCookies,
            cookie => cookie.Contains("samesite=none", StringComparison.OrdinalIgnoreCase));
        foreach (var cookie in browser.AllSetCookies.Select(SetCookie.Parse))
        {
            Assert.Equal("lax", cookie.Get("samesite")?.ToLowerInvariant());
        }
    }

    [Fact]
    public async Task TheCorrelationCookie_IsSecure_WhenTheRequestIsHttpsThroughATrustedProxy()
    {
        await using var system = await StravaSystem.StartAsync(db, nats);

        var start = await system.NewBrowser().GetAsync("/external/strava/start", ("X-Forwarded-Proto", "https"));

        Assert.Equal(302, start.Code);
        var cookie = SetCookie.Parse(Assert.Single(start.SetCookies));
        Assert.True(cookie.Has("secure"));
        Assert.Equal("lax", cookie.Get("samesite")?.ToLowerInvariant());
    }

    // ------------------------------------------------------------------------------------------ comuni

    private static void AssertEnvelope(string payload, Guid userId, string dataField, string expected)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        Assert.Equal(
            ["correlationId", "data", "id", "occurredAt", "type", "userId", "version"],
            root.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(userId, root.GetProperty("userId").GetGuid());
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.NotEqual(Guid.Empty, root.GetProperty("correlationId").GetGuid());
        var data = root.GetProperty("data");
        Assert.Equal([dataField], data.EnumerateObject().Select(p => p.Name));
        Assert.Equal(expected, data.GetProperty(dataField).GetString());
    }
}
