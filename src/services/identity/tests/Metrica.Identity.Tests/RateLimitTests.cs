using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// Limitazione delle richieste di registrazione e accesso (REQ-025, DEC-015; AC-002): finestra fissa di 10 richieste al minuto
/// PER INDIRIZZO e PER ENDPOINT, 429 <c>rate-limited</c> con <c>Retry-After</c>, indirizzo del cliente letto da
/// <c>X-Forwarded-For</c> solo se inviato dal proxy fidato.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "RateLimit")]
public sealed class RateLimitTests(TimescaleFixture db, NatsFixture nats)
{
    // Limite di produzione (10 al minuto): nessun override del valore alto usato dagli altri test.
    private static readonly Dictionary<string, string?> DefaultLimit = new() { ["Identity:RateLimit:PermitPerMinute"] = "10" };

    private static Task<Reply> LoginAsync(AccountClient client, params (string Name, string Value)[] headers) =>
        client.PostAsync("/account/login", new { email = Unique.Email(), password = Unique.Password() }, headers);

    private static Task<Reply> RegisterAsync(AccountClient client, params (string Name, string Value)[] headers) =>
        client.PostAsync("/account/register", new { email = Unique.Email(), password = Unique.Password(), displayName = "Limite" }, headers);

    [Fact]
    public async Task DefaultLimit_IsTenPerMinute()
    {
        // Senza override il valore predefinito della configurazione e' 10 (DEC-010).
        Assert.Equal(10, new RateLimitOptions().PermitPerMinute);
        await using var system = AccountsHarness.Start(db, nats, DefaultLimit);

        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(400, (await LoginAsync(system.Client)).Code);   // consumate, non respinte
        }

        Assert.Equal(429, (await LoginAsync(system.Client)).Code);       // l'undicesima
    }

    [Fact]
    public async Task Login_TheEleventhRequestInAMinute_Gets429_WithRetryAfter_AndTheProblemType()
    {
        await using var system = AccountsHarness.Start(db, nats, DefaultLimit);
        for (var i = 0; i < 10; i++)
        {
            await LoginAsync(system.Client);
        }

        var reply = await LoginAsync(system.Client);

        Assert.Equal(429, reply.Code);
        Assert.Equal("urn:metrica:problem:rate-limited", reply.ProblemType);
        Assert.Equal("application/problem+json", reply.Header("Content-Type")?.Split(';')[0]);
        var retryAfter = int.Parse(reply.Header("Retry-After")!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(retryAfter, 1, 60);
        Assert.Equal(429, reply.Json().GetProperty("status").GetInt32());
    }

    [Fact]
    public async Task Register_TheEleventhRequestInAMinute_Gets429_AndCreatesNothing()
    {
        await using var system = AccountsHarness.Start(db, nats, DefaultLimit);
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(201, (await RegisterAsync(system.Client.NewSession())).Code);
        }
        var email = Unique.Email();

        var reply = await system.Client.NewSession().PostAsync(
            "/account/register", new { email, password = Unique.Password(), displayName = "Undicesima" });

        Assert.Equal(429, reply.Code);
        Assert.Equal("urn:metrica:problem:rate-limited", reply.ProblemType);
        Assert.NotNull(reply.Header("Retry-After"));
        Assert.Equal(0, await AccountsDb.CountUsersByEmailAsync(system.AdminConnectionString, email));
        Assert.DoesNotContain(email, reply.Body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ARejectedRequest_DoesNotReachTheHandler_NoHashIsSpent()
    {
        await using var system = AccountsHarness.Start(db, nats, DefaultLimit);
        for (var i = 0; i < 10; i++)
        {
            await LoginAsync(system.Client);
        }

        var verifies = system.Hasher.Verifies;
        var hashes = system.Hasher.Hashes;
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(429, (await LoginAsync(system.Client)).Code);
        }

        Assert.Equal(verifies, system.Hasher.Verifies);
        Assert.Equal(hashes, system.Hasher.Hashes);
    }

    [Fact]
    public async Task Limits_AreSeparatePerEndpoint_LoginAndRegisterDoNotShareTheBucket()
    {
        await using var system = AccountsHarness.Start(db, nats, DefaultLimit);
        for (var i = 0; i < 10; i++)
        {
            await LoginAsync(system.Client);
        }

        Assert.Equal(429, (await LoginAsync(system.Client)).Code);                        // accesso esaurito...
        Assert.Equal(201, (await RegisterAsync(system.Client.NewSession())).Code);        // ...la registrazione dello stesso indirizzo no

        for (var i = 0; i < 9; i++)
        {
            Assert.Equal(201, (await RegisterAsync(system.Client.NewSession())).Code);
        }

        Assert.Equal(429, (await RegisterAsync(system.Client.NewSession())).Code);        // ora esaurita anche la registrazione
    }

    [Fact]
    public async Task OtherEndpoints_AreNotLimitedByTheLoginBucket()
    {
        await using var system = AccountsHarness.Start(db, nats, DefaultLimit);
        for (var i = 0; i < 11; i++)
        {
            await LoginAsync(system.Client);
        }

        Assert.Equal(401, (await system.Client.GetAsync("/account/me")).Code);
        Assert.Equal(204, (await system.Client.PostAsync("/account/logout")).Code);
    }

    [Fact]
    public async Task DifferentClientAddresses_ForwardedByTheTrustedProxy_DoNotShareTheLimit()
    {
        await using var system = AccountsHarness.Start(db, nats, DefaultLimit);
        for (var i = 0; i < 10; i++)
        {
            await LoginAsync(system.Client, ("X-Forwarded-For", "203.0.113.10"));
        }

        Assert.Equal(429, (await LoginAsync(system.Client, ("X-Forwarded-For", "203.0.113.10"))).Code);
        Assert.Equal(400, (await LoginAsync(system.Client, ("X-Forwarded-For", "203.0.113.11"))).Code);   // un altro cliente
        Assert.Equal(400, (await LoginAsync(system.Client, ("X-Forwarded-For", "198.51.100.7"))).Code);
    }

    [Fact]
    public async Task TheClientAddress_IsTheRightmostUntrustedHop_NotAnyOfTheLeftOnes()
    {
        // X-Forwarded-For: <qualunque cosa scelta dal cliente>, <indirizzo vero aggiunto dal proxy fidato>.
        await using var system = AccountsHarness.Start(db, nats, DefaultLimit);
        for (var i = 0; i < 10; i++)
        {
            await LoginAsync(system.Client, ("X-Forwarded-For", $"198.51.100.{i + 1}, 203.0.113.50"));
        }

        var reply = await LoginAsync(system.Client, ("X-Forwarded-For", "198.51.100.200, 203.0.113.50"));

        Assert.Equal(429, reply.Code);   // inventare gli hop a sinistra non crea nuove partizioni
    }

    [Fact]
    public async Task AnUntrustedSender_CannotEvadeTheLimit_ByForgingForwardedFor()
    {
        await using var system = AccountsHarness.Start(db, nats, DefaultLimit);
        var untrusted = (TestRemoteAddressStartupFilter.Header, "192.0.2.77");   // non e' il gateway
        for (var i = 0; i < 10; i++)
        {
            await LoginAsync(system.Client, untrusted, ("X-Forwarded-For", $"203.0.113.{i + 1}"));
        }

        var reply = await LoginAsync(system.Client, untrusted, ("X-Forwarded-For", "203.0.113.250"));

        Assert.Equal(429, reply.Code);   // il limite vale per l'indirizzo reale 192.0.2.77, l'intestazione e' ignorata
    }

    [Fact]
    public async Task WithoutForwardedFor_TheTrustedProxyItselfIsThePartition()
    {
        await using var system = AccountsHarness.Start(db, nats, DefaultLimit);
        for (var i = 0; i < 10; i++)
        {
            await LoginAsync(system.Client);
        }

        Assert.Equal(429, (await LoginAsync(system.Client)).Code);
        Assert.Equal(400, (await LoginAsync(system.Client, (TestRemoteAddressStartupFilter.Header, "192.0.2.1"))).Code);   // un altro mittente
    }

    [Fact]
    public async Task IPv6Clients_ShareTheLimitWithinTheirSlash64_ButNotAcrossNetworks()
    {
        await using var system = AccountsHarness.Start(db, nats, DefaultLimit);
        for (var i = 0; i < 10; i++)
        {
            await LoginAsync(system.Client, ("X-Forwarded-For", $"2001:db8:1:2::{i + 1:x}"));   // 10 indirizzi della stessa /64
        }

        Assert.Equal(429, (await LoginAsync(system.Client, ("X-Forwarded-For", "2001:db8:1:2:ffff::1"))).Code);
        Assert.Equal(400, (await LoginAsync(system.Client, ("X-Forwarded-For", "2001:db8:1:3::1"))).Code);
    }

    [Fact]
    public async Task TheLimit_ComesFromConfiguration()
    {
        await using var system = AccountsHarness.Start(
            db, nats, new Dictionary<string, string?> { ["Identity:RateLimit:PermitPerMinute"] = "3" });

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(400, (await LoginAsync(system.Client)).Code);
        }

        Assert.Equal(429, (await LoginAsync(system.Client)).Code);
    }

    [Fact]
    public async Task TheWindowIsOneMinute_TheRetryAfterNeverExceedsIt()
    {
        await using var system = AccountsHarness.Start(db, nats, DefaultLimit);
        for (var i = 0; i < 10; i++)
        {
            await LoginAsync(system.Client);
        }

        var reply = await LoginAsync(system.Client);

        Assert.True(int.Parse(reply.Header("Retry-After")!, System.Globalization.CultureInfo.InvariantCulture) <= 60);
    }

    // ------------------------------------------------------------------------------------------ password e credenziali

    private static Task<Reply> ChangePasswordAsync(AccountClient client, params (string Name, string Value)[] headers) =>
        client.PostAsync("/account/password", new { currentPassword = "x", newPassword = "corta" }, headers);

    private static Task<Reply> AddCredentialsAsync(AccountClient client, params (string Name, string Value)[] headers) =>
        client.PostAsync("/account/credentials", new { email = Unique.Email(), password = "corta" }, headers);

    [Fact]
    public async Task ChangePassword_IsLimitedPerAddress_WithItsOwnCounter()
    {
        await using var system = AccountsHarness.Start(
            db, nats, new Dictionary<string, string?> { ["Identity:RateLimit:PermitPerMinute"] = "3" });
        await system.RegisterAsync();

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(400, (await ChangePasswordAsync(system.Client)).Code);   // consumate, non respinte
        }

        var reply = await ChangePasswordAsync(system.Client);
        Assert.Equal(429, reply.Code);
        Assert.Equal("urn:metrica:problem:rate-limited", reply.ProblemType);
        Assert.NotNull(reply.Header("Retry-After"));
        Assert.Equal(400, (await ChangePasswordAsync(system.Client, ("X-Forwarded-For", "203.0.113.9"))).Code);   // un altro cliente
    }

    [Fact]
    public async Task ChangePasswordAndCredentials_ShareOneCounter_ButNotTheLoginOrRegisterOnes()
    {
        await using var system = AccountsHarness.Start(
            db, nats, new Dictionary<string, string?> { ["Identity:RateLimit:PermitPerMinute"] = "3" });
        await system.RegisterAsync();

        Assert.Equal(400, (await ChangePasswordAsync(system.Client)).Code);
        Assert.Equal(409, (await AddCredentialsAsync(system.Client)).Code);   // l'account ha gia' una password: consumata, non respinta
        Assert.Equal(400, (await ChangePasswordAsync(system.Client)).Code);

        Assert.Equal(429, (await AddCredentialsAsync(system.Client)).Code);       // il terzo contatore e' esaurito...
        Assert.Equal(429, (await ChangePasswordAsync(system.Client)).Code);
        Assert.Equal(400, (await LoginAsync(system.Client)).Code);                // ...accesso e registrazione no
        Assert.Equal(201, (await RegisterAsync(system.Client.NewSession())).Code);
    }

    [Fact]
    public async Task ARejectedPasswordChange_DoesNotReachTheHandler_NoHashIsSpent()
    {
        await using var system = AccountsHarness.Start(
            db, nats, new Dictionary<string, string?> { ["Identity:RateLimit:PermitPerMinute"] = "2" });
        var account = await system.RegisterAsync();
        for (var i = 0; i < 2; i++)
        {
            await ChangePasswordAsync(system.Client);
        }

        var verifies = system.Hasher.Verifies;
        var hashes = system.Hasher.Hashes;
        var reply = await system.Client.PostAsync("/account/password", new { currentPassword = account.Password, newPassword = Unique.Password() });

        Assert.Equal(429, reply.Code);
        Assert.Equal(verifies, system.Hasher.Verifies);
        Assert.Equal(hashes, system.Hasher.Hashes);
        Assert.Empty(system.Revocations.Calls);   // la password non e' cambiata
        Assert.Equal(200, (await system.Client.GetAsync("/account/me")).Code);
    }
}
