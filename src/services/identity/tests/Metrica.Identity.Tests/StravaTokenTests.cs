using Microsoft.Extensions.DependencyInjection;
using Metrica.Contracts;
using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// Custodia e rinnovo dei token Strava (T02; REQ-001, REQ-002; AC-007; DEC-002, DEC-007): rinnovo atomico con rotazione del
/// refresh token, un solo rinnovo per richieste concorrenti, rifiuto definitivo che segna «da ricollegare», errori temporanei che
/// non cambiano nulla, ricollegamento che riporta <c>active</c> e pubblica <c>ConnectionLinked</c> (una sola volta, per entrambi i
/// percorsi) e privacy dei log. Il finto Strava e' <see cref="TestStravaServer"/>: i test contano le sue richieste di rinnovo.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "StravaTokens")]
public sealed class StravaTokenTests(TimescaleFixture db, NatsFixture nats)
{
    // ------------------------------------------------------------------------------------------ token ancora valido

    [Fact]
    public async Task ATokenThatDoesNotExpireWithinTheMargin_IsReturnedAsIs_WithoutCallingStrava()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (userId, _, _) = await system.SignInAsync();
        await SetExpiryAsync(system, userId, TimeSpan.FromMinutes(10));   // il margine predefinito e' 5 minuti

        var result = await GetAsync(system, userId);

        var success = Assert.IsType<StravaTokenResult.Success>(result);
        Assert.Equal(athlete.AccessToken, success.AccessToken);
        Assert.Equal(athlete.AthleteId, success.AthleteId);
        Assert.Equal("read,activity:read_all", success.Scope);
        Assert.Equal(0, system.Strava.RefreshRequestCount);
    }

    [Fact]
    public async Task TheMargin_IsConfigurable_AndAnEarlierExpiryIsRefreshed()
    {
        await using var system = await StravaSystem.StartAsync(
            db, nats, settings: new Dictionary<string, string?> { ["Strava:TokenRefreshMarginSeconds"] = "3600" });
        var (userId, _, _) = await system.SignInAsync();
        await SetExpiryAsync(system, userId, TimeSpan.FromMinutes(30));   // dentro l'ora di margine

        var result = await GetAsync(system, userId);

        Assert.IsType<StravaTokenResult.Success>(result);
        Assert.Equal(1, system.Strava.RefreshRequestCount);
    }

    [Fact]
    public async Task AnAlreadyExpiredToken_IsRefreshed()
    {
        await using var system = await StravaSystem.StartAsync(db, nats);
        var (userId, _, _) = await system.SignInAsync();
        await SetExpiryAsync(system, userId, TimeSpan.FromHours(-2));

        var result = await GetAsync(system, userId);

        Assert.Equal(system.Strava.RefreshGrants.Single().AccessToken, Assert.IsType<StravaTokenResult.Success>(result).AccessToken);
    }

    // ------------------------------------------------------------------------------------------ rinnovo

    [Fact]
    public async Task ARefresh_StoresBothTokensEncrypted_Atomically_AndTheRefreshTokenRotates()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (userId, _, _) = await system.SignInAsync();
        await SetExpiryAsync(system, userId, TimeSpan.FromSeconds(60));
        var before = (await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, userId))!;

        var result = await GetAsync(system, userId);

        // Strava ha ricevuto il refresh token vecchio e le credenziali dell'applicazione, nel corpo del POST.
        var request = Assert.Single(system.Strava.RefreshRequests);
        Assert.Equal("refresh_token", request.Form["grant_type"]);
        Assert.Equal(athlete.RefreshToken, request.Form["refresh_token"]);
        Assert.Equal(StravaSystem.ClientId, request.Form["client_id"]);
        Assert.Equal(StravaSystem.ClientSecret, request.Form["client_secret"]);
        var grant = Assert.Single(system.Strava.RefreshGrants);
        Assert.NotEqual(athlete.RefreshToken, grant.RefreshToken);   // Strava ruota il refresh token
        Assert.NotEqual(athlete.AccessToken, grant.AccessToken);

        var success = Assert.IsType<StravaTokenResult.Success>(result);
        Assert.Equal(grant.AccessToken, success.AccessToken);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(grant.ExpiresAt), success.ExpiresAt);

        // Nel database: entrambi i token sono cambiati, sono cifrati e decifrano nel contesto giusto; scadenza aggiornata.
        var after = (await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, userId))!;
        Assert.NotEqual(before.AccessTokenEnc, after.AccessTokenEnc);
        Assert.NotEqual(before.RefreshTokenEnc, after.RefreshTokenEnc);
        var protector = system.Accounts.Host.Services.GetRequiredService<TokenProtector>();
        Assert.Equal(grant.AccessToken, protector.Unprotect(after.AccessTokenEnc, after.KeyId, $"strava:{userId:D}:access"));
        Assert.Equal(grant.RefreshToken, protector.Unprotect(after.RefreshTokenEnc, after.KeyId, $"strava:{userId:D}:refresh"));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(grant.ExpiresAt), after.ExpiresAt);
        Assert.Equal(before.Scope, after.Scope);   // Strava non l'ha restituito: invariato
        Assert.Equal(before.AthleteId, after.AthleteId);
        Assert.Equal(before.LinkedAt, after.LinkedAt);
        foreach (var plain in new[] { grant.AccessToken, grant.RefreshToken, athlete.AccessToken, athlete.RefreshToken })
        {
            Assert.Equal(0, await StravaDb.RowsContainingAsync(system.AdminConnectionString, plain));
        }

        // Il nuovo token vale: nessun secondo rinnovo e lo stesso valore.
        var again = Assert.IsType<StravaTokenResult.Success>(await GetAsync(system, userId));
        Assert.Equal(grant.AccessToken, again.AccessToken);
        Assert.Equal(1, system.Strava.RefreshRequestCount);

        // Un rinnovo non e' un collegamento: nessun evento in piu' e lo stato resta attivo.
        Assert.Single(await AccountsDb.OutboxOfUserAsync(system.AdminConnectionString, userId), e => e.Type == EventNames.ConnectionLinked);
        Assert.Equal("active", await StatusAsync(system, userId));
    }

    [Fact]
    public async Task ARefresh_ThatReturnsAScope_StoresIt()
    {
        await using var system = await StravaSystem.StartAsync(db, nats);
        var (userId, _, _) = await system.SignInAsync();
        await SetExpiryAsync(system, userId, TimeSpan.FromSeconds(10));
        system.Strava.RefreshScope = "read,activity:read_all,profile:read_all";

        var result = await GetAsync(system, userId);

        Assert.Equal("read,activity:read_all,profile:read_all", Assert.IsType<StravaTokenResult.Success>(result).Scope);
        Assert.Equal("read,activity:read_all,profile:read_all", (await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, userId))!.Scope);
    }

    [Fact]
    public async Task ConcurrentCalls_ProduceASingleRefreshAtStrava_AndAllGetTheNewToken()
    {
        await using var system = await StravaSystem.StartAsync(db, nats);
        var (userId, _, _) = await system.SignInAsync();
        await SetExpiryAsync(system, userId, TimeSpan.FromSeconds(30));
        system.Strava.RefreshDelay = TimeSpan.FromMilliseconds(600);   // le chiamate si sovrappongono davvero

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => GetAsync(system, userId))));

        Assert.Equal(1, system.Strava.RefreshRequestCount);
        var grant = Assert.Single(system.Strava.RefreshGrants);
        Assert.All(results, r => Assert.Equal(grant.AccessToken, Assert.IsType<StravaTokenResult.Success>(r).AccessToken));
    }

    // ------------------------------------------------------------------------------------------ rifiuto definitivo

    [Theory]
    [InlineData(StravaRefreshBehavior.BadRequest)]
    [InlineData(StravaRefreshBehavior.Unauthorized)]
    public async Task ADefinitiveRefusal_MarksReauthRequired_AndNoFurtherAttemptIsMade(StravaRefreshBehavior refusal)
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (userId, browser, _) = await system.SignInAsync();
        await SetExpiryAsync(system, userId, TimeSpan.FromSeconds(30));
        var before = (await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, userId))!;
        system.Strava.RefreshBehavior = refusal;

        var first = await GetAsync(system, userId);

        Assert.IsType<StravaTokenResult.ReauthRequired>(first);
        Assert.Equal("reauth_required", await StatusAsync(system, userId));
        var after = (await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, userId))!;
        Assert.Equal(before.AccessTokenEnc, after.AccessTokenEnc);
        Assert.Equal(before.RefreshTokenEnc, after.RefreshTokenEnc);

        // Anche se Strava tornasse a rispondere bene, e anche con un token ancora valido, non si ritenta finche' non si ricollega.
        system.Strava.RefreshBehavior = StravaRefreshBehavior.Normal;
        Assert.IsType<StravaTokenResult.ReauthRequired>(await GetAsync(system, userId));
        await SetExpiryAsync(system, userId, TimeSpan.FromHours(5));
        Assert.IsType<StravaTokenResult.ReauthRequired>(await GetAsync(system, userId));
        Assert.Equal(1, system.Strava.RefreshRequestCount);

        // Il profilo lo mostra: collegamento presente, ma da rifare.
        var me = (await browser.GetAsync("/account/me")).Json();
        Assert.Equal("reauth_required", me.GetProperty("stravaStatus").GetString());
        Assert.True(me.GetProperty("stravaLinked").GetBoolean());
    }

    // ------------------------------------------------------------------------------------------ errori temporanei

    [Theory]
    [InlineData(StravaRefreshBehavior.TooManyRequests)]
    [InlineData(StravaRefreshBehavior.ServerError)]
    [InlineData(StravaRefreshBehavior.AbortConnection)]
    [InlineData(StravaRefreshBehavior.InvalidBody)]
    [InlineData(StravaRefreshBehavior.MissingRefreshToken)]
    [InlineData(StravaRefreshBehavior.OversizedBody)]
    public async Task ATemporaryFailure_ChangesNothing_AndTheNextCallCanStillRefresh(StravaRefreshBehavior failure)
    {
        await using var system = await StravaSystem.StartAsync(db, nats);
        var (userId, browser, _) = await system.SignInAsync();
        await SetExpiryAsync(system, userId, TimeSpan.FromSeconds(30));
        var before = (await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, userId))!;
        system.Strava.RefreshBehavior = failure;

        var result = await GetAsync(system, userId);

        Assert.IsType<StravaTokenResult.TemporarilyUnavailable>(result);
        Assert.Equal(1, system.Strava.RefreshRequestCount);
        Assert.Equal("active", await StatusAsync(system, userId));
        var after = (await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, userId))!;
        Assert.Equal(before.AccessTokenEnc, after.AccessTokenEnc);
        Assert.Equal(before.RefreshTokenEnc, after.RefreshTokenEnc);
        Assert.Equal(before.ExpiresAt, after.ExpiresAt);
        Assert.Equal("active", (await browser.GetAsync("/account/me")).Json().GetProperty("stravaStatus").GetString());

        // Lo stato non e' cambiato, quindi si riprova: e quando Strava risponde, il vecchio refresh token e' ancora buono.
        system.Strava.RefreshBehavior = StravaRefreshBehavior.Normal;
        var retry = await GetAsync(system, userId);
        Assert.Equal(system.Strava.RefreshGrants.Single().AccessToken, Assert.IsType<StravaTokenResult.Success>(retry).AccessToken);
        Assert.Equal(2, system.Strava.RefreshRequestCount);
    }

    [Fact]
    public async Task WithoutTheStravaApplicationConfigured_ARefreshIsTemporarilyUnavailable_AndNothingIsSent()
    {
        await using var system = await StravaSystem.StartAsync(db, nats);
        var (userId, _, _) = await system.SignInAsync();
        await SetExpiryAsync(system, userId, TimeSpan.FromSeconds(30));
        await using var unconfigured = AccountsHarness.Start(
            db,
            nats,
            new Dictionary<string, string?> { ["Strava:TokenEndpoint"] = system.Strava.TokenEndpoint });

        using var scope = unconfigured.Host.Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<StravaTokenService>().GetValidAccessTokenAsync(userId, CancellationToken.None);

        Assert.IsType<StravaTokenResult.TemporarilyUnavailable>(result);
        Assert.Equal(0, system.Strava.RefreshRequestCount);
        Assert.Equal("active", await StatusAsync(system, userId));
    }

    // ------------------------------------------------------------------------------------------ nessun collegamento

    [Fact]
    public async Task AUserWithoutStrava_IsNotLinked_AndAnUnknownUserToo_WithoutCallingStrava()
    {
        await using var system = await StravaSystem.StartAsync(db, nats);
        var (account, browser) = await system.RegisterWithBrowserAsync();

        Assert.IsType<StravaTokenResult.NotLinked>(await GetAsync(system, account.Id));
        Assert.IsType<StravaTokenResult.NotLinked>(await GetAsync(system, Guid.NewGuid()));

        Assert.Equal(0, system.Strava.RefreshRequestCount);
        Assert.Equal("none", (await browser.GetAsync("/account/me")).Json().GetProperty("stravaStatus").GetString());
    }

    // ------------------------------------------------------------------------------------------ ricollegamento

    [Fact]
    public async Task Relinking_AfterReauthRequired_FromTheLinkPath_RestoresActive_AndPublishesConnectionLinkedOnce()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (account, browser) = await system.RegisterWithBrowserAsync();
        Assert.Equal(302, (await system.RunAsync(browser, "/external/strava/link")).Callback?.Code);
        Assert.Equal(1, await LinkedEventsAsync(system, account.Id));
        await BreakAsync(system, account.Id);

        // Il collegamento torna a funzionare con token nuovi: stato attivo ed UN nuovo ConnectionLinked.
        var fresh = athlete with { AccessToken = "acc-nuovo-" + Guid.NewGuid().ToString("N"), RefreshToken = "ref-nuovo-" + Guid.NewGuid().ToString("N") };
        system.Strava.NextAthlete = fresh;
        Assert.Equal(302, (await system.RunAsync(browser, "/external/strava/link")).Callback?.Code);

        Assert.Equal("active", await StatusAsync(system, account.Id));
        Assert.Equal(2, await LinkedEventsAsync(system, account.Id));
        Assert.Equal("active", (await browser.GetAsync("/account/me")).Json().GetProperty("stravaStatus").GetString());
        var success = Assert.IsType<StravaTokenResult.Success>(await GetAsync(system, account.Id));
        Assert.Equal(fresh.AccessToken, success.AccessToken);

        // Ricollegare ancora, a collegamento attivo, aggiorna i token e basta: nessun evento in piu'.
        Assert.Equal(302, (await system.RunAsync(browser, "/external/strava/link")).Callback?.Code);
        Assert.Equal(2, await LinkedEventsAsync(system, account.Id));
        AssertLinkedPayloads(await StravaDb.EventsAsync(system.AdminConnectionString, account.Id, EventNames.ConnectionLinked));
    }

    [Fact]
    public async Task Relinking_AfterReauthRequired_FromSignIn_RestoresActive_AndPublishesConnectionLinkedOnce()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (userId, _, _) = await system.SignInAsync();
        Assert.Equal(1, await LinkedEventsAsync(system, userId));
        await BreakAsync(system, userId);

        var fresh = athlete with { AccessToken = "acc-nuovo-" + Guid.NewGuid().ToString("N"), RefreshToken = "ref-nuovo-" + Guid.NewGuid().ToString("N") };
        system.Strava.NextAthlete = fresh;
        var flow = await system.RunAsync(system.NewBrowser(), "/external/strava/start");

        Assert.Equal(302, flow.Callback?.Code);
        Assert.Equal("active", await StatusAsync(system, userId));
        Assert.Equal(2, await LinkedEventsAsync(system, userId));
        Assert.Equal(fresh.AccessToken, Assert.IsType<StravaTokenResult.Success>(await GetAsync(system, userId)).AccessToken);

        // Un accesso successivo con il collegamento attivo non pubblica nulla.
        Assert.Equal(302, (await system.RunAsync(system.NewBrowser(), "/external/strava/start")).Callback?.Code);
        Assert.Equal(2, await LinkedEventsAsync(system, userId));
        AssertLinkedPayloads(await StravaDb.EventsAsync(system.AdminConnectionString, userId, EventNames.ConnectionLinked));
    }

    [Fact]
    public async Task SignIn_OfAnAthleteWhoseConnectionRowIsMissing_RecreatesTheRow_AndPublishesConnectionLinked()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (userId, _, _) = await system.SignInAsync();
        Assert.Equal(1, await LinkedEventsAsync(system, userId));
        // Il login esiste ma la riga dei token manca (stato anomalo, quasi irraggiungibile): la sincronizzazione deve ripartire.
        await AccountsDb.ExecuteAsync(
            system.AdminConnectionString, "DELETE FROM identity.strava_connections WHERE user_id = @id", ("id", userId));

        var flow = await system.RunAsync(system.NewBrowser(), "/external/strava/start");

        Assert.Equal(302, flow.Callback?.Code);
        Assert.Equal("active", await StatusAsync(system, userId));
        Assert.Equal(2, await LinkedEventsAsync(system, userId));
        Assert.IsType<StravaTokenResult.Success>(await GetAsync(system, userId));
    }

    [Fact]
    public async Task TwoConcurrentRelinks_OfABrokenConnection_PublishConnectionLinkedOnce()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (userId, _, _) = await system.SignInAsync();
        await BreakAsync(system, userId);
        var first = system.NewBrowser();
        var second = system.NewBrowser();
        var (_, firstCallback) = await system.PrepareAsync(first, "/external/strava/start");
        var (_, secondCallback) = await system.PrepareAsync(second, "/external/strava/start");

        var replies = await Task.WhenAll(first.GetAsync(firstCallback!), second.GetAsync(secondCallback!));

        Assert.All(replies, r => Assert.Equal(302, r.Code));
        Assert.Equal("active", await StatusAsync(system, userId));
        Assert.Equal(2, await LinkedEventsAsync(system, userId));   // quello di prima + uno solo del ricollegamento
    }

    [Fact]
    public async Task ARefresh_RunningWhileTheUserRelinks_DoesNotOverwriteTheFreshTokens()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (account, browser) = await system.RegisterWithBrowserAsync();
        Assert.Equal(302, (await system.RunAsync(browser, "/external/strava/link")).Callback?.Code);
        await SetExpiryAsync(system, account.Id, TimeSpan.FromSeconds(30));
        system.Strava.RefreshDelay = TimeSpan.FromMilliseconds(800);

        // Il rinnovo parte e resta in attesa di Strava; nel frattempo l'utente ricollega con token nuovi.
        var refreshing = Task.Run(() => GetAsync(system, account.Id));
        await Task.Delay(300);
        var fresh = athlete with { AccessToken = "acc-nuovo-" + Guid.NewGuid().ToString("N"), RefreshToken = "ref-nuovo-" + Guid.NewGuid().ToString("N") };
        system.Strava.NextAthlete = fresh;
        Assert.Equal(302, (await system.RunAsync(browser, "/external/strava/link")).Callback?.Code);
        await refreshing;

        // Il ricollegamento ha aspettato il rinnovo e viene DOPO: i token della riga sono quelli freschi.
        var row = (await StravaDb.ConnectionOfUserAsync(system.AdminConnectionString, account.Id))!;
        var protector = system.Accounts.Host.Services.GetRequiredService<TokenProtector>();
        Assert.Equal(fresh.AccessToken, protector.Unprotect(row.AccessTokenEnc, row.KeyId, $"strava:{account.Id:D}:access"));
        Assert.Equal(fresh.RefreshToken, protector.Unprotect(row.RefreshTokenEnc, row.KeyId, $"strava:{account.Id:D}:refresh"));
    }

    // ------------------------------------------------------------------------------------------ /account/me

    [Fact]
    public async Task Me_ReportsTheStravaStatus_NoneActiveAndReauthRequired_AndNothingElseAboutStrava()
    {
        await using var system = await StravaSystem.StartAsync(db, nats);
        var (account, browser) = await system.RegisterWithBrowserAsync();

        var none = await browser.GetAsync("/account/me");
        Assert.Equal(302, (await system.RunAsync(browser, "/external/strava/link")).Callback?.Code);
        var active = await browser.GetAsync("/account/me");
        await BreakAsync(system, account.Id);
        var broken = await browser.GetAsync("/account/me");

        Assert.Equal("none", none.Json().GetProperty("stravaStatus").GetString());
        Assert.False(none.Json().GetProperty("stravaLinked").GetBoolean());
        Assert.Equal("active", active.Json().GetProperty("stravaStatus").GetString());
        Assert.Equal("reauth_required", broken.Json().GetProperty("stravaStatus").GetString());
        Assert.True(broken.Json().GetProperty("stravaLinked").GetBoolean());
        foreach (var reply in new[] { none, active, broken })
        {
            Assert.Equal(
                ["displayName", "email", "hasPassword", "id", "stravaLinked", "stravaStatus"],
                reply.Json().EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        }
    }

    // ------------------------------------------------------------------------------------------ privacy

    [Fact]
    public async Task Refreshes_LeaveNoTokenSecretOrStravaAddressInTheLogs_NorInAnyRowOrEvent()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (userId, browser, _) = await system.SignInAsync();
        var seen = new List<string> { athlete.AccessToken, athlete.RefreshToken };

        // Rinnovo riuscito, poi un errore temporaneo per ogni tipo, poi un rifiuto definitivo.
        await SetExpiryAsync(system, userId, TimeSpan.FromSeconds(30));
        Assert.IsType<StravaTokenResult.Success>(await GetAsync(system, userId));
        seen.AddRange(system.Strava.RefreshGrants.SelectMany(g => new[] { g.AccessToken, g.RefreshToken }));
        foreach (var failure in new[]
        {
            StravaRefreshBehavior.TooManyRequests, StravaRefreshBehavior.ServerError, StravaRefreshBehavior.AbortConnection,
            StravaRefreshBehavior.InvalidBody, StravaRefreshBehavior.OversizedBody,
        })
        {
            await SetExpiryAsync(system, userId, TimeSpan.FromSeconds(30));
            system.Strava.RefreshBehavior = failure;
            Assert.IsType<StravaTokenResult.TemporarilyUnavailable>(await GetAsync(system, userId));
        }

        system.Strava.RefreshBehavior = StravaRefreshBehavior.BadRequest;
        Assert.IsType<StravaTokenResult.ReauthRequired>(await GetAsync(system, userId));
        var me = await browser.GetAsync("/account/me");

        Assert.NotEmpty(system.Logs.Entries);   // la cattura funziona: il controllo non e' vacuo
        var logs = system.Logs.AllText.ToList();
        foreach (var secret in seen.Append(StravaSystem.ClientSecret).Append(system.Strava.TokenEndpoint).Append(system.Strava.BaseAddress))
        {
            Assert.DoesNotContain(logs, line => line.Contains(secret, StringComparison.Ordinal));
            Assert.DoesNotContain(secret, me.Body, StringComparison.Ordinal);
            Assert.Equal(0, await StravaDb.RowsContainingAsync(system.AdminConnectionString, secret));
        }

        Assert.DoesNotContain(logs, line => line.Contains("client_secret", StringComparison.Ordinal) || line.Contains("refresh_token", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, line => line.Contains(athlete.AthleteId.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));
    }

    [Fact]
    public void TheResultOfASuccessfulCall_NeverPrintsTheToken()
    {
        var success = new StravaTokenResult.Success("acc-super-segreto", 42, "read", DateTimeOffset.UtcNow);

        Assert.DoesNotContain("acc-super-segreto", success.ToString(), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------------------------------ configurazione

    [Theory]
    [InlineData(0, true)]
    [InlineData(300, true)]
    [InlineData(3600, true)]
    [InlineData(-1, false)]
    [InlineData(3601, false)]
    public void TheRefreshMargin_IsValidatedWithRanges_AndTheErrorNamesTheKeyNotTheValue(int seconds, bool valid)
    {
        var errors = new StravaOptions { TokenRefreshMarginSeconds = seconds }.Validate(development: false);

        Assert.Equal(valid, errors.Count == 0);
        if (!valid)
        {
            var error = Assert.Single(errors);
            Assert.Contains("Strava:TokenRefreshMarginSeconds", error, StringComparison.Ordinal);
            Assert.DoesNotContain(seconds.ToString(System.Globalization.CultureInfo.InvariantCulture), error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheRefreshMargin_DefaultsToFiveMinutes()
    {
        Assert.Equal(300, new StravaOptions().TokenRefreshMarginSeconds);
    }

    [Fact]
    public void AnOutOfRangeMargin_MakesTheHostFailToStart_NamingTheKey()
    {
        using var host = IdentityHost.Development(
            db, nats, new Dictionary<string, string?> { ["Strava:TokenRefreshMarginSeconds"] = "99999" });

        var error = Record.Exception(() => host.Start());

        Assert.NotNull(error);
        Assert.Contains("Strava:TokenRefreshMarginSeconds", Flatten(error), StringComparison.Ordinal);
        Assert.DoesNotContain("99999", Flatten(error), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------------------------------ comuni

    private static async Task<StravaTokenResult> GetAsync(StravaSystem system, Guid userId)
    {
        using var scope = system.Accounts.Host.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<StravaTokenService>().GetValidAccessTokenAsync(userId, CancellationToken.None);
    }

    /// <summary>Sposta la scadenza dell'access token a <paramref name="fromNow"/> da adesso (ruolo amministratore).</summary>
    private static Task SetExpiryAsync(StravaSystem system, Guid userId, TimeSpan fromNow) =>
        AccountsDb.ExecuteAsync(
            system.AdminConnectionString,
            "UPDATE identity.strava_connections SET expires_at = @at WHERE user_id = @id",
            ("at", DateTimeOffset.UtcNow.Add(fromNow)),
            ("id", userId));

    private static async Task<string> StatusAsync(StravaSystem system, Guid userId) =>
        (string)(await AccountsDb.ScalarAsync(system.AdminConnectionString, "SELECT status FROM identity.strava_connections WHERE user_id = @v", userId))!;

    /// <summary>Porta il collegamento a «da ricollegare» nel modo vero: Strava rifiuta il rinnovo (400) di un token in scadenza.</summary>
    private static async Task BreakAsync(StravaSystem system, Guid userId)
    {
        await SetExpiryAsync(system, userId, TimeSpan.FromSeconds(10));
        var previous = system.Strava.RefreshBehavior;
        system.Strava.RefreshBehavior = StravaRefreshBehavior.BadRequest;
        Assert.IsType<StravaTokenResult.ReauthRequired>(await GetAsync(system, userId));
        system.Strava.RefreshBehavior = previous;
        Assert.Equal("reauth_required", await StatusAsync(system, userId));
    }

    private static async Task<int> LinkedEventsAsync(StravaSystem system, Guid userId) =>
        (await AccountsDb.OutboxOfUserAsync(system.AdminConnectionString, userId)).Count(e => e.Type == EventNames.ConnectionLinked);

    private static void AssertLinkedPayloads(IReadOnlyList<System.Text.Json.JsonElement> events)
    {
        Assert.All(events, e => Assert.Equal("strava", e.GetProperty("data").GetProperty("provider").GetString()));
        Assert.Equal(events.Count, events.Select(e => e.GetProperty("id").GetGuid()).Distinct().Count());
    }

    private static string Flatten(Exception error)
    {
        var parts = new List<string>();
        Exception? current = error;
        while (current is not null)
        {
            parts.Add(current.Message);
            if (current is Microsoft.Extensions.Options.OptionsValidationException validation)
            {
                parts.AddRange(validation.Failures);
            }

            current = current.InnerException;
        }

        return string.Join('\n', parts);
    }
}
