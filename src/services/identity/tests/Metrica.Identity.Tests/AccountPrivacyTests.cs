using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// REQ-026 e REQ-027 sugli endpoint degli account: nei log (catturati a livello Trace) non compaiono password, email,
/// hash, valore del cookie ne' security stamp; gli errori non riportano l'input; il documento OpenAPI di sviluppo ha
/// <c>operationId</c> e schemi stabili per il web.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Accounts")]
public sealed class AccountPrivacyTests(TimescaleFixture db, NatsFixture nats)
{
    [Fact]
    public async Task Logs_AfterEveryAccountFlow_ContainNoPasswordEmailHashOrCookie()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var email = Unique.Email();
        var password = Unique.Password();
        var newPassword = Unique.Password();
        var wrong = Unique.Password();
        var strava = Unique.Email();
        var stravaPassword = Unique.Password();
        var unknown = Unique.Email();
        var secrets = new List<string> { email, password, newPassword, wrong, strava, stravaPassword, unknown };

        // Registrazione, duplicato, accesso riuscito e fallito, blocco, profilo, cambio password, credenziali.
        var account = await system.RegisterAsync(email: email, password: password, displayName: "Nome Segreto");
        var cookie = system.Client.Cookie!;
        await system.Client.NewSession().PostAsync("/account/register", new { email = email.ToUpperInvariant(), password = wrong, displayName = "x" });
        await system.Client.NewSession().PostAsync("/account/register", new { email = "non-valida", password = wrong, displayName = "x" });
        await system.Client.NewSession().PostAsync("/account/login", new { email = unknown, password = wrong });
        for (var i = 0; i < 6; i++)
        {
            await system.Client.NewSession().PostAsync("/account/login", new { email, password = wrong });
        }

        await AccountsDb.ExecuteAsync(system.AdminConnectionString, "UPDATE identity.users SET lockout_end = NULL, access_failed_count = 0 WHERE id = @id", ("id", account.Id));
        var session = system.Client.NewSession();
        await session.PostAsync("/account/login", new { email, password });
        await session.PutAsync("/account/profile", new { displayName = "Altro Nome Segreto" });
        await session.PostAsync("/account/password", new { currentPassword = wrong, newPassword });
        await session.PostAsync("/account/password", new { currentPassword = password, newPassword });
        var stravaClient = system.Client.NewSession();
        await system.CreateAccountWithoutPasswordAsync(stravaClient);
        await stravaClient.PostAsync("/account/credentials", new { email = strava, password = stravaPassword });
        await stravaClient.PostAsync("/account/credentials", new { email = strava, password = stravaPassword });

        var row = await system.UserAsync(account.Id);
        secrets.Add(row.PasswordHash!);
        secrets.Add(row.SecurityStamp);
        secrets.Add(cookie[(AccountClient.CookieName.Length + 1)..]);
        secrets.Add("Nome Segreto");
        secrets.Add("Altro Nome Segreto");

        Assert.NotEmpty(system.Logs.Entries);
        foreach (var secret in secrets)
        {
            Assert.DoesNotContain(system.Logs.AllText, text => text.Contains(secret, StringComparison.OrdinalIgnoreCase));
        }

        // Nemmeno il local-part dell'email (basta a ricostruirla) ne' un hash PBKDF2 (formato V3: "AQAAAA").
        Assert.DoesNotContain(system.Logs.AllText, text => text.Contains(email.Split('@')[0], StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(system.Logs.AllText, text => text.Contains("AQAAAA", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Logs_AnUnexpectedFailure_RecordsOnlyTheExceptionType_NotTheInput()
    {
        await using var system = AccountsHarness.Start(db, nats, outbox: new ThrowingOutbox());
        var email = Unique.Email();
        var password = Unique.Password();

        var reply = await system.Client.PostAsync("/account/register", new { email, password, displayName = "Guasto" });

        Assert.Equal(500, reply.Code);
        Assert.Equal("urn:metrica:problem:internal-error", reply.ProblemType);
        Assert.DoesNotContain("outbox di prova", reply.Body, StringComparison.Ordinal);       // niente messaggio dell'eccezione
        Assert.DoesNotContain("StackTrace", reply.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(system.Logs.AllText, text => text.Contains(email, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(system.Logs.AllText, text => text.Contains(password, StringComparison.Ordinal));
        Assert.Contains(system.Logs.Entries, e => e.Level == LogLevel.Error && e.Text.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
    }

    [Fact]
    public async Task ErrorResponses_NeverEchoTheSubmittedValues()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();
        var marker = "mk" + Guid.NewGuid().ToString("N")[..6];   // 8 caratteri: come password e' troppo corta, come nome e' valido
        var replies = new List<Reply>
        {
            await system.Client.NewSession().PostAsync("/account/register", new { email = marker, password = marker, displayName = marker }),
            await system.Client.NewSession().PostAsync("/account/register", new { email = $"{marker}@example.test", password = marker, displayName = marker }),
            await system.Client.NewSession().PostAsync("/account/register", new { email = $"{marker}@example.test", password = Unique.Password(), displayName = new string('m', 80) + marker }),
            await system.Client.NewSession().PostAsync("/account/login", new { email = $"{marker}@example.test", password = marker }),
            await system.Client.PutAsync("/account/profile", new { displayName = new string('m', 80) + marker }),
            await system.Client.PostAsync("/account/password", new { currentPassword = marker, newPassword = marker }),
            await system.Client.PostAsync("/account/credentials", new { email = $"{marker}@example.test", password = marker }),
            await system.Client.RawAsync(HttpMethod.Post, "/account/login", "{\"email\": \"" + marker, "application/json"),
        };

        Assert.All(replies, reply =>
        {
            Assert.DoesNotContain(marker, reply.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(reply.Headers, h => h.Value.Contains(marker, StringComparison.Ordinal));
            Assert.StartsWith("urn:metrica:problem:", reply.ProblemType);
        });
        _ = account;
    }

    [Fact]
    public async Task Responses_AreNeverCached_SuccessErrorsAndRejections()
    {
        await using var system = AccountsHarness.Start(db, nats, new Dictionary<string, string?> { ["Identity:RateLimit:PermitPerMinute"] = "2" });
        var account = await system.RegisterAsync();
        var replies = new List<Reply>
        {
            await system.Client.GetAsync("/account/me"),                                                                  // 200 con dati personali
            await system.Client.NewSession().GetAsync("/account/me"),                                                     // 401
            await system.Client.NewSession().PostAsync("/account/login", new { email = account.Email, password = "x" }), // 400
            await system.Client.NewSession().PostAsync("/account/login", new { email = account.Email, password = account.Password }),   // 204
            await system.Client.NewSession().PostAsync("/account/login", new { email = account.Email, password = "x" }), // 429
        };

        Assert.Equal([200, 401, 400, 204, 429], replies.Select(r => r.Code));
        Assert.All(replies, r => Assert.Equal("no-store", r.Header("Cache-Control")));
    }

    [Fact]
    public async Task ProblemDetails_HaveATypeTitleStatusAndDetail_ButNoStackOrInstanceOfTheInput()
    {
        await using var system = AccountsHarness.Start(db, nats);

        var reply = await system.Client.PostAsync("/account/login", new { email = Unique.Email(), password = Unique.Password() });

        var body = reply.Json();
        Assert.Equal("urn:metrica:problem:invalid-credentials", body.GetProperty("type").GetString());
        Assert.Equal(400, body.GetProperty("status").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("title").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("detail").GetString()));
        Assert.False(body.TryGetProperty("exception", out _));
        Assert.False(body.TryGetProperty("errors", out _));
    }

    [Fact]
    public async Task Logging_TheCategoriesThatMayCarryAnInputAreNotEmittedBelowWarning()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var factory = system.Host.Services.GetRequiredService<ILoggerFactory>();

        // REQ-026: i componenti di autenticazione a Information/Debug registrano richieste con valori sensibili.
        Assert.False(factory.CreateLogger("Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationHandler").IsEnabled(LogLevel.Information));
        Assert.False(factory.CreateLogger("Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationHandler").IsEnabled(LogLevel.Debug));
    }

    // ------------------------------------------------------------------------------------------ OpenAPI (web, T12)

    [Fact]
    public async Task OpenApi_HasStableOperationIdsAndSchemas_ForTheAccountEndpoints()
    {
        await using var system = AccountsHarness.Start(db, nats);

        var reply = await system.Client.GetAsync("/openapi/v1.json");

        Assert.Equal(200, reply.Code);
        var document = reply.Json();
        var operations = document.GetProperty("paths").EnumerateObject()
            .SelectMany(path => path.Value.EnumerateObject()
                .Where(method => method.Value.ValueKind == JsonValueKind.Object && method.Value.TryGetProperty("operationId", out _))
                .Select(method => (Path: path.Name, Method: method.Name.ToUpperInvariant(), Id: method.Value.GetProperty("operationId").GetString())))
            .Where(o => o.Path.StartsWith("/account/", StringComparison.Ordinal))
            .OrderBy(o => o.Path, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(
            [
                ("/account/credentials", "POST", "AddCredentials"),
                ("/account/login", "POST", "LoginAccount"),
                ("/account/logout", "POST", "LogoutAccount"),
                ("/account/me", "GET", "GetCurrentAccount"),
                ("/account/password", "POST", "ChangePassword"),
                ("/account/profile", "PUT", "UpdateProfile"),
                ("/account/register", "POST", "RegisterAccount"),
            ],
            operations);

        var schemas = document.GetProperty("components").GetProperty("schemas").EnumerateObject().Select(p => p.Name).ToHashSet();
        Assert.Superset(
            new HashSet<string> { "RegisterRequest", "LoginRequest", "UpdateProfileRequest", "ChangePasswordRequest", "AddCredentialsRequest", "AccountResponse" },
            schemas);

        // Il documento descrive le risposte tipizzate usate dal web.
        var me = document.GetProperty("paths").GetProperty("/account/me").GetProperty("get").GetProperty("responses");
        Assert.True(me.TryGetProperty("200", out _));
        Assert.True(me.TryGetProperty("401", out _));
        var register = document.GetProperty("paths").GetProperty("/account/register").GetProperty("post").GetProperty("responses");
        foreach (var status in new[] { "201", "400", "409", "429" })
        {
            Assert.True(register.TryGetProperty(status, out _), $"register deve documentare {status}");
        }
    }
}
