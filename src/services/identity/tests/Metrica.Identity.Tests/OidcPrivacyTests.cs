using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// REQ-026: nessun log di codici, token, verificatori PKCE, <c>state</c> o segreti del client, nemmeno nei percorsi di errore
/// (riuso, segreto errato, token inesistente). La cattura e' a livello Trace; valgono le regole di categoria del servizio.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Oidc")]
public sealed class OidcPrivacyTests(TimescaleFixture db, NatsFixture nats)
{
    [Fact]
    public async Task Logs_AfterEveryOidcFlow_ContainNoCodeTokenVerifierStateOrSecret()
    {
        await using var system = AccountsHarness.Start(
            db, nats, new Dictionary<string, string?> { ["Identity:Tokens:ReuseLeewaySeconds"] = "0" }, realTokenRevocation: true);
        var session = system.Client.NewSession();
        var anonymous = system.Client.NewSession();
        var account = await system.RegisterAsync(session);
        var secrets = new List<string> { OidcTestValues.ClientSecret, account.Password };

        // Accesso, rinnovo, riuso (revoca della catena), revoca, uscita: tutto con valori riconoscibili.
        var state = "stato-riservato-" + Guid.NewGuid().ToString("N");
        var pkce = Pkce.New();
        var authorize = await OidcFlow.AuthorizeAsync(session, pkce, state);
        var code = OidcFlow.LocationParameter(authorize, "code")!;
        secrets.AddRange([state, pkce.Verifier, pkce.Challenge, code]);

        var first = OidcFlow.ParseTokens(await OidcFlow.ExchangeAsync(anonymous, code, pkce.Verifier));
        var second = OidcFlow.ParseTokens(await OidcFlow.RefreshAsync(anonymous, first.RefreshToken));
        secrets.AddRange([first.AccessToken, first.RefreshToken, first.IdToken, second.AccessToken, second.RefreshToken, second.IdToken]);

        await OidcFlow.RefreshAsync(anonymous, first.RefreshToken);                                       // riuso
        await OidcFlow.ExchangeAsync(anonymous, code, pkce.Verifier);                                      // codice gia' usato
        await OidcFlow.ExchangeAsync(anonymous, code, pkce.Verifier, clientSecret: "segreto-sbagliato-0123456789");
        await OidcFlow.RefreshAsync(anonymous, "token-inventato-" + Guid.NewGuid().ToString("N"));
        await OidcFlow.RevokeAsync(anonymous, second.RefreshToken);
        await session.GetAsync(
            "/connect/logout?id_token_hint=" + first.IdToken + "&post_logout_redirect_uri=" + Uri.EscapeDataString(OidcTestValues.PostLogoutUri));

        var text = string.Join('\n', system.Logs.AllText);
        Assert.NotEmpty(system.Logs.Entries);
        foreach (var secret in secrets)
        {
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        }

        // Nemmeno le parti dei JWT (intestazione, corpo, firma) o l'email dell'utente.
        foreach (var jwt in new[] { first.AccessToken, first.IdToken })
        {
            Assert.All(jwt.Split('.'), part => Assert.DoesNotContain(part, text, StringComparison.Ordinal));
        }

        Assert.DoesNotContain(account.Email, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Logging_TheOidcAndAuthenticationCategories_AreNotEmittedBelowWarning()
    {
        await using var system = AccountsHarness.Start(db, nats, realTokenRevocation: true);
        var factory = system.Host.Services.GetRequiredService<ILoggerFactory>();

        foreach (var category in new[] { "OpenIddict.Server.OpenIddictServerDispatcher", "OpenIddict.Server.AspNetCore.OpenIddictServerAspNetCoreHandler", "Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationHandler" })
        {
            Assert.False(factory.CreateLogger(category).IsEnabled(LogLevel.Information), $"{category} a Information");
            Assert.False(factory.CreateLogger(category).IsEnabled(LogLevel.Debug), $"{category} a Debug");
        }
    }
}
