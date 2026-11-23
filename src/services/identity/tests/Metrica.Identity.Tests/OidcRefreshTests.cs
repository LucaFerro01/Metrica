using Microsoft.Extensions.DependencyInjection;
using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// Rinnovo con rotazione, riuso, revoca singola e totale dei refresh token (T06; REQ-005, REQ-006, REQ-014; AC-005, AC-010,
/// AC-011; DEC-018, DEC-021). La tolleranza di riuso e' configurabile (<c>Identity:Tokens:ReuseLeewaySeconds</c>): i test
/// la azzerano per provare il riuso senza attendere.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Oidc")]
public sealed class OidcRefreshTests(TimescaleFixture db, NatsFixture nats)
{
    private static readonly Dictionary<string, string?> NoLeeway = new() { ["Identity:Tokens:ReuseLeewaySeconds"] = "0" };

    private static AccountsHarness Start(TimescaleFixture db, NatsFixture nats, Dictionary<string, string?>? settings = null) =>
        AccountsHarness.Start(db, nats, settings, realTokenRevocation: true);

    private static async Task<(TestAccount Account, AccountClient Session, AccountClient Anonymous, Tokens Tokens)> SignedInAsync(AccountsHarness system)
    {
        var session = system.Client.NewSession();
        var account = await system.RegisterAsync(session);
        var anonymous = system.Client.NewSession();
        return (account, session, anonymous, await OidcFlow.SignInAsync(session, anonymous));
    }

    // ------------------------------------------------------------------------------------------ rotazione

    [Fact]
    public async Task Refresh_RotatesTheRefreshToken_AndTheOldOneIsRejected()
    {
        await using var system = Start(db, nats, NoLeeway);
        var (account, _, anonymous, first) = await SignedInAsync(system);

        var refreshed = await OidcFlow.RefreshAsync(anonymous, first.RefreshToken);
        var second = OidcFlow.ParseTokens(refreshed);

        Assert.NotEqual(first.RefreshToken, second.RefreshToken);
        Assert.NotEqual(first.AccessToken, second.AccessToken);
        Assert.Equal(account.Id.ToString("D"), second.AccessPayload.GetProperty("sub").GetString());
        Assert.Equal("at+jwt", second.AccessHeader.GetProperty("typ").GetString());
        Assert.Equal(2, second.AccessPayload.GetProperty("aud").GetArrayLength());   // le risorse restano quelle concesse
        Assert.Equal(400, (await OidcFlow.RefreshAsync(anonymous, first.RefreshToken)).Code);   // il vecchio e' respinto
    }

    [Fact]
    public async Task Refresh_KeepsAnAbsoluteExpiry_TheRotatedTokenDoesNotExtendTheSession()
    {
        await using var system = Start(db, nats, new() { ["Identity:Tokens:ReuseLeewaySeconds"] = "0", ["Identity:Tokens:RefreshTokenDays"] = "7" });
        var (account, _, anonymous, first) = await SignedInAsync(system);

        OidcFlow.ParseTokens(await OidcFlow.RefreshAsync(anonymous, first.RefreshToken));

        var expirations = await OidcDb.ColumnAsync(
            system.AdminConnectionString,
            "SELECT expiration_date::text FROM identity.oidc_tokens WHERE subject = @v AND type LIKE '%refresh_token' ORDER BY creation_date",
            account.Id.ToString("D"));
        Assert.Equal(2, expirations.Count);
        Assert.Equal(expirations[0], expirations[1]);   // scadenza assoluta (nessun allungamento a ogni rinnovo)
    }

    [Fact]
    public async Task Refresh_WithinTheReuseLeeway_DoesNotRevokeTheAuthorization()
    {
        await using var system = Start(db, nats, new() { ["Identity:Tokens:ReuseLeewaySeconds"] = "30" });
        var (account, _, anonymous, first) = await SignedInAsync(system);
        OidcFlow.ParseTokens(await OidcFlow.RefreshAsync(anonymous, first.RefreshToken));

        // Richiesta ripetuta (per esempio un nuovo tentativo dopo una risposta persa) dentro la tolleranza.
        var repeated = await OidcFlow.RefreshAsync(anonymous, first.RefreshToken);

        Assert.Equal(200, repeated.Code);
        Assert.Equal(["valid"], await OidcDb.AuthorizationStatusesAsync(system.AdminConnectionString, account.Id));
    }

    [Fact]
    public async Task Refresh_ReusedOutsideTheLeeway_RevokesTheAuthorization_SoTheNewRefreshTokenStopsWorking()
    {
        await using var system = Start(db, nats, NoLeeway);
        var (account, _, anonymous, first) = await SignedInAsync(system);
        var second = OidcFlow.ParseTokens(await OidcFlow.RefreshAsync(anonymous, first.RefreshToken));

        var reuse = await OidcFlow.RefreshAsync(anonymous, first.RefreshToken);   // il vecchio, ormai ruotato
        var stolenChain = await OidcFlow.RefreshAsync(anonymous, second.RefreshToken);

        Assert.Equal(400, reuse.Code);
        Assert.Equal("invalid_grant", reuse.Json().GetProperty("error").GetString());
        Assert.Equal(400, stolenChain.Code);
        Assert.Equal("invalid_grant", stolenChain.Json().GetProperty("error").GetString());
        // Revocati i token della catena (OpenIddict) E l'autorizzazione (gestore RevokeAuthorizationOnRefreshReuse, DEC-010).
        Assert.Equal(["revoked"], await OidcDb.AuthorizationStatusesAsync(system.AdminConnectionString, account.Id));
        var refreshTokens = await OidcDb.TokenStatusesAsync(system.AdminConnectionString, account.Id, "refresh_token");
        Assert.Equal(2, refreshTokens.Count);
        Assert.All(refreshTokens, status => Assert.Equal("revoked", status));
        Assert.All(await OidcDb.TokenStatusesAsync(system.AdminConnectionString, account.Id), status => Assert.Equal("revoked", status));
    }

    [Fact]
    public async Task Refresh_ReuseInOneSession_DoesNotRevokeTheOtherSessionsOfTheSameUser()
    {
        await using var system = Start(db, nats, NoLeeway);
        var (account, session, anonymous, first) = await SignedInAsync(system);
        var other = await OidcFlow.SignInAsync(session, anonymous);   // seconda sessione del gateway: altra autorizzazione
        var second = OidcFlow.ParseTokens(await OidcFlow.RefreshAsync(anonymous, first.RefreshToken));

        await OidcFlow.RefreshAsync(anonymous, first.RefreshToken);      // riuso nella prima sessione
        Assert.Equal(400, (await OidcFlow.RefreshAsync(anonymous, second.RefreshToken)).Code);

        // Dei refresh token dell'utente restano validi solo quelli dell'altra sessione (l'iniziale, poi quello ruotato).
        Assert.Single(await OidcDb.TokenStatusesAsync(system.AdminConnectionString, account.Id, "refresh_token"), status => status == "valid");
        Assert.Equal(["revoked", "valid"], (await OidcDb.AuthorizationStatusesAsync(system.AdminConnectionString, account.Id)).Order(StringComparer.Ordinal));
        Assert.Equal(200, (await OidcFlow.RefreshAsync(anonymous, other.RefreshToken)).Code);
    }

    [Fact]
    public async Task Refresh_WithARevokedAuthorization_IsRejected_EvenIfTheTokenRowIsStillValid()
    {
        // Equivale al "figlio inserito dopo la revoca": un token valido sotto un'autorizzazione revocata (un rinnovo in volo
        // che finisce dopo la revoca) non e' utilizzabile, perche' la validazione controlla lo stato dell'autorizzazione.
        await using var system = Start(db, nats);
        var (account, _, anonymous, first) = await SignedInAsync(system);
        await AccountsDb.ExecuteAsync(
            system.AdminConnectionString,
            "UPDATE identity.oidc_authorizations SET status = 'revoked' WHERE subject = @id",
            ("id", account.Id.ToString("D")));
        Assert.Contains("valid", await OidcDb.TokenStatusesAsync(system.AdminConnectionString, account.Id, "refresh_token"));

        var reply = await OidcFlow.RefreshAsync(anonymous, first.RefreshToken);

        Assert.Equal(400, reply.Code);
        Assert.Equal("invalid_grant", reply.Json().GetProperty("error").GetString());
    }

    [Fact]
    public async Task Refresh_WithAScopeParameter_OnlyNarrowsScopeAndAudience()
    {
        await using var system = Start(db, nats, NoLeeway);
        var (_, _, anonymous, first) = await SignedInAsync(system);

        var narrowed = OidcFlow.ParseTokens(await OidcFlow.TokenRequestAsync(anonymous, new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = first.RefreshToken,
            ["client_id"] = OidcTestValues.ClientId,
            ["client_secret"] = OidcTestValues.ClientSecret,
            ["scope"] = "ingestion",
        }));

        Assert.Equal([Metrica.Contracts.ApiAudiences.Ingestion], AudiencesOf(narrowed.AccessPayload));
        Assert.DoesNotContain("activities", narrowed.AccessPayload.GetProperty("scope").GetString()!.Split(' '));
        Assert.False(string.IsNullOrEmpty(narrowed.RefreshToken));   // la catena non si interrompe

        // La restrizione vale anche per la catena successiva (minimo privilegio): chi ha chiesto meno non riottiene di piu'.
        var next = OidcFlow.ParseTokens(await OidcFlow.RefreshAsync(anonymous, narrowed.RefreshToken));
        Assert.Equal([Metrica.Contracts.ApiAudiences.Ingestion], AudiencesOf(next.AccessPayload));
    }

    [Theory]
    [InlineData("email")]
    [InlineData("admin")]
    [InlineData("ingestion strava")]
    public async Task Refresh_WithAScopeBeyondTheGrant_IsRejected_AndTheTokenIsNotBurnedForTheNarrowerOneItSkips(string scope)
    {
        await using var system = Start(db, nats, NoLeeway);
        var session = system.Client.NewSession();
        var anonymous = system.Client.NewSession();
        await system.RegisterAsync(session);
        var pkce = Pkce.New();
        var authorize = await OidcFlow.AuthorizeAsync(session, pkce, scope: "openid offline_access ingestion");
        var first = OidcFlow.ParseTokens(await OidcFlow.ExchangeAsync(anonymous, OidcFlow.LocationParameter(authorize, "code")!, pkce.Verifier));

        var reply = await OidcFlow.TokenRequestAsync(anonymous, new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = first.RefreshToken,
            ["client_id"] = OidcTestValues.ClientId,
            ["client_secret"] = OidcTestValues.ClientSecret,
            ["scope"] = scope,
        });

        Assert.Equal(400, reply.Code);
        Assert.Equal("invalid_scope", reply.Json().GetProperty("error").GetString());
        Assert.False(reply.Json().TryGetProperty("access_token", out _));

        // Nemmeno uno scope concesso a un altro client o in piu' (activities) di quello della sessione.
        var wider = await OidcFlow.TokenRequestAsync(anonymous, new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = first.RefreshToken,
            ["client_id"] = OidcTestValues.ClientId,
            ["client_secret"] = OidcTestValues.ClientSecret,
            ["scope"] = "ingestion activities",
        });
        Assert.Equal(400, wider.Code);

        // Il rifiuto avviene prima del SignIn: il refresh token non e' stato riscattato e vale ancora.
        Assert.Equal(200, (await OidcFlow.RefreshAsync(anonymous, first.RefreshToken)).Code);
    }

    private static List<string> AudiencesOf(System.Text.Json.JsonElement payload) =>
        payload.GetProperty("aud").ValueKind == System.Text.Json.JsonValueKind.Array
            ? [.. payload.GetProperty("aud").EnumerateArray().Select(a => a.GetString()!)]
            : [payload.GetProperty("aud").GetString()!];

    [Fact]
    public async Task Refresh_ShowsTheCurrentDisplayName()
    {
        await using var system = Start(db, nats);
        var (_, session, anonymous, first) = await SignedInAsync(system);
        Assert.Equal(200, (await session.PutAsync("/account/profile", new { displayName = "Nome nuovo" })).Code);

        var refreshed = OidcFlow.ParseTokens(await OidcFlow.RefreshAsync(anonymous, first.RefreshToken));

        Assert.Equal("Nome nuovo", refreshed.AccessPayload.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Refresh_WithAWrongClientSecret_OrATokenOfAnotherKind_IsRejected()
    {
        await using var system = Start(db, nats, NoLeeway);
        var (_, _, anonymous, first) = await SignedInAsync(system);

        var wrongSecret = await OidcFlow.RefreshAsync(anonymous, first.RefreshToken, clientSecret: "il-segreto-sbagliato-0123456789");
        var accessAsRefresh = await OidcFlow.RefreshAsync(anonymous, first.AccessToken);
        var garbage = await OidcFlow.RefreshAsync(anonymous, "non-un-token");

        Assert.Equal(401, wrongSecret.Code);
        Assert.Equal(400, accessAsRefresh.Code);
        Assert.Equal(400, garbage.Code);
        Assert.Equal(200, (await OidcFlow.RefreshAsync(anonymous, first.RefreshToken)).Code);   // quello vero funziona ancora
    }

    // ------------------------------------------------------------------------------------------ utente non piu' ammesso

    [Fact]
    public async Task Refresh_ForALockedUser_IsRejected_AndWorksAgainWhenTheLockEnds()
    {
        await using var system = Start(db, nats);
        var (account, session, anonymous, first) = await SignedInAsync(system);
        await AccountsDb.ExecuteAsync(
            system.AdminConnectionString,
            "UPDATE identity.users SET lockout_end = now() + interval '1 hour' WHERE id = @id",
            ("id", account.Id));

        var rejected = await OidcFlow.RefreshAsync(anonymous, first.RefreshToken);
        var authorize = await OidcFlow.AuthorizeAsync(session, Pkce.New());

        Assert.Equal(400, rejected.Code);
        Assert.Equal("invalid_grant", rejected.Json().GetProperty("error").GetString());
        Assert.False(rejected.Json().TryGetProperty("access_token", out _));
        Assert.Null(OidcFlow.LocationParameter(authorize, "code"));   // nemmeno un nuovo codice
        Assert.Equal("access_denied", OidcFlow.LocationParameter(authorize, "error"));

        await AccountsDb.ExecuteAsync(
            system.AdminConnectionString,
            "UPDATE identity.users SET lockout_end = now() - interval '1 minute' WHERE id = @id",
            ("id", account.Id));
        Assert.Equal(200, (await OidcFlow.RefreshAsync(anonymous, first.RefreshToken)).Code);   // il token non e' stato bruciato
    }

    [Fact]
    public async Task Refresh_ForADeletedUser_IsRejected()
    {
        await using var system = Start(db, nats);
        var (account, _, anonymous, first) = await SignedInAsync(system);
        await AccountsDb.ExecuteAsync(system.AdminConnectionString, "DELETE FROM identity.users WHERE id = @id", ("id", account.Id));

        var reply = await OidcFlow.RefreshAsync(anonymous, first.RefreshToken);

        Assert.Equal(400, reply.Code);
        Assert.Equal("invalid_grant", reply.Json().GetProperty("error").GetString());
    }

    [Fact]
    public async Task Refresh_IgnoresTheSecurityStamp_AMeasureTakenByTheOtherEndpointsNotByTheTokenEndpoint()
    {
        await using var system = Start(db, nats);
        var (account, _, anonymous, first) = await SignedInAsync(system);
        await AccountsDb.ExecuteAsync(
            system.AdminConnectionString,
            "UPDATE identity.users SET security_stamp = 'altro-valore' WHERE id = @id",
            ("id", account.Id));

        Assert.Equal(200, (await OidcFlow.RefreshAsync(anonymous, first.RefreshToken)).Code);   // DEC-021
    }

    // ------------------------------------------------------------------------------------------ cambio password e credenziali

    [Fact]
    public async Task ChangePassword_RevokesEverySession_TheRefreshTokensStopWorking()
    {
        await using var system = Start(db, nats);
        var (account, session, anonymous, first) = await SignedInAsync(system);
        var other = await OidcFlow.SignInAsync(session, anonymous);   // un'altra sessione dello stesso utente
        var bystander = await SignedInAsync(system);                  // un altro utente: non deve essere toccato

        var change = await session.PostAsync(
            "/account/password",
            new { currentPassword = account.Password, newPassword = Unique.Password() });

        Assert.Equal(204, change.Code);
        Assert.Equal(400, (await OidcFlow.RefreshAsync(anonymous, first.RefreshToken)).Code);
        Assert.Equal(400, (await OidcFlow.RefreshAsync(anonymous, other.RefreshToken)).Code);
        Assert.All(await OidcDb.AuthorizationStatusesAsync(system.AdminConnectionString, account.Id), status => Assert.Equal("revoked", status));
        Assert.All(await OidcDb.TokenStatusesAsync(system.AdminConnectionString, account.Id), status => Assert.Equal("revoked", status));
        Assert.Equal(200, (await OidcFlow.RefreshAsync(anonymous, bystander.Tokens.RefreshToken)).Code);
    }

    [Fact]
    public async Task ChangePassword_WithTheWrongCurrentPassword_RevokesNothing()
    {
        await using var system = Start(db, nats);
        var (_, session, anonymous, first) = await SignedInAsync(system);

        var change = await session.PostAsync("/account/password", new { currentPassword = "una-password-errata", newPassword = Unique.Password() });

        Assert.Equal(400, change.Code);
        Assert.Equal(200, (await OidcFlow.RefreshAsync(anonymous, first.RefreshToken)).Code);
    }

    [Fact]
    public async Task AddCredentials_DoesNotInvalidateTheRefreshToken()
    {
        await using var system = Start(db, nats);
        var session = system.Client.NewSession();
        var anonymous = system.Client.NewSession();
        await system.CreateAccountWithoutPasswordAsync(session);   // come un account nato da Strava
        var first = await OidcFlow.SignInAsync(session, anonymous);

        var credentials = await session.PostAsync("/account/credentials", new { email = Unique.Email(), password = Unique.Password() });

        Assert.Equal(200, credentials.Code);   // lo stamp ruota, la sessione di identity ne riceve una nuova
        Assert.Equal(200, (await OidcFlow.RefreshAsync(anonymous, first.RefreshToken)).Code);   // DEC-021
    }

    [Fact]
    public async Task RevokeAll_RevokesTheAuthorizationsAndTokensOfTheUser_AndNoOneElse()
    {
        await using var system = Start(db, nats);
        var (account, session, anonymous, first) = await SignedInAsync(system);
        await OidcFlow.SignInAsync(session, anonymous);
        var bystander = await SignedInAsync(system);

        using (var scope = system.Host.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ITokenRevocation>().RevokeAllAsync(account.Id, CancellationToken.None);
        }

        Assert.Equal(["revoked", "revoked"], await OidcDb.AuthorizationStatusesAsync(system.AdminConnectionString, account.Id));
        Assert.All(await OidcDb.TokenStatusesAsync(system.AdminConnectionString, account.Id), status => Assert.Equal("revoked", status));
        Assert.Equal(400, (await OidcFlow.RefreshAsync(anonymous, first.RefreshToken)).Code);
        Assert.Equal(["valid"], await OidcDb.AuthorizationStatusesAsync(system.AdminConnectionString, bystander.Account.Id));
        Assert.Equal(200, (await OidcFlow.RefreshAsync(anonymous, bystander.Tokens.RefreshToken)).Code);
    }

    // ------------------------------------------------------------------------------------------ revoca del singolo refresh token

    [Fact]
    public async Task Revocation_OfOneRefreshToken_LeavesTheOtherAuthorizationsOfTheUserValid()
    {
        await using var system = Start(db, nats);
        var (_, session, anonymous, first) = await SignedInAsync(system);
        var other = await OidcFlow.SignInAsync(session, anonymous);   // seconda sessione del gateway

        var revoked = await OidcFlow.RevokeAsync(anonymous, first.RefreshToken);

        Assert.Equal(200, revoked.Code);
        Assert.Equal(400, (await OidcFlow.RefreshAsync(anonymous, first.RefreshToken)).Code);
        Assert.Equal(200, (await OidcFlow.RefreshAsync(anonymous, other.RefreshToken)).Code);   // l'altra sessione resta valida
    }

    [Fact]
    public async Task Revocation_NeedsTheClientCredentials_AndAForeignOrWrongTokenChangesNothing()
    {
        await using var system = Start(db, nats);
        var (_, _, anonymous, first) = await SignedInAsync(system);

        var wrongSecret = await OidcFlow.RevokeAsync(anonymous, first.RefreshToken, clientSecret: "il-segreto-sbagliato-0123456789");
        var noClient = await anonymous.SendAsync(
            HttpMethod.Post,
            "/connect/revocation",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = first.RefreshToken }));

        Assert.Equal(401, wrongSecret.Code);
        Assert.Equal(401, noClient.Code);
        Assert.Equal(200, (await OidcFlow.RefreshAsync(anonymous, first.RefreshToken)).Code);   // non revocato
        // RFC 7009: un token sconosciuto non e' un errore (e non cambia nulla).
        Assert.Equal(200, (await OidcFlow.RevokeAsync(anonymous, "token-sconosciuto")).Code);
    }
}
