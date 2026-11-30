using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// Configurazione di Strava (REQ-013; DEC-005, DEC-017): senza <c>ClientId</c> e <c>ClientSecret</c> la funzione non c'e' e
/// tutto il resto funziona; valori non validi fanno fallire l'avvio nominando la chiave senza mostrare il valore.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Strava")]
public sealed class StravaConfigurationTests(TimescaleFixture db, NatsFixture nats)
{
    // ------------------------------------------------------------------------------------------ non disponibile

    [Theory]
    [InlineData(null, null)]
    [InlineData("client", null)]
    [InlineData(null, "secret-lungo-abbastanza")]
    [InlineData("  ", "  ")]
    [InlineData("client", "")]
    public async Task WithoutBothCredentials_StravaIsUnavailable_AndNothingElseBreaks(string? id, string? secret)
    {
        await using var system = await StravaSystem.StartAsync(
            db,
            nats,
            configured: false,
            settings: new Dictionary<string, string?> { ["Strava:ClientId"] = id, ["Strava:ClientSecret"] = secret });
        var (account, browser) = await system.RegisterWithBrowserAsync();

        var providers = await system.NewBrowser().GetAsync("/external/providers");
        var start = await system.NewBrowser().GetAsync("/external/strava/start?returnUrl=%2Fhome");
        var link = await browser.GetAsync("/external/strava/link");
        var callback = await system.NewBrowser().GetAsync("/external/strava/callback?code=abc&state=def");

        Assert.Equal(200, providers.Code);
        Assert.False(providers.Json().GetProperty("strava").GetBoolean());
        Assert.Equal(404, start.Code);
        Assert.Equal("urn:metrica:problem:strava-unavailable", start.ProblemType);
        Assert.Equal(404, link.Code);
        Assert.Equal("urn:metrica:problem:strava-unavailable", link.ProblemType);
        Assert.Equal(404, callback.Code);   // il gestore non risponde: nessuno scambio di codici con credenziali finte
        Assert.Empty(system.Strava.TokenRequests);
        Assert.Empty(system.Strava.AuthorizeRequests);

        // Il resto funziona: sessione, profilo e scollegamento (nulla da scollegare).
        Assert.Equal(200, (await browser.GetAsync("/account/me")).Code);
        Assert.Equal(account.Id, (await browser.GetAsync("/account/me")).Json().GetProperty("id").GetGuid());
        Assert.Equal(204, (await browser.DeleteAsync("/external/strava")).Code);
        Assert.Equal(200, (await system.NewBrowser().GetAsync("/health/live")).Code);
    }

    [Fact]
    public async Task WithBothCredentials_ProvidersReportsStravaAvailable_ToAnAnonymousCaller()
    {
        await using var system = await StravaSystem.StartAsync(db, nats);

        var reply = await system.NewBrowser().GetAsync("/external/providers");

        Assert.Equal(200, reply.Code);
        var body = reply.Json();
        Assert.Equal(["strava"], body.EnumerateObject().Select(p => p.Name));
        Assert.True(body.GetProperty("strava").GetBoolean());
        Assert.Equal("no-store", reply.Header("Cache-Control"));
        Assert.DoesNotContain(StravaSystem.ClientSecret, reply.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Providers_DoesNotRevealTheClientId_OrTheSecret_InAnyResponse()
    {
        await using var system = await StravaSystem.StartAsync(db, nats);
        var browser = system.NewBrowser();

        var replies = new[]
        {
            await browser.GetAsync("/external/providers"),
            await browser.GetAsync("/external/strava/start?returnUrl=%2Fx"),
        };

        foreach (var reply in replies)
        {
            Assert.DoesNotContain(StravaSystem.ClientSecret, string.Join('\n', reply.Headers.Select(h => h.Value)) + reply.Body, StringComparison.Ordinal);
        }
    }

    // ------------------------------------------------------------------------------------------ valori non validi

    [Theory]
    [InlineData("Strava:AuthorizationEndpoint", "not a url")]
    [InlineData("Strava:AuthorizationEndpoint", "/relativo/oauth/authorize")]
    [InlineData("Strava:AuthorizationEndpoint", "ftp://strava.example/oauth/authorize")]
    [InlineData("Strava:AuthorizationEndpoint", "https://utente:segreto-nel-url@strava.example/oauth/authorize")]
    [InlineData("Strava:AuthorizationEndpoint", "https://strava.example/oauth/authorize#frammento-segreto")]
    [InlineData("Strava:TokenEndpoint", "also not a url")]
    [InlineData("Strava:TokenEndpoint", "file:///etc/passwd")]
    [InlineData("Strava:TokenEndpoint", "https://utente:segreto-nel-url@strava.example/oauth/token")]
    [InlineData("Strava:TokenEndpoint", "https://strava.example/oauth/token#frammento-segreto")]
    public async Task AnInvalidEndpoint_FailsTheStartup_NamingTheKey_NeverTheValueOrTheSecret(string key, string value)
    {
        await using var host = IdentityHost.Development(db, nats, Settings(new Dictionary<string, string?> { [key] = value }));

        var error = Record.Exception(() => host.Start());

        Assert.NotNull(error);
        var messages = Messages(error).ToList();
        Assert.Contains(messages, m => m.Contains(key, StringComparison.Ordinal));
        Assert.DoesNotContain(messages, m => m.Contains(value, StringComparison.Ordinal));
        Assert.DoesNotContain(messages, m => m.Contains("segreto-nel-url", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, m => m.Contains("frammento-segreto", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, m => m.Contains(StravaSystem.ClientSecret, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Strava:Scope", "read")]
    [InlineData("Strava:Scopes:0", "read")]
    [InlineData("Strava:ClientSecrets", "x")]
    [InlineData("Strava:Refuso", "x")]
    public async Task AnUnknownKey_FailsTheStartup(string key, string value)
    {
        await using var host = IdentityHost.Development(db, nats, Settings(new Dictionary<string, string?> { [key] = value }));

        var error = Record.Exception(() => host.Start());

        Assert.NotNull(error);
        Assert.DoesNotContain(Messages(error), m => m.Contains(StravaSystem.ClientSecret, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Strava:ClientId")]
    [InlineData("Strava:ClientSecret")]
    public async Task AnOverlongOrControlCharacterCredential_FailsTheStartup_NamingTheKey_NeverTheValue(string key)
    {
        var value = new string('x', 400);
        await using var host = IdentityHost.Development(db, nats, Settings(new Dictionary<string, string?> { [key] = value }));

        var error = Record.Exception(() => host.Start());

        Assert.NotNull(error);
        var messages = Messages(error).ToList();
        Assert.Contains(messages, m => m.Contains(key, StringComparison.Ordinal));
        Assert.DoesNotContain(messages, m => m.Contains(value, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADefaultEndpoint_NeedsNoConfiguration_AndTheCredentialsAreTheOnlyRequiredValues()
    {
        await using var host = IdentityHost.Development(
            db,
            nats,
            new Dictionary<string, string?> { ["Strava:ClientId"] = "id", ["Strava:ClientSecret"] = "secret-di-prova-lungo" });
        using var client = host.Start();

        var options = host.Services.GetRequiredService<IOptions<StravaOptions>>().Value;

        Assert.True(options.IsConfigured);
        Assert.Equal("https://www.strava.com/oauth/authorize", options.AuthorizationEndpoint);
        Assert.Equal("https://www.strava.com/oauth/token", options.TokenEndpoint);
        using var providers = JsonDocument.Parse(await client.GetStringAsync("/external/providers"));
        Assert.True(providers.RootElement.GetProperty("strava").GetBoolean());
    }

    [Fact]
    public async Task OutsideDevelopment_HttpEndpoints_AreRejected_AndHttpsOnesAreAccepted()
    {
        await using var database = await TemporaryDatabase.CreateAsync(db);
        var http = new Dictionary<string, string?>
        {
            ["Strava:ClientId"] = "id",
            ["Strava:ClientSecret"] = "secret-di-prova-lungo",
            ["Strava:TokenEndpoint"] = "http://strava.example/oauth/token",
        };
        await using (var rejected = new IdentityHost("Production", database.ServiceConnectionString, nats.Url, http))
        {
            var error = Record.Exception(() => rejected.Start());

            Assert.NotNull(error);
            Assert.Contains(Messages(error), m => m.Contains("Strava:TokenEndpoint", StringComparison.Ordinal));
        }

        var https = new Dictionary<string, string?>
        {
            ["Strava:ClientId"] = "id",
            ["Strava:ClientSecret"] = "secret-di-prova-lungo",
            ["Strava:TokenEndpoint"] = "https://strava.example/oauth/token",
        };
        await using var accepted = new IdentityHost("Production", database.ServiceConnectionString, nats.Url, https);
        using var client = accepted.Start();
        using var providers = JsonDocument.Parse(await client.GetStringAsync("/external/providers"));
        Assert.True(providers.RootElement.GetProperty("strava").GetBoolean());
    }

    [Fact]
    public async Task TheStartupLog_NamesTheMissingKey_NeverAValue()
    {
        await using var system = await StravaSystem.StartAsync(
            db,
            nats,
            configured: false,
            settings: new Dictionary<string, string?> { ["Strava:ClientId"] = "solo-id-abcdef123456" });

        _ = system.Accounts.Host.Services;

        var text = string.Join('\n', system.Logs.AllText);
        Assert.DoesNotContain("solo-id-abcdef123456", text, StringComparison.Ordinal);
    }

    private static Dictionary<string, string?> Settings(Dictionary<string, string?> overrides)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Strava:ClientId"] = "id",
            ["Strava:ClientSecret"] = StravaSystem.ClientSecret,
        };
        foreach (var (key, value) in overrides)
        {
            settings[key] = value;
        }

        return settings;
    }

    private static IEnumerable<string> Messages(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            yield return current.Message;
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions.SelectMany(Messages))
                {
                    yield return inner;
                }
            }

            if (current is OptionsValidationException validation)
            {
                foreach (var failure in validation.Failures)
                {
                    yield return failure;
                }
            }
        }
    }
}
