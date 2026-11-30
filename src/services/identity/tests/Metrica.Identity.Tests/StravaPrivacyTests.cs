using System.Web;
using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// Privacy dei token e dei segreti di Strava (REQ-012, REQ-026, REQ-027; AC-013): nessun endpoint li restituisce, nessun log
/// a livello Trace contiene token, <c>code</c>, <c>state</c>, secret o email, nessun evento li riporta.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Strava")]
public sealed class StravaPrivacyTests(TimescaleFixture db, NatsFixture nats)
{
    [Fact]
    public async Task EveryFlow_LeavesNoTokenCodeStateSecretOrEmailInTheLogs_NorInAnyResponse()
    {
        var one = TestStravaServer.NewAthlete();
        var two = TestStravaServer.NewAthlete();
        var three = TestStravaServer.NewAthlete();
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: one);
        var browsers = new List<StravaBrowser>();
        var flows = new List<StravaFlow>();

        // 1) Registrazione con Strava e `me`.
        var (_, signedIn, flow) = await system.SignInAsync();
        browsers.Add(signedIn);
        flows.Add(flow);

        // 2) Collegamento da un account con email e password; poi scollegamento.
        system.Strava.NextAthlete = two;
        var (account, linker) = await system.RegisterWithBrowserAsync();
        browsers.Add(linker);
        flows.Add(await system.RunAsync(linker, "/external/strava/link"));
        await linker.GetAsync("/account/me");
        await linker.DeleteAsync("/external/strava");

        // 3) Collegamento di un atleta gia' di un altro (409), consenso negato, state sbagliato, 429, 500, irraggiungibile.
        var (_, other) = await system.RegisterWithBrowserAsync();
        browsers.Add(other);
        system.Strava.NextAthlete = one;
        flows.Add(await system.RunAsync(other, "/external/strava/link"));

        system.Strava.NextAthlete = three;
        foreach (var authorize in new[] { StravaAuthorizeBehavior.Deny, StravaAuthorizeBehavior.WrongState, StravaAuthorizeBehavior.MissingState })
        {
            system.Strava.AuthorizeBehavior = authorize;
            var browser = system.NewBrowser();
            browsers.Add(browser);
            flows.Add(await system.RunAsync(browser, "/external/strava/start"));
        }

        system.Strava.AuthorizeBehavior = StravaAuthorizeBehavior.Approve;
        foreach (var token in new[] { StravaTokenBehavior.TooManyRequests, StravaTokenBehavior.ServerError, StravaTokenBehavior.AbortConnection, StravaTokenBehavior.InvalidBody })
        {
            system.Strava.TokenBehavior = token;
            var browser = system.NewBrowser();
            browsers.Add(browser);
            flows.Add(await system.RunAsync(browser, "/external/strava/start"));
        }

        system.Strava.TokenBehavior = StravaTokenBehavior.Normal;
        var garbage = system.NewBrowser();
        browsers.Add(garbage);
        await garbage.GetAsync("/external/strava/callback?code=codice-inventato-123&state=stato-inventato-456");

        // I valori da cercare: token e identificativi che il test conosce, codici e state realmente scambiati.
        var secrets = new List<string>
        {
            one.AccessToken, one.RefreshToken, two.AccessToken, two.RefreshToken, three.AccessToken, three.RefreshToken,
            StravaSystem.ClientSecret, account.Email, "codice-inventato-123", "stato-inventato-456",
        };
        secrets.AddRange(system.Strava.AuthorizeRequests.Select(r => r["state"]));
        foreach (var url in flows.Select(f => f.CallbackUrl).OfType<string>())
        {
            var query = HttpUtility.ParseQueryString(new Uri(url).Query);
            secrets.AddRange(new[] { query["code"], query["state"] }.OfType<string>());
        }

        Assert.All(secrets, secret => Assert.False(string.IsNullOrEmpty(secret)));

        var logText = string.Join('\n', system.Logs.AllText);
        Assert.NotEmpty(system.Logs.Entries);
        foreach (var secret in secrets.Distinct())
        {
            Assert.DoesNotContain(secret, logText, StringComparison.OrdinalIgnoreCase);
        }

        // Nessuna risposta di identity (corpo o intestazioni, compresi i redirect e i cookie) riporta token o secret. I code e
        // gli state viaggiano per forza negli indirizzi dei redirect, ma mai nel corpo.
        foreach (var reply in browsers.SelectMany(b => b.History))
        {
            var visible = reply.Body + "\n" + string.Join('\n', reply.Headers.Select(h => h.Value));
            foreach (var secret in new[] { one.AccessToken, one.RefreshToken, two.AccessToken, two.RefreshToken, three.AccessToken, three.RefreshToken, StravaSystem.ClientSecret })
            {
                Assert.DoesNotContain(secret, visible, StringComparison.Ordinal);
            }
        }

        // Il gestore OAuth non scrive sotto Warning (il suo Debug riporterebbe indirizzo di consenso con state e Set-Cookie).
        Assert.All(
            system.Logs.Entries.Where(e => e.Category.Contains("StravaOAuthHandler", StringComparison.Ordinal)),
            e => Assert.True(e.Level >= Microsoft.Extensions.Logging.LogLevel.Warning, $"{e.Category} a {e.Level}"));
        Assert.DoesNotContain(
            system.Logs.Entries,
            e => e.Category.StartsWith("Metrica.Identity.StravaOAuthHandler", StringComparison.Ordinal));

        // Nessun errore inatteso durante tutti questi flussi.
        Assert.DoesNotContain(system.Logs.Entries, e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Error);
    }

    [Fact]
    public async Task TheAuthorizeRedirect_CarriesNoSecret_AndTheStateIsOpaque()
    {
        var athlete = TestStravaServer.NewAthlete("Mario", "Rossi");
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);

        var start = await system.NewBrowser().GetAsync("/external/strava/start?returnUrl=%2Fsegreto-percorso");

        var location = start.Header("Location")!;
        Assert.DoesNotContain(StravaSystem.ClientSecret, location, StringComparison.Ordinal);
        var state = HttpUtility.ParseQueryString(new Uri(location).Query)["state"]!;
        Assert.DoesNotContain("segreto-percorso", state, StringComparison.Ordinal);   // lo state e' cifrato: non riporta il returnUrl
    }

    [Fact]
    public async Task Events_OfTheStravaFlows_CarryNoPersonalDataAndNoToken()
    {
        var athlete = TestStravaServer.NewAthlete("Nome", "Cognome");
        await using var system = await StravaSystem.StartAsync(db, nats, athlete: athlete);
        var (userId, _, _) = await system.SignInAsync();

        var payloads = (await AccountsDb.OutboxOfUserAsync(system.AdminConnectionString, userId)).Select(e => e.Payload).ToList();

        Assert.NotEmpty(payloads);
        foreach (var payload in payloads)
        {
            Assert.DoesNotContain("Nome", payload, StringComparison.Ordinal);
            Assert.DoesNotContain("Cognome", payload, StringComparison.Ordinal);
            Assert.DoesNotContain(athlete.AccessToken, payload, StringComparison.Ordinal);
            Assert.DoesNotContain(athlete.RefreshToken, payload, StringComparison.Ordinal);
            Assert.DoesNotContain(athlete.AthleteId.ToString(), payload, StringComparison.Ordinal);
        }
    }
}
