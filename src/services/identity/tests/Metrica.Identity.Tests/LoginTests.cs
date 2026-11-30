using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// <c>POST /account/login</c> e <c>POST /account/logout</c> (REQ-004, REQ-005, REQ-027; AC-002): errore identico per
/// email sconosciuta, password errata e account bloccato, blocco dopo 5 tentativi per 15 minuti e sblocco, livellamento dei
/// tempi con l'hash fittizio, attributi del cookie.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Accounts")]
public sealed class LoginTests(TimescaleFixture db, NatsFixture nats)
{
    private static readonly (string Name, string Value) FixedCorrelation = ("X-Correlation-Id", "5b0a3a1e-2d8f-4f43-9d62-0a6a3a7a4d11");

    private static object Credentials(string email, string password) => new { email, password };

    // ------------------------------------------------------------------------------------------ accesso riuscito

    [Fact]
    public async Task Login_WithTheRightCredentials_Returns204_AndOpensTheSession()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();
        var session = system.Client.NewSession();

        var reply = await session.PostAsync("/account/login", Credentials(account.Email, account.Password));

        Assert.Equal(204, reply.Code);
        Assert.Equal(string.Empty, reply.Body);
        Assert.NotNull(session.Cookie);
        var me = await session.GetAsync("/account/me");
        Assert.Equal(200, me.Code);
        Assert.Equal(account.Id, me.Json().GetProperty("id").GetGuid());
    }

    [Theory]
    [InlineData("upper")]
    [InlineData("spaces")]
    public async Task Login_TheEmailIsNormalized_CaseAndSurroundingSpacesDoNotMatter(string variant)
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync(email: Unique.Email().ToLowerInvariant());
        var email = variant == "upper" ? account.Email.ToUpperInvariant() : $"  {account.Email}  ";

        var reply = await system.Client.NewSession().PostAsync("/account/login", Credentials(email, account.Password));

        Assert.Equal(204, reply.Code);
    }

    [Fact]
    public async Task Login_AccountSuccessResetsTheFailedAttemptsCounter()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();
        var session = system.Client.NewSession();
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(400, (await session.PostAsync("/account/login", Credentials(account.Email, "sbagliata-sbagliata"))).Code);
        }

        Assert.Equal(4, (await system.UserAsync(account.Id)).AccessFailedCount);
        Assert.Equal(204, (await session.PostAsync("/account/login", Credentials(account.Email, account.Password))).Code);

        Assert.Equal(0, (await system.UserAsync(account.Id)).AccessFailedCount);
    }

    // ------------------------------------------------------------------------------------------ errore identico (REQ-004, REQ-027)

    [Fact]
    public async Task Login_UnknownEmail_AndWrongPassword_GiveTheIdenticalResponse_StatusBodyAndHeaders()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();
        var anonymous = system.Client.NewSession();

        var unknown = await anonymous.PostAsync("/account/login", Credentials(Unique.Email(), Unique.Password()), FixedCorrelation);
        var wrong = await anonymous.PostAsync("/account/login", Credentials(account.Email, Unique.Password()), FixedCorrelation);

        Assert.Equal(400, unknown.Code);                                             // non 401: il web non lo confonde con una sessione scaduta
        Assert.Equal("urn:metrica:problem:invalid-credentials", unknown.ProblemType);
        Assert.Equal(unknown.Fingerprint(), wrong.Fingerprint());                    // stato, intestazioni e corpo
        Assert.Empty(unknown.SetCookies);
        Assert.Empty(wrong.SetCookies);
        Assert.Null(anonymous.Cookie);
    }

    [Fact]
    public async Task Login_AnAccountWithoutPassword_GivesTheSameResponse_AndStillSpendsAHashVerification()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();
        var anonymous = system.Client.NewSession();
        var wrong = await anonymous.PostAsync("/account/login", Credentials(account.Email, Unique.Password()), FixedCorrelation);

        // Account nato da Strava che ha poi un'email ma nessuna password (stato raggiungibile solo cosi').
        var noPassword = await system.CreateAccountWithoutPasswordAsync();
        var email = Unique.Email();
        await AccountsDb.ExecuteAsync(
            system.AdminConnectionString,
            "UPDATE identity.users SET email = @e, normalized_email = @n WHERE id = @id",
            ("e", email), ("n", email.ToUpperInvariant()), ("id", noPassword));
        var verifiesBefore = system.Hasher.Verifies;

        var reply = await anonymous.PostAsync("/account/login", Credentials(email, Unique.Password()), FixedCorrelation);

        Assert.Equal(wrong.Fingerprint(), reply.Fingerprint());
        Assert.Equal(verifiesBefore + 1, system.Hasher.Verifies);   // tempi livellati anche senza hash salvato
    }

    [Fact]
    public async Task Login_UnknownEmail_StillVerifiesADummyHash_SoTheTimingDoesNotRevealTheAccount()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();
        var anonymous = system.Client.NewSession();

        var before = system.Hasher.Verifies;
        await anonymous.PostAsync("/account/login", Credentials(Unique.Email(), Unique.Password()));
        var afterUnknown = system.Hasher.Verifies;
        await anonymous.PostAsync("/account/login", Credentials(account.Email, Unique.Password()));
        var afterKnown = system.Hasher.Verifies;

        Assert.Equal(1, afterUnknown - before);       // un hash fittizio per l'email sconosciuta
        Assert.Equal(1, afterKnown - afterUnknown);   // uno vero per l'email nota: lo stesso costo
    }

    [Fact]
    public async Task Login_ThereIsNoTextAboutWhetherTheEmailExists()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();

        var reply = await system.Client.NewSession().PostAsync("/account/login", Credentials(account.Email, Unique.Password()));

        Assert.DoesNotContain(account.Email, reply.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("esist", reply.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bloccat", reply.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("locked", reply.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Null(reply.Header("Retry-After"));
    }

    [Theory]
    [InlineData(129)]
    [InlineData(5000)]
    public async Task Login_ATooLongPassword_GetsTheSameError_AndIsNeverHashed(int length)
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();
        var anonymous = system.Client.NewSession();
        var wrong = await anonymous.PostAsync("/account/login", Credentials(account.Email, Unique.Password()), FixedCorrelation);
        var verifies = system.Hasher.Verifies;

        var reply = await anonymous.PostAsync("/account/login", Credentials(account.Email, new string('x', length)), FixedCorrelation);

        Assert.Equal(wrong.Fingerprint(), reply.Fingerprint());
        Assert.Equal(verifies, system.Hasher.Verifies);   // nessun hash su input di lunghezza arbitraria
    }

    [Theory]
    [InlineData("{\"email\": 7}")]
    [InlineData("")]
    [InlineData("null")]
    public async Task Login_AMalformedRequest_IsA400MalformedRequest(string body)
    {
        await using var system = AccountsHarness.Start(db, nats);

        var reply = await system.Client.RawAsync(HttpMethod.Post, "/account/login", body, "application/json");

        Assert.Equal(400, reply.Code);
        Assert.Equal("urn:metrica:problem:malformed-request", reply.ProblemType);
    }

    [Fact]
    public async Task Login_MissingFields_GetTheGenericInvalidCredentials()
    {
        await using var system = AccountsHarness.Start(db, nats);

        var noPassword = await system.Client.PostAsync("/account/login", new { email = Unique.Email() }, FixedCorrelation);
        var noEmail = await system.Client.PostAsync("/account/login", new { password = Unique.Password() }, FixedCorrelation);
        var invalidEmail = await system.Client.PostAsync("/account/login", Credentials("non-un-indirizzo", Unique.Password()), FixedCorrelation);

        Assert.Equal("urn:metrica:problem:invalid-credentials", noPassword.ProblemType);
        Assert.Equal(noPassword.Fingerprint(), noEmail.Fingerprint());
        Assert.Equal(noPassword.Fingerprint(), invalidEmail.Fingerprint());   // niente "email non valida" in fase di accesso
    }

    // ------------------------------------------------------------------------------------------ blocco (REQ-004, DEC-010)

    [Fact]
    public async Task Login_FiveFailures_LockTheAccount_TheSixthWithTheRightPasswordGetsTheSameResponse()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();
        var anonymous = system.Client.NewSession();
        var reference = await anonymous.PostAsync("/account/login", Credentials(Unique.Email(), Unique.Password()), FixedCorrelation);

        for (var i = 0; i < 5; i++)
        {
            var failure = await anonymous.PostAsync("/account/login", Credentials(account.Email, Unique.Password()), FixedCorrelation);
            Assert.Equal(reference.Fingerprint(), failure.Fingerprint());   // anche il quinto, quello che blocca
        }

        var locked = await anonymous.PostAsync("/account/login", Credentials(account.Email, account.Password), FixedCorrelation);

        Assert.Equal(reference.Fingerprint(), locked.Fingerprint());        // stessa risposta generica, nessun indizio sul blocco
        Assert.Null(anonymous.Cookie);
        var row = await system.UserAsync(account.Id);
        Assert.NotNull(row.LockoutEnd);
        Assert.InRange(row.LockoutEnd.Value - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(15.1));   // 15 minuti
    }

    [Fact]
    public async Task Login_FourFailures_DoNotLock()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();
        var anonymous = system.Client.NewSession();
        for (var i = 0; i < 4; i++)
        {
            await anonymous.PostAsync("/account/login", Credentials(account.Email, Unique.Password()));
        }

        Assert.Equal(204, (await anonymous.PostAsync("/account/login", Credentials(account.Email, account.Password))).Code);
        Assert.Null((await system.UserAsync(account.Id)).LockoutEnd);
    }

    [Fact]
    public async Task Login_ALockedAccount_DoesNotVerifyThePassword_ButStillSpendsADummyHash()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();
        var anonymous = system.Client.NewSession();
        for (var i = 0; i < 5; i++)
        {
            await anonymous.PostAsync("/account/login", Credentials(account.Email, Unique.Password()));
        }

        var before = system.Hasher.Verifies;
        await anonymous.PostAsync("/account/login", Credentials(account.Email, account.Password));

        Assert.Equal(before + 1, system.Hasher.Verifies);   // lo stesso costo dell'accesso con password errata: nessun indizio di tempo
        Assert.Null(anonymous.Cookie);
    }

    [Fact]
    public async Task Login_TheAccountUnlocksAfterFifteenMinutes()
    {
        // Identity (UserManager) legge l'orologio di sistema e non un TimeProvider: il trascorrere dei 15 minuti si simula
        // spostando indietro `lockout_end` dello stesso intervallo (esattamente cio' che farebbe il tempo reale).
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();
        var anonymous = system.Client.NewSession();
        for (var i = 0; i < 5; i++)
        {
            await anonymous.PostAsync("/account/login", Credentials(account.Email, Unique.Password()));
        }

        Assert.Equal(400, (await anonymous.PostAsync("/account/login", Credentials(account.Email, account.Password))).Code);

        // 14 minuti dopo: ancora bloccato; 15 minuti e un secondo dopo: sbloccato.
        await AccountsDb.ExecuteAsync(
            system.AdminConnectionString,
            "UPDATE identity.users SET lockout_end = lockout_end - interval '14 minutes' WHERE id = @id", ("id", account.Id));
        Assert.Equal(400, (await anonymous.PostAsync("/account/login", Credentials(account.Email, account.Password))).Code);
        await AccountsDb.ExecuteAsync(
            system.AdminConnectionString,
            "UPDATE identity.users SET lockout_end = lockout_end - interval '2 minutes' WHERE id = @id", ("id", account.Id));

        var unlocked = await anonymous.PostAsync("/account/login", Credentials(account.Email, account.Password));

        Assert.Equal(204, unlocked.Code);
        Assert.Equal(0, (await system.UserAsync(account.Id)).AccessFailedCount);
    }

    [Fact]
    public async Task Login_ParallelFailures_AreAllCounted_SoTheAccountLocksEvenUnderConcurrency()
    {
        // Senza serializzare i tentativi per utente, i contatori letti in parallelo si sovrascrivono e il blocco non scatta.
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();

        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ =>
            system.Client.NewSession().PostAsync("/account/login", Credentials(account.Email, Unique.Password()))));

        var row = await system.UserAsync(account.Id);
        Assert.NotNull(row.LockoutEnd);
        Assert.True(row.LockoutEnd > DateTimeOffset.UtcNow);
        Assert.Equal(400, (await system.Client.NewSession().PostAsync("/account/login", Credentials(account.Email, account.Password))).Code);
    }

    [Fact]
    public async Task Login_TheLockoutThresholdAndDurationComeFromConfiguration()
    {
        await using var system = AccountsHarness.Start(db, nats, new Dictionary<string, string?>
        {
            ["Identity:Lockout:MaxFailedAttempts"] = "2",
            ["Identity:Lockout:Minutes"] = "30",
        });
        var account = await system.RegisterAsync();
        var anonymous = system.Client.NewSession();

        await anonymous.PostAsync("/account/login", Credentials(account.Email, Unique.Password()));
        Assert.Null((await system.UserAsync(account.Id)).LockoutEnd);
        await anonymous.PostAsync("/account/login", Credentials(account.Email, Unique.Password()));

        var row = await system.UserAsync(account.Id);
        Assert.NotNull(row.LockoutEnd);
        Assert.InRange(row.LockoutEnd.Value - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(29), TimeSpan.FromMinutes(30.1));
        Assert.Equal(400, (await anonymous.PostAsync("/account/login", Credentials(account.Email, account.Password))).Code);
    }

    [Fact]
    public async Task Login_FailuresOfOneAccount_DoNotLockAnother()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var victim = await system.RegisterAsync();
        var other = await system.RegisterAsync(client: system.Client.NewSession());
        for (var i = 0; i < 6; i++)
        {
            await system.Client.NewSession().PostAsync("/account/login", Credentials(victim.Email, Unique.Password()));
        }

        Assert.Equal(204, (await system.Client.NewSession().PostAsync("/account/login", Credentials(other.Email, other.Password))).Code);
    }

    // ------------------------------------------------------------------------------------------ cookie (REQ-005, DEC-003, DEC-010)

    [Fact]
    public async Task Cookie_IsHttpOnly_SameSiteLax_Persistent_FourteenDays_AndNotSecureOverHttp()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();

        var reply = await system.Client.NewSession().PostAsync("/account/login", Credentials(account.Email, account.Password));

        var cookie = SetCookie.Parse(Assert.Single(reply.SetCookies));
        Assert.Equal("metrica.identity", cookie.Name);
        Assert.True(cookie.Value.Length > 20);
        Assert.True(cookie.Has("httponly"));
        Assert.Equal("lax", cookie.Get("samesite")?.ToLowerInvariant());
        Assert.False(cookie.Has("secure"));                  // richiesta in chiaro: SameAsRequest
        Assert.Equal("/", cookie.Get("path"));
        Assert.False(cookie.Has("domain"));
        var expires = DateTimeOffset.Parse(cookie.Get("expires")!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(expires - DateTimeOffset.UtcNow, TimeSpan.FromDays(14) - TimeSpan.FromMinutes(5), TimeSpan.FromDays(14) + TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task Cookie_IsSecure_WhenTheTrustedProxyForwardsHttps()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();

        var reply = await system.Client.NewSession().PostAsync(
            "/account/login", Credentials(account.Email, account.Password), ("X-Forwarded-Proto", "https"));

        var cookie = SetCookie.Parse(Assert.Single(reply.SetCookies));
        Assert.True(cookie.Has("secure"));
        Assert.True(cookie.Has("httponly"));
        Assert.Equal("lax", cookie.Get("samesite")?.ToLowerInvariant());
    }

    [Fact]
    public async Task Cookie_IsNotSecure_WhenTheForwardedProtoComesFromAnUntrustedSender()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();

        var reply = await system.Client.NewSession().PostAsync(
            "/account/login",
            Credentials(account.Email, account.Password),
            ("X-Forwarded-Proto", "https"),
            (TestRemoteAddressStartupFilter.Header, "10.9.8.7"));   // non e' il gateway

        Assert.False(SetCookie.Parse(Assert.Single(reply.SetCookies)).Has("secure"));
    }

    [Fact]
    public async Task Cookie_RegistrationSetsTheSameAttributes()
    {
        await using var system = AccountsHarness.Start(db, nats);

        var reply = await system.Client.PostAsync(
            "/account/register",
            new { email = Unique.Email(), password = Unique.Password(), displayName = "Cookie" },
            ("X-Forwarded-Proto", "https"));

        var cookie = SetCookie.Parse(Assert.Single(reply.SetCookies));
        Assert.Equal("metrica.identity", cookie.Name);
        Assert.True(cookie.Has("httponly"));
        Assert.True(cookie.Has("secure"));
        Assert.Equal("lax", cookie.Get("samesite")?.ToLowerInvariant());
    }

    [Fact]
    public async Task Cookie_NoTokenOrSensitiveValueIsInTheResponseBodyOrOtherHeaders()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();

        var reply = await system.Client.NewSession().PostAsync("/account/login", Credentials(account.Email, account.Password));

        Assert.Equal(string.Empty, reply.Body);
        Assert.DoesNotContain(reply.Headers, h => !h.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase)
            && (h.Value.Contains(account.Password, StringComparison.Ordinal) || h.Value.Contains("eyJ", StringComparison.Ordinal)));
        Assert.DoesNotContain(reply.Headers, h => h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------------------------------ uscita (REQ-005, DEC-018)

    [Fact]
    public async Task Logout_ClearsTheCookie_Returns204_AndDoesNotRevokeAnything()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();
        var stamp = (await system.UserAsync(account.Id)).SecurityStamp;

        var reply = await system.Client.PostAsync("/account/logout");

        Assert.Equal(204, reply.Code);
        var cookie = SetCookie.Parse(Assert.Single(reply.SetCookies));
        Assert.Equal("metrica.identity", cookie.Name);
        Assert.Equal(string.Empty, cookie.Value);
        Assert.True(DateTimeOffset.Parse(cookie.Get("expires")!, System.Globalization.CultureInfo.InvariantCulture) < DateTimeOffset.UtcNow);
        Assert.Null(system.Client.Cookie);
        Assert.Equal(401, (await system.Client.GetAsync("/account/me")).Code);

        // DEC-018: solo il cookie. Lo security_stamp resta e nessun token viene revocato; le altre sessioni non sono toccate.
        Assert.Equal(stamp, (await system.UserAsync(account.Id)).SecurityStamp);
        Assert.Empty(system.Revocations.Calls);
    }

    [Fact]
    public async Task Logout_WithoutASession_IsStill204()
    {
        await using var system = AccountsHarness.Start(db, nats);

        var reply = await system.Client.PostAsync("/account/logout");

        Assert.Equal(204, reply.Code);
    }

    [Fact]
    public async Task Logout_OnlyEndsTheCurrentSession_AnotherSessionOfTheSameUserStaysValid()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();
        var second = system.Client.NewSession();
        Assert.Equal(204, (await second.PostAsync("/account/login", Credentials(account.Email, account.Password))).Code);

        await system.Client.PostAsync("/account/logout");

        Assert.Equal(401, (await system.Client.GetAsync("/account/me")).Code);
        Assert.Equal(200, (await second.GetAsync("/account/me")).Code);
    }
}
