using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// <c>GET /account/me</c>, <c>PUT /account/profile</c>, <c>POST /account/password</c> e <c>POST /account/credentials</c>
/// (REQ-006, REQ-007, REQ-008, REQ-027; AC-010): sessione richiesta (401 <c>unauthenticated</c>), nome, cambio della password
/// con revoca, aggiunta di email e password agli account senza password.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Accounts")]
public sealed class ProfileTests(TimescaleFixture db, NatsFixture nats)
{
    private const string Unauthenticated = "urn:metrica:problem:unauthenticated";

    // ------------------------------------------------------------------------------------------ sessione richiesta

    [Theory]
    [InlineData("GET", "/account/me")]
    [InlineData("PUT", "/account/profile")]
    [InlineData("POST", "/account/password")]
    [InlineData("POST", "/account/credentials")]
    public async Task ProtectedEndpoints_WithoutACookie_Return401Unauthenticated_NeverARedirect(string method, string path)
    {
        await using var system = AccountsHarness.Start(db, nats);

        var reply = await system.Client.RawAsync(
            new HttpMethod(method), path, method == "GET" ? null : "{\"displayName\":\"x\"}", method == "GET" ? null : "application/json");

        Assert.Equal(401, reply.Code);
        Assert.Equal(Unauthenticated, reply.ProblemType);
        Assert.Equal("application/problem+json", reply.Header("Content-Type")?.Split(';')[0]);
        Assert.Null(reply.Header("Location"));
    }

    [Fact]
    public async Task ProtectedEndpoints_WithAForgedOrGarbageCookie_Return401()
    {
        await using var system = AccountsHarness.Start(db, nats);
        system.Client.Cookie = "metrica.identity=CfDJ8AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

        var reply = await system.Client.GetAsync("/account/me");

        Assert.Equal(401, reply.Code);
        Assert.Equal(Unauthenticated, reply.ProblemType);
    }

    [Fact]
    public async Task Me_ReturnsTheAccount_WithoutAnyHashOrSecret()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync(email: Unique.Email().ToUpperInvariant(), displayName: "Grace Hopper");

        var reply = await system.Client.GetAsync("/account/me");

        Assert.Equal(200, reply.Code);
        var body = reply.Json();
        Assert.Equal(
            ["displayName", "email", "hasPassword", "id", "stravaLinked", "stravaStatus"],
            body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(account.Id, body.GetProperty("id").GetGuid());
        Assert.Equal("Grace Hopper", body.GetProperty("displayName").GetString());
        Assert.Equal(account.Email.ToLowerInvariant(), body.GetProperty("email").GetString());
        Assert.True(body.GetProperty("hasPassword").GetBoolean());
        Assert.False(body.GetProperty("stravaLinked").GetBoolean());
        Assert.Equal("none", body.GetProperty("stravaStatus").GetString());
        var row = await system.UserAsync(account.Id);
        Assert.DoesNotContain(row.PasswordHash!, reply.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(row.SecurityStamp, reply.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Me_OfAnAccountWithoutEmailAndPassword_HasNullEmail_AndNoPassword()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var id = await system.CreateAccountWithoutPasswordAsync(displayName: "Atleta Strava");

        var body = (await system.Client.GetAsync("/account/me")).Json();

        Assert.Equal(id, body.GetProperty("id").GetGuid());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, body.GetProperty("email").ValueKind);
        Assert.False(body.GetProperty("hasPassword").GetBoolean());
        Assert.False(body.GetProperty("stravaLinked").GetBoolean());
    }

    [Fact]
    public async Task Me_StravaLinked_IsTrueWhenAConnectionExists()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var id = await system.CreateAccountWithoutPasswordAsync();
        await AccountsDb.ExecuteAsync(
            system.AdminConnectionString,
            "INSERT INTO identity.strava_connections (user_id, athlete_id, access_token_enc, refresh_token_enc, key_id, expires_at, scope, linked_at) "
            + "VALUES (@id, @athlete, '\\x00', '\\x00', 'test', now(), 'read', now())",
            ("id", id), ("athlete", Random.Shared.NextInt64(1_000_000_000, long.MaxValue)));

        var body = (await system.Client.GetAsync("/account/me")).Json();

        Assert.True(body.GetProperty("stravaLinked").GetBoolean());
        Assert.Equal("active", body.GetProperty("stravaStatus").GetString());   // la riga senza `status` prende il valore predefinito
    }

    [Fact]
    public async Task Me_ForADeletedUser_WithALiveCookie_Is401()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();
        await AccountsDb.ExecuteAsync(system.AdminConnectionString, "DELETE FROM identity.users WHERE id = @id", ("id", account.Id));

        var reply = await system.Client.GetAsync("/account/me");

        Assert.Equal(401, reply.Code);
        Assert.Equal(Unauthenticated, reply.ProblemType);
    }

    // ------------------------------------------------------------------------------------------ profilo (REQ-007)

    [Fact]
    public async Task Profile_UpdatesTheDisplayName_TrimmedAndPersisted()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();
        var stamp = (await system.UserAsync(account.Id)).SecurityStamp;

        var reply = await system.Client.PutAsync("/account/profile", new { displayName = "  Nuovo Nome  " });

        Assert.Equal(200, reply.Code);
        Assert.Equal("Nuovo Nome", reply.Json().GetProperty("displayName").GetString());
        var row = await system.UserAsync(account.Id);
        Assert.Equal("Nuovo Nome", row.DisplayName);
        Assert.Equal(stamp, row.SecurityStamp);                                  // il nome non invalida le sessioni
        Assert.Equal("Nuovo Nome", (await system.Client.GetAsync("/account/me")).Json().GetProperty("displayName").GetString());
        Assert.Equal(200, (await system.Client.GetAsync("/account/me")).Code);   // la sessione resta valida
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0123456789012345678901234567890123456789012345678901234567890")]   // 61
    [InlineData("a\tb")]
    public async Task Profile_AnInvalidName_IsRejected_AndNothingChanges(string displayName)
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync(displayName: "Originale");

        var reply = await system.Client.PutAsync("/account/profile", new { displayName });

        Assert.Equal(400, reply.Code);
        Assert.Equal("urn:metrica:problem:invalid-display-name", reply.ProblemType);
        Assert.Equal("Originale", (await system.UserAsync(account.Id)).DisplayName);
    }

    [Fact]
    public async Task Profile_AMissingNameOrMalformedBody_IsRejected()
    {
        await using var system = AccountsHarness.Start(db, nats);
        await system.RegisterAsync();

        var missing = await system.Client.PutAsync("/account/profile", new { altro = 1 });
        var malformed = await system.Client.RawAsync(HttpMethod.Put, "/account/profile", "{", "application/json");

        Assert.Equal("urn:metrica:problem:invalid-display-name", missing.ProblemType);
        Assert.Equal("urn:metrica:problem:malformed-request", malformed.ProblemType);
    }

    [Fact]
    public async Task Profile_TheNameOfOneUser_CannotBeChangedByAnotherUsersSession()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var victim = await system.RegisterAsync(displayName: "Vittima");
        var attacker = await system.RegisterAsync(client: system.Client.NewSession(), displayName: "Altro");

        // Il corpo non puo' scegliere l'utente: ci sono solo il nome e la sessione.
        var reply = await system.Client.PutAsync("/account/profile", new { displayName = "Cambiato", id = attacker.Id, userId = attacker.Id });

        Assert.Equal(200, reply.Code);
        Assert.Equal("Cambiato", (await system.UserAsync(victim.Id)).DisplayName);
        Assert.Equal("Altro", (await system.UserAsync(attacker.Id)).DisplayName);
    }

    // ------------------------------------------------------------------------------------------ cambio password (REQ-006, AC-010)

    [Fact]
    public async Task Password_Change_Succeeds_OldStopsWorking_NewWorks_AndRevokesEveryToken()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();
        var otherSession = system.Client.NewSession();
        Assert.Equal(204, (await otherSession.PostAsync("/account/login", new { email = account.Email, password = account.Password })).Code);
        var stamp = (await system.UserAsync(account.Id)).SecurityStamp;
        var newPassword = Unique.Password();

        var reply = await system.Client.PostAsync("/account/password", new { currentPassword = account.Password, newPassword });

        Assert.Equal(204, reply.Code);
        Assert.Equal(account.Id, Assert.Single(system.Revocations.Calls));                       // RevokeAllAsync(userId) chiamato una volta
        Assert.NotEqual(stamp, (await system.UserAsync(account.Id)).SecurityStamp);               // security_stamp aggiornato

        var fresh = system.Client.NewSession();
        Assert.Equal(400, (await fresh.PostAsync("/account/login", new { email = account.Email, password = account.Password })).Code);   // la vecchia non funziona
        Assert.Equal(204, (await fresh.PostAsync("/account/login", new { email = account.Email, password = newPassword })).Code);        // la nuova si
    }

    [Fact]
    public async Task Password_Change_EndsTheOtherSessionsCookies_AndTheCurrentOne()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();
        var otherSession = system.Client.NewSession();
        await otherSession.PostAsync("/account/login", new { email = account.Email, password = account.Password });
        Assert.Equal(200, (await otherSession.GetAsync("/account/me")).Code);

        var reply = await system.Client.PostAsync("/account/password", new { currentPassword = account.Password, newPassword = Unique.Password() });

        Assert.Equal(204, reply.Code);
        Assert.Equal(401, (await otherSession.GetAsync("/account/me")).Code);        // lo security_stamp e' cambiato: il cookie non vale piu'
        Assert.Equal(401, (await system.Client.GetAsync("/account/me")).Code);       // comprese la sessione corrente (DEC-018)
    }

    [Fact]
    public async Task Password_WrongCurrentPassword_IsRejected_NothingChanges_NothingRevoked()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();
        var before = await system.UserAsync(account.Id);

        var reply = await system.Client.PostAsync(
            "/account/password", new { currentPassword = Unique.Password(), newPassword = Unique.Password() });

        Assert.Equal(400, reply.Code);
        Assert.Equal("urn:metrica:problem:current-password-wrong", reply.ProblemType);
        var after = await system.UserAsync(account.Id);
        Assert.Equal(before.PasswordHash, after.PasswordHash);
        Assert.Equal(before.SecurityStamp, after.SecurityStamp);
        Assert.Empty(system.Revocations.Calls);
        Assert.Equal(204, (await system.Client.NewSession().PostAsync("/account/login", new { email = account.Email, password = account.Password })).Code);
    }

    [Fact]
    public async Task Password_TheCurrentPasswordIsVerified_BeforeChangingIt()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();
        var newPassword = Unique.Password();

        // Una sessione rubata senza la password attuale non puo' cambiarla: ne' con valore vuoto, ne' assente, ne' la nuova.
        foreach (var body in new object[]
        {
            new { currentPassword = "", newPassword },
            new { newPassword },
            new { currentPassword = newPassword, newPassword },
            new { currentPassword = new string('x', 500), newPassword },
        })
        {
            var reply = await system.Client.PostAsync("/account/password", body);
            Assert.Equal(400, reply.Code);
            Assert.Equal("urn:metrica:problem:current-password-wrong", reply.ProblemType);
        }

        Assert.Empty(system.Revocations.Calls);
        Assert.Equal(204, (await system.Client.NewSession().PostAsync("/account/login", new { email = account.Email, password = account.Password })).Code);
        Assert.Equal(400, (await system.Client.NewSession().PostAsync("/account/login", new { email = account.Email, password = newPassword })).Code);
    }

    [Theory]
    [InlineData(11)]
    [InlineData(129)]
    public async Task Password_AWeakNewPassword_IsRejected_NothingChanges(int length)
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();
        var before = await system.UserAsync(account.Id);

        var reply = await system.Client.PostAsync(
            "/account/password", new { currentPassword = account.Password, newPassword = new string('n', length) });

        Assert.Equal(400, reply.Code);
        Assert.Equal("urn:metrica:problem:weak-password", reply.ProblemType);
        var after = await system.UserAsync(account.Id);
        Assert.Equal(before.PasswordHash, after.PasswordHash);
        Assert.Equal(before.SecurityStamp, after.SecurityStamp);
        Assert.Empty(system.Revocations.Calls);
    }

    [Theory]
    [InlineData(12)]
    [InlineData(128)]
    public async Task Password_TheNewPasswordLimits_AreTheSameAsRegistration(int length)
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();

        var reply = await system.Client.PostAsync(
            "/account/password", new { currentPassword = account.Password, newPassword = new string('n', length) });

        Assert.Equal(204, reply.Code);
    }

    [Fact]
    public async Task Password_WrongCurrentPasswords_CountTowardTheLockout()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(400, (await system.Client.PostAsync(
                "/account/password", new { currentPassword = Unique.Password(), newPassword = Unique.Password() })).Code);
        }

        // Bloccato: nemmeno la password attuale giusta cambia la password, e la risposta e' quella generica.
        var reply = await system.Client.PostAsync(
            "/account/password", new { currentPassword = account.Password, newPassword = Unique.Password() });

        Assert.Equal(400, reply.Code);
        Assert.Equal("urn:metrica:problem:current-password-wrong", reply.ProblemType);
        Assert.Empty(system.Revocations.Calls);
        Assert.Equal(400, (await system.Client.NewSession().PostAsync("/account/login", new { email = account.Email, password = account.Password })).Code);
    }

    [Fact]
    public async Task Password_AccountWithoutPassword_CannotChangeIt_UseCredentialsInstead()
    {
        await using var system = AccountsHarness.Start(db, nats);
        await system.CreateAccountWithoutPasswordAsync();

        var reply = await system.Client.PostAsync(
            "/account/password", new { currentPassword = "qualunque-password", newPassword = Unique.Password() });

        Assert.Equal(400, reply.Code);
        Assert.Equal("urn:metrica:problem:current-password-wrong", reply.ProblemType);
        Assert.Empty(system.Revocations.Calls);
    }

    [Fact]
    public async Task Password_AMalformedBody_IsRejected()
    {
        await using var system = AccountsHarness.Start(db, nats);
        await system.RegisterAsync();

        var reply = await system.Client.RawAsync(HttpMethod.Post, "/account/password", "[]", "application/json");

        Assert.Equal("urn:metrica:problem:malformed-request", reply.ProblemType);
    }

    // ------------------------------------------------------------------------------------------ credenziali (REQ-008)

    [Fact]
    public async Task Credentials_AnAccountWithAPassword_Gets409AlreadyHasPassword()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();
        var before = await system.UserAsync(account.Id);

        var reply = await system.Client.PostAsync("/account/credentials", new { email = Unique.Email(), password = Unique.Password() });

        Assert.Equal(409, reply.Code);
        Assert.Equal("urn:metrica:problem:already-has-password", reply.ProblemType);
        var after = await system.UserAsync(account.Id);
        Assert.Equal(before.PasswordHash, after.PasswordHash);
        Assert.Equal(before.Email, after.Email);
    }

    [Fact]
    public async Task Credentials_AddsEmailAndPassword_ToAnAccountWithoutPassword_AndTheSessionSurvives()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var id = await system.CreateAccountWithoutPasswordAsync();
        var email = Unique.Email();
        var password = Unique.Password();

        var reply = await system.Client.PostAsync("/account/credentials", new { email = $"  {email.ToUpperInvariant()} ", password });

        Assert.Equal(200, reply.Code);
        var body = reply.Json();
        Assert.Equal(id, body.GetProperty("id").GetGuid());
        Assert.Equal(email, body.GetProperty("email").GetString());
        Assert.True(body.GetProperty("hasPassword").GetBoolean());
        var row = await system.UserAsync(id);
        Assert.Equal(email, row.Email);
        Assert.Equal(email.ToUpperInvariant(), row.NormalizedEmail);
        Assert.NotNull(row.PasswordHash);
        Assert.DoesNotContain(password, row.PasswordHash);

        // La sessione corrente continua a valere (il cookie e' riemesso con il nuovo security_stamp) e l'accesso con email funziona.
        Assert.Equal(200, (await system.Client.GetAsync("/account/me")).Code);
        Assert.Equal(204, (await system.Client.NewSession().PostAsync("/account/login", new { email, password })).Code);
    }

    [Theory]
    [InlineData("non-un-indirizzo", 400, "invalid-email")]
    [InlineData("", 400, "invalid-email")]
    public async Task Credentials_AnInvalidEmail_IsRejected(string email, int status, string code)
    {
        await using var system = AccountsHarness.Start(db, nats);
        var id = await system.CreateAccountWithoutPasswordAsync();

        var reply = await system.Client.PostAsync("/account/credentials", new { email, password = Unique.Password() });

        Assert.Equal(status, reply.Code);
        Assert.Equal($"urn:metrica:problem:{code}", reply.ProblemType);
        Assert.Null((await system.UserAsync(id)).PasswordHash);
    }

    [Theory]
    [InlineData(11)]
    [InlineData(129)]
    public async Task Credentials_AWeakPassword_IsRejected_AndNothingIsStored(int length)
    {
        await using var system = AccountsHarness.Start(db, nats);
        var id = await system.CreateAccountWithoutPasswordAsync();
        var email = Unique.Email();

        var reply = await system.Client.PostAsync("/account/credentials", new { email, password = new string('c', length) });

        Assert.Equal(400, reply.Code);
        Assert.Equal("urn:metrica:problem:weak-password", reply.ProblemType);
        var row = await system.UserAsync(id);
        Assert.Null(row.PasswordHash);
        Assert.Null(row.Email);     // nemmeno l'email: nessuna modifica parziale
    }

    [Fact]
    public async Task Credentials_AnEmailAlreadyInUse_Gets409_AnyCase()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var existing = await system.RegisterAsync(client: system.Client.NewSession());
        var id = await system.CreateAccountWithoutPasswordAsync();

        var reply = await system.Client.PostAsync("/account/credentials", new { email = existing.Email.ToUpperInvariant(), password = Unique.Password() });

        Assert.Equal(409, reply.Code);
        Assert.Equal("urn:metrica:problem:email-in-use", reply.ProblemType);
        Assert.DoesNotContain(existing.Email, reply.Body, StringComparison.OrdinalIgnoreCase);
        var row = await system.UserAsync(id);
        Assert.Null(row.Email);
        Assert.Null(row.PasswordHash);
    }

    [Fact]
    public async Task Credentials_TwoAccountsAddingTheSameEmailAtOnce_OnlyOneSucceeds()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var sessions = new List<AccountClient>();
        for (var i = 0; i < 4; i++)
        {
            var client = system.Client.NewSession();
            await system.CreateAccountWithoutPasswordAsync(client);
            sessions.Add(client);
        }

        var email = Unique.Email();
        var replies = await Task.WhenAll(sessions.Select(client =>
            client.PostAsync("/account/credentials", new { email, password = Unique.Password() })));

        Assert.Single(replies, r => r.Code == 200);
        Assert.All(replies.Where(r => r.Code != 200), r =>
        {
            Assert.Equal(409, r.Code);
            Assert.Equal("urn:metrica:problem:email-in-use", r.ProblemType);
        });
        Assert.Equal(1, await AccountsDb.CountUsersByEmailAsync(system.AdminConnectionString, email));
        Assert.DoesNotContain(system.Logs.AllText, text => text.Contains(email, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Credentials_ThenTheAccountCanChangeThePassword_AsAnyOther()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var id = await system.CreateAccountWithoutPasswordAsync();
        var password = Unique.Password();
        await system.Client.PostAsync("/account/credentials", new { email = Unique.Email(), password });

        var reply = await system.Client.PostAsync("/account/password", new { currentPassword = password, newPassword = Unique.Password() });

        Assert.Equal(204, reply.Code);
        Assert.Equal(id, Assert.Single(system.Revocations.Calls));
    }
}
