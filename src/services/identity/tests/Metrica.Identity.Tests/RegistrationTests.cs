using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Metrica.Contracts;
using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// <c>POST /account/register</c> (REQ-002, REQ-003, REQ-024, REQ-027; AC-001, AC-013): creazione e primo accesso, email
/// normalizzata e unica (anche in concorrenza), regole della password, validazione, richieste malformate, evento
/// <c>UserRegistered</c> nella stessa transazione e senza dati personali.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Accounts")]
public sealed class RegistrationTests(TimescaleFixture db, NatsFixture nats)
{
    // ------------------------------------------------------------------------------------------ creazione e primo accesso

    [Fact]
    public async Task Register_CreatesTheAccount_SignsIn_AndReturnsIt()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var email = Unique.Email();
        var password = Unique.Password();

        var reply = await system.Client.PostAsync(
            "/account/register",
            new { email = $"  {email.ToUpperInvariant()}  ", password, displayName = "  Ada Lovelace  " });

        Assert.Equal(201, reply.Code);
        var body = reply.Json();
        var id = body.GetProperty("id").GetGuid();
        Assert.NotEqual(Guid.Empty, id);
        Assert.Equal("Ada Lovelace", body.GetProperty("displayName").GetString());      // spazi tagliati
        Assert.Equal(email, body.GetProperty("email").GetString());                      // salvata normalizzata: senza spazi e in minuscolo
        Assert.True(body.GetProperty("hasPassword").GetBoolean());
        Assert.False(body.GetProperty("stravaLinked").GetBoolean());

        // Primo accesso: il cookie e' gia' nel client e `me` risponde con lo stesso account.
        Assert.NotNull(system.Client.Cookie);
        var me = await system.Client.GetAsync("/account/me");
        Assert.Equal(200, me.Code);
        Assert.Equal(id, me.Json().GetProperty("id").GetGuid());

        // Database: id utente come user_name (DEC-013), email normalizzata, hash che NON e' la password (AC-001).
        var row = await system.UserAsync(id);
        Assert.Equal(id.ToString("D"), row.UserName);
        Assert.Equal(email, row.Email);
        Assert.Equal(email.ToUpperInvariant(), row.NormalizedEmail);
        Assert.Equal("Ada Lovelace", row.DisplayName);
        Assert.NotNull(row.PasswordHash);
        Assert.NotEqual(password, row.PasswordHash);
        Assert.DoesNotContain(password, row.PasswordHash);
        Assert.True(row.LockoutEnabled);
        Assert.Equal(0, row.AccessFailedCount);
    }

    [Fact]
    public async Task Register_StampsTheCreationTimeWithTheApplicationClock()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2031, 5, 6, 7, 8, 9, TimeSpan.Zero));
        await using var system = AccountsHarness.Start(db, nats, time: time);

        var account = await system.RegisterAsync();

        Assert.Equal(time.GetUtcNow(), (await system.UserAsync(account.Id)).CreatedAt);
    }

    [Fact]
    public async Task Register_TheNewAccountCanLogInAgainFromAnotherSession()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();
        var other = system.Client.NewSession();

        var login = await other.PostAsync("/account/login", new { email = account.Email, password = account.Password });

        Assert.Equal(204, login.Code);
        Assert.Equal(account.Id, (await other.GetAsync("/account/me")).Json().GetProperty("id").GetGuid());
    }

    // ------------------------------------------------------------------------------------------ email duplicata

    [Theory]
    [InlineData("same")]
    [InlineData("upper")]
    [InlineData("spaces")]
    [InlineData("mixed")]
    public async Task Register_ADuplicateEmail_IsAnExplicit409_AndCreatesNothing(string variant)
    {
        await using var system = AccountsHarness.Start(db, nats);
        var first = await system.RegisterAsync();
        var duplicate = variant switch
        {
            "same" => first.Email,
            "upper" => first.Email.ToUpperInvariant(),
            "spaces" => $"   {first.Email}\t ",
            _ => first.Email[..3].ToUpperInvariant() + first.Email[3..],
        };

        var reply = await system.Client.NewSession().PostAsync(
            "/account/register",
            new { email = duplicate, password = Unique.Password(), displayName = "Secondo" });

        Assert.Equal(409, reply.Code);
        Assert.Equal("urn:metrica:problem:email-in-use", reply.ProblemType);
        Assert.Equal("application/problem+json", reply.Header("Content-Type")?.Split(';')[0]);
        Assert.DoesNotContain(first.Email, reply.Body, StringComparison.OrdinalIgnoreCase);   // l'errore non riporta l'input
        Assert.Empty(reply.SetCookies);                                                        // nessuna sessione
        Assert.Equal(1, await AccountsDb.CountUsersByEmailAsync(system.AdminConnectionString, first.Email));
    }

    [Fact]
    public async Task Register_ConcurrentRequestsWithTheSameEmail_OnlyOneSucceeds_TheOthersGetEmailInUse()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var email = Unique.Email();

        var replies = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            system.Client.NewSession().PostAsync(
                "/account/register",
                new { email = i % 2 == 0 ? email : email.ToUpperInvariant(), password = Unique.Password(), displayName = $"Concorrente {i}" })));

        Assert.Single(replies, r => r.Code == 201);
        Assert.All(replies.Where(r => r.Code != 201), r =>
        {
            Assert.Equal(409, r.Code);
            Assert.Equal("urn:metrica:problem:email-in-use", r.ProblemType);
        });
        Assert.Equal(1, await AccountsDb.CountUsersByEmailAsync(system.AdminConnectionString, email));

        // Un solo evento per l'unico utente creato; nessuna riga di outbox per i tentativi respinti.
        var winner = replies.Single(r => r.Code == 201).Json().GetProperty("id").GetGuid();
        Assert.Single(await AccountsDb.OutboxOfUserAsync(system.AdminConnectionString, winner));

        // Nessun errore di database nei log e nessuna email: il blocco evita la collisione sull'indice univoco.
        Assert.DoesNotContain(system.Logs.Entries, e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Error);
        Assert.DoesNotContain(system.Logs.AllText, text => text.Contains(email, StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------------------------------ password

    [Theory]
    [InlineData(0, 400)]
    [InlineData(1, 400)]
    [InlineData(11, 400)]
    [InlineData(12, 201)]
    [InlineData(13, 201)]
    [InlineData(127, 201)]
    [InlineData(128, 201)]
    [InlineData(129, 400)]
    [InlineData(2000, 400)]
    public async Task Register_PasswordLength_BetweenTwelveAndOneHundredTwentyEight_IsTheOnlyRule(int length, int expected)
    {
        await using var system = AccountsHarness.Start(db, nats);
        var password = new string('a', length);   // nessuna regola di composizione: tutte uguali, solo minuscole

        var reply = await system.Client.PostAsync(
            "/account/register", new { email = Unique.Email(), password, displayName = Unique.DisplayName() });

        Assert.Equal(expected, reply.Code);
        if (expected == 400)
        {
            Assert.Equal("urn:metrica:problem:weak-password", reply.ProblemType);
            if (length >= 11)
            {
                Assert.DoesNotContain(password, reply.Body, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task Register_AcceptsPasswordsWithoutAnyComposition_SpacesInsideDigitsOnly()
    {
        await using var system = AccountsHarness.Start(db, nats);

        Assert.Equal(201, (await system.Client.PostAsync(
            "/account/register", new { email = Unique.Email(), password = "uno due tre quattro", displayName = "Spazi" })).Code);
        Assert.Equal(201, (await system.Client.NewSession().PostAsync(
            "/account/register", new { email = Unique.Email(), password = "123456789012", displayName = "Cifre" })).Code);
        Assert.Equal(201, (await system.Client.NewSession().PostAsync(
            "/account/register", new { email = Unique.Email(), password = " abcdefghijk ", displayName = "Bordi" })).Code);   // gli spazi ai bordi non si tagliano
    }

    [Fact]
    public async Task Register_AWhitespaceOnlyPassword_IsRejected_AsEmpty()
    {
        await using var system = AccountsHarness.Start(db, nats);

        var reply = await system.Client.PostAsync(
            "/account/register", new { email = Unique.Email(), password = new string(' ', 12), displayName = "Vuota" });

        Assert.Equal(400, reply.Code);
        Assert.Equal("urn:metrica:problem:weak-password", reply.ProblemType);
    }

    [Fact]
    public async Task Register_AMissingPassword_IsWeakPassword()
    {
        await using var system = AccountsHarness.Start(db, nats);

        var reply = await system.Client.PostAsync("/account/register", new { email = Unique.Email(), displayName = "Senza" });

        Assert.Equal(400, reply.Code);
        Assert.Equal("urn:metrica:problem:weak-password", reply.ProblemType);
    }

    [Fact]
    public async Task Register_ATooLongPassword_IsRejectedBeforeAnyHashing()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var before = system.Hasher.Hashes;

        var reply = await system.Client.PostAsync(
            "/account/register",
            new { email = Unique.Email(), password = new string('x', 129), displayName = "Lunga" });

        Assert.Equal(400, reply.Code);
        Assert.Equal(before, system.Hasher.Hashes);   // l'hash lento non si esegue su input di lunghezza arbitraria
    }

    [Fact]
    public async Task Register_ThePasswordIsStoredOnlyAsASaltedSlowHash_NeverInTheResponse()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var password = Unique.Password();

        var account = await system.RegisterAsync(password: password);
        var other = await system.RegisterAsync(client: system.Client.NewSession(), password: password);   // stessa password: hash diversi (sale)

        var first = await system.UserAsync(account.Id);
        var second = await system.UserAsync(other.Id);
        Assert.NotEqual(first.PasswordHash, second.PasswordHash);
        Assert.StartsWith("AQAAAA", first.PasswordHash);   // formato V3 di ASP.NET Core Identity (PBKDF2)
    }

    // ------------------------------------------------------------------------------------------ validazione

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("senza-chiocciola")]
    [InlineData("a@b")]                                   // dominio senza punto
    [InlineData("a b@example.test")]                      // spazio nel mezzo
    [InlineData("@example.test")]
    [InlineData("local@")]
    [InlineData("a@@example.test")]
    [InlineData("a@exam ple.test")]
    [InlineData("a@.example.test")]
    [InlineData("a@example..test")]
    [InlineData("a@-example.test")]
    [InlineData(".a@example.test")]
    [InlineData("a.@example.test")]
    [InlineData("a@example.test.")]
    [InlineData("à@example.test")]                   // caratteri non ASCII: non ammessi
    [InlineData("a\n@example.test")]
    [InlineData("Nome <a@example.test>")]
    public async Task Register_AnInvalidEmail_IsRejected_WithoutEchoingTheInput(string email)
    {
        await using var system = AccountsHarness.Start(db, nats);

        var reply = await system.Client.PostAsync(
            "/account/register", new { email, password = Unique.Password(), displayName = Unique.DisplayName() });

        Assert.Equal(400, reply.Code);
        Assert.Equal("urn:metrica:problem:invalid-email", reply.ProblemType);
        if (email.Trim().Length > 2)
        {
            Assert.DoesNotContain(email.Trim(), reply.Body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Register_ATooLongEmail_IsRejected_AndMissingEmailToo()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var tooLong = new string('a', 250) + "@example.test";   // oltre i 254 caratteri

        var longReply = await system.Client.PostAsync(
            "/account/register", new { email = tooLong, password = Unique.Password(), displayName = Unique.DisplayName() });
        var missing = await system.Client.PostAsync(
            "/account/register", new { password = Unique.Password(), displayName = Unique.DisplayName() });

        Assert.Equal("urn:metrica:problem:invalid-email", longReply.ProblemType);
        Assert.Equal("urn:metrica:problem:invalid-email", missing.ProblemType);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("a", true)]
    [InlineData("Ada", true)]
    [InlineData("  Ada  ", true)]                                          // il taglio degli spazi precede il conteggio
    [InlineData("0123456789012345678901234567890123456789012345678901234567890123", false)]   // 64
    [InlineData("012345678901234567890123456789012345678901234567890123456789", true)]        // 60
    [InlineData("0123456789012345678901234567890123456789012345678901234567890", false)]      // 61
    [InlineData("Ada\nLovelace", false)]                                   // niente caratteri di controllo
    [InlineData("Ada\u0000", false)]
    public async Task Register_DisplayName_IsTrimmedAndBetweenOneAndSixtyCharacters(string displayName, bool valid)
    {
        await using var system = AccountsHarness.Start(db, nats);

        var reply = await system.Client.PostAsync(
            "/account/register", new { email = Unique.Email(), password = Unique.Password(), displayName });

        Assert.Equal(valid ? 201 : 400, reply.Code);
        if (valid)
        {
            Assert.Equal(displayName.Trim(), reply.Json().GetProperty("displayName").GetString());
        }
        else
        {
            Assert.Equal("urn:metrica:problem:invalid-display-name", reply.ProblemType);
        }
    }

    [Fact]
    public async Task Register_AMissingDisplayName_IsInvalidDisplayName()
    {
        await using var system = AccountsHarness.Start(db, nats);

        var reply = await system.Client.PostAsync("/account/register", new { email = Unique.Email(), password = Unique.Password() });

        Assert.Equal(400, reply.Code);
        Assert.Equal("urn:metrica:problem:invalid-display-name", reply.ProblemType);
    }

    [Fact]
    public async Task Register_AnInvalidRequest_CreatesNoUser_AndNoSession()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var email = Unique.Email();

        var reply = await system.Client.PostAsync("/account/register", new { email, password = "corta", displayName = "Ada" });

        Assert.Equal(400, reply.Code);
        Assert.Equal(0, await AccountsDb.CountUsersByEmailAsync(system.AdminConnectionString, email));
        Assert.Empty(reply.SetCookies);
        Assert.Null(system.Client.Cookie);
    }

    // ------------------------------------------------------------------------------------------ richieste malformate

    public static TheoryData<string, string?, string?> MalformedBodies => new()
    {
        { "non e' json", "text/plain", "text/plain" },
        { "{\"email\": ", "application/json", "json troncato" },
        { "", "application/json", "corpo vuoto" },
        { "null", "application/json", "null" },
        { "[1,2,3]", "application/json", "array" },
        { "\"stringa\"", "application/json", "stringa" },
        { "{\"email\": 5, \"password\": \"x\", \"displayName\": \"y\"}", "application/json", "tipo errato" },
        { "{\"email\": \"a@example.test\", \"password\": {\"x\":1}, \"displayName\": \"y\"}", "application/json", "oggetto al posto della stringa" },
        { "{\"displayName\": \"Ada\"}", null, "senza tipo di contenuto" },
        { "{\"displayName\": \"Ada\"}", "application/x-www-form-urlencoded", "form" },
    };

    [Theory]
    [MemberData(nameof(MalformedBodies))]
    public async Task Register_AMalformedRequest_IsA400MalformedRequest_WithoutEchoingTheInput(string body, string? contentType, string? description)
    {
        Assert.NotNull(description);
        await using var system = AccountsHarness.Start(db, nats);

        var reply = await system.Client.RawAsync(HttpMethod.Post, "/account/register", body, contentType);

        Assert.Equal(400, reply.Code);
        Assert.Equal("urn:metrica:problem:malformed-request", reply.ProblemType);
        if (body.Length > 8)
        {
            Assert.DoesNotContain(body.Trim('"'), reply.Body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Register_ABodyOverTheLimit_IsAMalformedRequest_OnRealKestrel()
    {
        // Il tetto del corpo e' applicato da Kestrel (il server di prova non lo applica): host vero su loopback.
        await using var host = IdentityHost.Development(
            db, nats, new Dictionary<string, string?> { ["Kestrel:Endpoints:Http:Url"] = "http://127.0.0.1:0" });
        host.UseKestrel();
        host.StartServer();
        var address = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(30) };
        var body = JsonSerializer.Serialize(new { email = Unique.Email(), password = new string('p', 40_000), displayName = "Ada" });

        using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/account/register", content);

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("urn:metrica:problem:malformed-request", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Register_AGetOnTheEndpoint_IsNotAnAllowedMethod()
    {
        await using var system = AccountsHarness.Start(db, nats);

        Assert.Equal(405, (await system.Client.GetAsync("/account/register")).Code);
    }

    // ------------------------------------------------------------------------------------------ evento UserRegistered (REQ-024)

    [Fact]
    public async Task Register_PublishesUserRegistered_WithOnlyTheExpectedFields_AndNoPersonalData()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2032, 1, 2, 3, 4, 5, TimeSpan.Zero));
        await using var system = AccountsHarness.Start(db, nats, time: time);
        var correlation = Guid.NewGuid();
        var email = Unique.Email();
        var password = Unique.Password();
        var name = "Nome " + Guid.NewGuid().ToString("N");

        var reply = await system.Client.PostAsync(
            "/account/register",
            new { email, password, displayName = name },
            ("X-Correlation-Id", correlation.ToString()));
        Assert.Equal(201, reply.Code);
        var userId = reply.Json().GetProperty("id").GetGuid();

        var (subject, type, payload) = Assert.Single(await AccountsDb.OutboxOfUserAsync(system.AdminConnectionString, userId));
        Assert.Equal(EventNames.UserRegisteredSubject, subject);
        Assert.Equal(EventNames.UserRegistered, type);

        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        Assert.Equal(
            ["correlationId", "data", "id", "occurredAt", "type", "userId", "version"],
            root.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(userId, root.GetProperty("userId").GetGuid());
        Assert.Equal(correlation, root.GetProperty("correlationId").GetGuid());
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.Equal(time.GetUtcNow(), root.GetProperty("occurredAt").GetDateTimeOffset());
        Assert.NotEqual(Guid.Empty, root.GetProperty("id").GetGuid());
        var data = root.GetProperty("data");
        Assert.Equal(["method"], data.EnumerateObject().Select(p => p.Name));
        Assert.Equal(RegistrationMethods.Password, data.GetProperty("method").GetString());

        // Nessun dato personale nel payload: ne' email, ne' nome, ne' password.
        Assert.DoesNotContain(email, payload, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(name, payload, StringComparison.Ordinal);
        Assert.DoesNotContain(password, payload, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Register_TheEventIsPublishedToTheStreamByTheRelay()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();

        await Eventually.AssertAsync(
            async () => (await AccountsDb.ScalarAsync(
                system.AdminConnectionString,
                "SELECT count(*) FROM identity.outbox WHERE published_at IS NOT NULL AND convert_from(payload, 'UTF8')::jsonb ->> 'userId' = @v",
                account.Id.ToString("D"))) is long published && published == 1,
            TimeSpan.FromSeconds(15),
            "il relay deve pubblicare l'evento UserRegistered");
    }

    [Fact]
    public async Task Register_IfTheEventCannotBeWritten_TheAccountIsNotCreated_SameTransaction()
    {
        await using var system = AccountsHarness.Start(db, nats, outbox: new ThrowingOutbox());
        var email = Unique.Email();

        var reply = await system.Client.PostAsync(
            "/account/register", new { email, password = Unique.Password(), displayName = "Atomica" });

        Assert.Equal(500, reply.Code);
        Assert.DoesNotContain(email, reply.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(reply.SetCookies);
        Assert.Equal(0, await AccountsDb.CountUsersByEmailAsync(system.AdminConnectionString, email));   // nessun utente senza il suo evento
        Assert.DoesNotContain(system.Logs.AllText, text => text.Contains(email, StringComparison.OrdinalIgnoreCase));
    }
}
