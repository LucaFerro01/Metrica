using System.Net;
using Metrica.IntegrationTests.Support;
using Metrica.TestInfrastructure;

namespace Metrica.IntegrationTests.Scenarios;

/// <summary>AC-001 e AC-002 con i quattro servizi veri: registrazione, accesso errato, blocco, limitazione per indirizzo.</summary>
[Collection(E2eCollection.Name)]
[Trait("Category", "Identity")]
public sealed class IdentityAccountTests(TimescaleFixture db, NatsFixture nats)
{
    [Fact]
    public async Task Ac001_Registration_OpensASession_WithAnEmptyList_AndOnlyAHashOfThePasswordIsStored()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats);
        var browser = system.Session;

        // Registrazione e accesso del gateway sono gia' avvenuti nell'avvio dello scenario: elenco vuoto e nome nella sessione.
        Assert.NotEqual(Guid.Empty, system.UserId);
        Assert.Equal(0, (await system.Api.ListPageAsync()).Total);
        var session = await browser.SessionAsync();
        Expect.Status(HttpStatusCode.OK, session);
        Assert.Equal(system.UserId, session.Document.GetProperty("userId").GetGuid());
        Assert.Equal(browser.DisplayName, session.Document.GetProperty("displayName").GetString());

        // L'account esiste in identity e l'hash non e' (e non contiene) la password; l'email e' quella registrata.
        var row = await system.Db.IdentityUserByEmailAsync(browser.Email);
        Assert.NotNull(row);
        Assert.Equal(system.UserId, row!.Id);
        Assert.Equal(browser.Email, row.Email);
        Assert.Equal(browser.DisplayName, row.DisplayName);
        Assert.False(string.IsNullOrEmpty(row.PasswordHash));
        Assert.NotEqual(browser.Password, row.PasswordHash);
        Assert.DoesNotContain(browser.Password, row.PasswordHash!, StringComparison.Ordinal);

        // La stessa email non si registra due volte.
        var again = await system.NewBrowser(browser.Email).RegisterAsync();
        Assert.Equal(HttpStatusCode.Conflict, again.Status);

        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac002_UnknownEmailAndWrongPassword_GetTheSameAnswer_AndFiveFailuresLockTheAccount_UntilTheLockoutEnds()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats);
        var owner = system.Session;
        var attacker = system.NewBrowser(owner.Email, owner.Password);

        async Task<ApiResponse> Login(string email, string password) =>
            await attacker.PostIdentityAsync("account/login", new { email, password });

        var unknown = await Login($"sconosciuto-{Guid.NewGuid():N}@esempio.test", "una-password-qualsiasi-1");
        var wrong = await Login(owner.Email, "password-sbagliata-123");
        Assert.Equal(HttpStatusCode.BadRequest, unknown.Status);
        Assert.Equal("urn:metrica:problem:invalid-credentials", unknown.ProblemType);
        Assert.Equal(unknown.Status, wrong.Status);
        Assert.Equal(unknown.MediaType, wrong.MediaType);
        Assert.Equal(unknown.StableBody(), wrong.StableBody());
        Assert.Empty(wrong.SetCookies);

        // Cinque tentativi falliti in tutto: da qui anche la password giusta e' rifiutata, con la stessa risposta generica.
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(wrong.StableBody(), (await Login(owner.Email, $"password-sbagliata-{i}-xx")).StableBody());
        }

        var locked = await Login(owner.Email, owner.Password);
        Assert.Equal(HttpStatusCode.BadRequest, locked.Status);
        Assert.Equal(wrong.StableBody(), locked.StableBody());
        Assert.Empty(locked.SetCookies);
        Assert.Equal(HttpStatusCode.Unauthorized, (await attacker.GetAsync("/api/activities")).Status);

        var row = await system.Db.IdentityUserByEmailAsync(owner.Email);
        Assert.NotNull(row!.LockoutEnd);
        Assert.InRange(row.LockoutEnd!.Value - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(15.1));

        // Finito il blocco (lo si sposta nel passato: l'attesa vera sarebbe di 15 minuti) l'accesso con la password giusta riesce.
        await system.Db.ExpireLockoutAsync(system.UserId);
        var ok = await attacker.SignInAsync(owner.Password);
        Assert.Equal(HttpStatusCode.NoContent, ok.Status);
        Assert.Equal(system.UserId, attacker.UserId);
        Expect.Status(HttpStatusCode.OK, await attacker.GetAsync("/api/activities"));

        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac002_RateLimitPerAddress_AndPerEndpoint_CannotBeBypassedWithAForgedForwardedFor()
    {
        await using var system = await EndToEndSystem.StartAsync(
            db, nats, new SystemOptions { SignInDefaultUser = false, Identity = new Dictionary<string, string> { ["Identity:RateLimit:PermitPerMinute"] = "3" } });
        var browser = system.Session;

        Task<ApiResponse> Login(params (string Name, string Value)[] headers) =>
            browser.SendAsync(HttpMethod.Post, "/api/identity/account/login", new { email = "nessuno@esempio.test", password = "una-password-qualsiasi-1" }, true, headers);

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await Login()).Status);
        }

        var limited = await Login();
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.Status);
        Assert.Equal("urn:metrica:problem:rate-limited", limited.ProblemType);
        Assert.NotEmpty(limited.HeaderValues("Retry-After"));

        // Un X-Forwarded-For del client non cambia l'indirizzo visto da identity: lo imposta il gateway.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Login(("X-Forwarded-For", "203.0.113.77"))).Status);

        // Il limite e' per endpoint: la registrazione dallo stesso indirizzo non e' toccata.
        Assert.Equal(HttpStatusCode.Created, (await browser.RegisterAsync()).Status);
    }
}
