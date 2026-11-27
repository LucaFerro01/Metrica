using System.Net;
using System.Text;
using Metrica.Contracts;
using Metrica.IntegrationTests.Support;
using Metrica.TestInfrastructure;

namespace Metrica.IntegrationTests.Scenarios;

/// <summary>
/// AC-008 e AC-009 con i quattro servizi veri e il finto Strava in processo: il browser (<see cref="BrowserSession"/>) passa dal
/// gateway, da identity e dal finto Strava come farebbe il web; i token di Strava si controllano nel database.
/// </summary>
[Collection(E2eCollection.Name)]
[Trait("Category", "Identity")]
public sealed class IdentityStravaTests(TimescaleFixture db, NatsFixture nats)
{
    private static readonly SystemOptions WithStrava = new() { Strava = true, SignInDefaultUser = false };

    private const string DeniedLocation = "/accedi?error=strava-denied";

    [Fact]
    public async Task Ac008_NewAthlete_CreatesAUserWithoutEmailOrPassword_TheSecondSignInIsTheSameUser_AndTheTokensAreNotStoredInClear()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, WithStrava);
        var strava = system.Strava!;
        var athlete = system.NewStravaAthlete("Giulia", "Bianchi");
        strava.NextAthlete = athlete;

        var first = system.NewBrowser();
        var outcome = await first.SignInWithStravaAsync("/attivita");

        // L'accesso arriva fino alla sessione del gateway e riporta alla pagina richiesta.
        Assert.Equal("/attivita", outcome.Last.Location);
        Assert.NotEqual(Guid.Empty, first.UserId);
        var session = await first.SessionAsync();
        Expect.Status(HttpStatusCode.OK, session);
        Assert.Equal("Giulia Bianchi", session.Document.GetProperty("displayName").GetString());
        Expect.Status(HttpStatusCode.OK, await first.GetAsync("/api/activities"));

        // Cio' che identity ha chiesto a Strava: indirizzo di ritorno dall'issuer pubblico, scope fisso, state, client e secret di prova.
        var callback = system.Issuer + "/external/strava/callback";
        var authorize = Assert.Single(strava.AuthorizeRequests);
        Assert.Equal(callback, authorize["redirect_uri"]);
        Assert.Equal("read,activity:read_all", authorize["scope"]);
        Assert.Equal("code", authorize["response_type"]);
        Assert.Equal(EndToEndSystem.StravaClientId, authorize["client_id"]);
        Assert.False(string.IsNullOrEmpty(authorize["state"]));
        var exchange = Assert.Single(strava.TokenRequests);
        Assert.Equal("authorization_code", exchange.Form["grant_type"]);
        Assert.Equal(callback, exchange.Form["redirect_uri"]);
        Assert.Equal(EndToEndSystem.StravaClientSecret, exchange.Form["client_secret"]);

        // Nasce un utente senza email ne' password, con il nome preso da Strava e l'atleta collegato.
        var user = await system.Db.IdentityUserAsync(first.UserId);
        Assert.NotNull(user);
        Assert.Null(user!.Email);
        Assert.Null(user.PasswordHash);
        Assert.Equal("Giulia Bianchi", user.DisplayName);
        Assert.Equal(1L, await system.Db.StravaLoginCountAsync(athlete.AthleteId));
        var connection = await system.Db.StravaConnectionOfAsync(first.UserId);
        Assert.NotNull(connection);
        Assert.Equal(athlete.AthleteId, connection!.AthleteId);
        Assert.Equal("read,activity:read_all", connection.Scope);

        // Token cifrati a riposo: ne' nelle colonne cifrate ne' in nessun'altra riga dello schema, nemmeno in esadecimale.
        Assert.Equal("test", connection.KeyId);
        foreach (var (plain, encrypted) in new[] { (athlete.AccessToken, connection.AccessTokenEnc), (athlete.RefreshToken, connection.RefreshTokenEnc) })
        {
            Assert.True(encrypted.Length > plain.Length, "il valore cifrato non e' piu' lungo del token (manca nonce o tag)");
            Assert.True(encrypted.AsSpan().IndexOf(Encoding.UTF8.GetBytes(plain)) < 0, "un token di Strava e' in chiaro nella colonna cifrata");
            Assert.False(await system.Db.IdentityContainsTextAsync(plain), "un token di Strava e' in chiaro nel database di identity");
        }

        Assert.True(await system.Db.IdentityContainsTextAsync("Giulia Bianchi"), "la ricerca nel database non trova nemmeno un valore che c'e' di sicuro");
        // Controllo anche del ramo esadecimale: il nome di un campo del payload dell'outbox (colonna bytea) c'e' di sicuro e solo li'.
        Assert.True(await system.Db.IdentityContainsTextAsync("\"correlationId\""), "la ricerca esadecimale non trova un valore che sta solo in una colonna bytea");

        // Nessun token di Strava (ne' di identity) e' arrivato al browser: corpi, intestazioni e cookie di tutto il flusso.
        foreach (var response in outcome.Responses.Append(session))
        {
            var seen = response.Body + string.Join('\n', response.Headers.Values.SelectMany(v => v));
            Assert.DoesNotContain(athlete.AccessToken, seen, StringComparison.Ordinal);
            Assert.DoesNotContain(athlete.RefreshToken, seen, StringComparison.Ordinal);
            Assert.DoesNotContain(EndToEndSystem.StravaClientSecret, seen, StringComparison.Ordinal);
        }

        Assert.All(first.Cookies.Values, v => Assert.DoesNotContain("acc-", v, StringComparison.Ordinal));

        // Secondo accesso dello stesso atleta (token ruotati): lo stesso utente, nessun duplicato, token aggiornati, nessun nuovo evento.
        var encryptedBefore = connection.AccessTokenEnc;
        strava.NextAthlete = system.RenewedTokens(athlete);
        var second = system.NewBrowser();
        await second.SignInWithStravaAsync();
        Assert.Equal(first.UserId, second.UserId);
        Expect.Status(HttpStatusCode.OK, await second.GetAsync("/api/activities"));
        Assert.Equal(1L, await system.Db.StravaLoginCountAsync(athlete.AthleteId));
        Assert.Equal(1L, await system.Db.UserCountByDisplayNameAsync("Giulia Bianchi"));
        var renewed = await system.Db.StravaConnectionOfAsync(first.UserId);
        Assert.False(encryptedBefore.AsSpan().SequenceEqual(renewed!.AccessTokenEnc), "il secondo accesso non ha aggiornato i token");
        Assert.Equal(
            new[] { EventNames.ConnectionLinked, EventNames.UserRegistered },
            (await system.Db.IdentityOutboxAsync(first.UserId)).Select(r => r.Type).Order().ToArray());

        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac008_DeniedConsent_OrATamperedOrMissingState_CreateNoUserAndNoSession()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, WithStrava);
        var strava = system.Strava!;
        var athlete = system.NewStravaAthlete("Negata", "Rifiutata");
        strava.NextAthlete = athlete;

        foreach (var behavior in new[] { StravaAuthorizeBehavior.Deny, StravaAuthorizeBehavior.WrongState, StravaAuthorizeBehavior.MissingState })
        {
            strava.AuthorizeBehavior = behavior;
            var browser = system.NewBrowser();
            var outcome = await browser.SignInWithStravaAsync();

            Assert.True(outcome.Last.Location == DeniedLocation, $"{behavior}: atteso {DeniedLocation}, ricevuto {outcome.Last.Status} {outcome.Last.Location}");
            Assert.Equal(Guid.Empty, browser.UserId);
            Assert.Equal(HttpStatusCode.Unauthorized, (await browser.SessionAsync()).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/activities")).Status);
            Assert.Null(browser.Cookie(BrowserSession.SessionCookie));
            Assert.DoesNotContain("metrica.identity", browser.Cookies.Keys);

            // Nessun utente, nessun login, nessun collegamento; e il codice non e' stato nemmeno scambiato con Strava.
            Assert.Null(await system.Db.StravaConnectionOfAthleteAsync(athlete.AthleteId));
            Assert.Equal(0L, await system.Db.StravaLoginCountAsync(athlete.AthleteId));
            Assert.Equal(0L, await system.Db.UserCountByDisplayNameAsync("Negata Rifiutata"));
            Assert.Empty(strava.TokenRequests);
        }

        // Controllo: con il consenso lo stesso atleta accede, quindi i rifiuti sopra erano dovuti al comportamento, non all'atleta.
        strava.AuthorizeBehavior = StravaAuthorizeBehavior.Approve;
        var ok = system.NewBrowser();
        await ok.SignInWithStravaAsync();
        Assert.NotEqual(Guid.Empty, ok.UserId);
        Assert.Equal(1L, await system.Db.UserCountByDisplayNameAsync("Negata Rifiutata"));

        system.AssertLogsContainNoPersonalData();
    }

    /// <summary>
    /// Residuo di T07 (3): lo scope salvato e' quello che Strava restituisce nella risposta del token; se la risposta non lo ha, e'
    /// quello chiesto (<c>read,activity:read_all</c>). Con questo finto il caso «concesso diverso dal richiesto» e' provato solo
    /// quando la risposta lo dichiara: la Strava vera lo riporta (anche) nella query del ritorno, che identity non legge
    /// (da verificare a mano in T15, vedi context.md).
    /// </summary>
    [Fact]
    public async Task Ac008_SavedScope_IsTheOneInTheTokenResponse_OrTheRequestedOneWhenTheResponseHasNone()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, WithStrava);
        var strava = system.Strava!;

        var narrower = system.NewStravaAthlete("Scope", "Ridotto", scope: "read");
        strava.NextAthlete = narrower;
        var a = system.NewBrowser();
        await a.SignInWithStravaAsync();
        Assert.Equal("read", (await system.Db.StravaConnectionOfAsync(a.UserId))!.Scope);

        var silent = system.NewStravaAthlete("Scope", "Assente", scope: null);
        strava.NextAthlete = silent;
        var b = system.NewBrowser();
        await b.SignInWithStravaAsync();
        Assert.Equal("read,activity:read_all", (await system.Db.StravaConnectionOfAsync(b.UserId))!.Scope);

        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac009_LinkingAnAthleteOfAnotherUser_RedirectsToTheProfileWithoutChanges_AFreeOneLinks_AndUnlinkingNeedsAPassword()
    {
        // Un utente con password (quello dello scenario) e un utente nato da Strava che ha gia' l'atleta X.
        await using var system = await EndToEndSystem.StartAsync(db, nats, new SystemOptions { Strava = true });
        var strava = system.Strava!;
        var owner = system.Session;
        var taken = system.NewStravaAthlete("Atleta", "Occupato");
        strava.NextAthlete = taken;
        var stravaUser = system.NewBrowser();
        await stravaUser.SignInWithStravaAsync();
        Assert.NotEqual(Guid.Empty, stravaUser.UserId);
        var takenBefore = (await system.Db.StravaConnectionOfAthleteAsync(taken.AthleteId))!;
        Assert.Equal(stravaUser.UserId, takenBefore.UserId);

        // 1. Collegare l'atleta X dal primo utente: 302 a /profilo?error=strava-already-linked (non piu' il JSON grezzo), nulla cambia (nemmeno i token di X).
        strava.NextAthlete = system.RenewedTokens(taken);
        var linkTaken = (await owner.LinkStravaAsync()).Last;
        Assert.Equal(HttpStatusCode.Found, linkTaken.Status);
        Assert.Equal("/profilo?error=strava-already-linked", linkTaken.Location);
        Assert.Null(await system.Db.StravaConnectionOfAsync(owner.UserId));
        var takenAfter = (await system.Db.StravaConnectionOfAthleteAsync(taken.AthleteId))!;
        Assert.Equal(stravaUser.UserId, takenAfter.UserId);
        Assert.True(takenBefore.AccessTokenEnc.AsSpan().SequenceEqual(takenAfter.AccessTokenEnc), "il rifiuto ha modificato i token dell'altro utente");
        Assert.DoesNotContain(await system.Db.IdentityOutboxAsync(owner.UserId), r => r.Type == EventNames.ConnectionLinked);

        // 2. Un atleta libero: il collegamento riesce, ritorna alla pagina del profilo e pubblica ConnectionLinked (una sola volta).
        var free = system.NewStravaAthlete("Atleta", "Libero");
        strava.NextAthlete = free;
        var linked = await owner.LinkStravaAsync("/profilo");
        Assert.Equal("/profilo", linked.Last.Location);
        var connection = await system.Db.StravaConnectionOfAsync(owner.UserId);
        Assert.NotNull(connection);
        Assert.Equal(free.AthleteId, connection!.AthleteId);
        Assert.Equal(1L, await system.Db.StravaLoginCountAsync(free.AthleteId));
        Assert.Equal(1, (await system.Db.IdentityOutboxAsync(owner.UserId)).Count(r => r.Type == EventNames.ConnectionLinked));
        await Eventually.AssertAsync(
            async () => (await system.NatsProbe.ReadAsync(EventNames.EventsStream, EventNames.ConnectionLinkedSubject, withPayload: true)).Count == 2,
            Eventually.Long,
            "i due ConnectionLinked (utente nato da Strava e collegamento dal profilo) sono sullo stream EVENTS");

        // Gli accessi (password) restano quelli di prima.
        Expect.Status(HttpStatusCode.OK, await owner.GetAsync("/api/activities"));

        // 3. Scollegamento: senza sessione 401, senza l'intestazione anti-CSRF 403; con la password impostata riesce e cancella i token.
        var anonymous = system.NewBrowser();
        var noSession = await anonymous.SendAsync(HttpMethod.Delete, "/api/identity/external/strava");
        Assert.Equal(HttpStatusCode.Unauthorized, noSession.Status);
        Assert.Equal("urn:metrica:problem:unauthenticated", noSession.ProblemType);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.SendAsync(HttpMethod.Delete, "/api/identity/external/strava", csrf: false)).Status);
        Assert.NotNull(await system.Db.StravaConnectionOfAsync(owner.UserId));

        var unlinked = await owner.SendAsync(HttpMethod.Delete, "/api/identity/external/strava");
        Assert.Equal(HttpStatusCode.NoContent, unlinked.Status);
        Assert.Null(await system.Db.StravaConnectionOfAsync(owner.UserId));
        Assert.Equal(0L, await system.Db.StravaLoginCountAsync(free.AthleteId));
        Assert.False(await system.Db.IdentityContainsTextAsync(free.AccessToken), "il token di Strava e' ancora nel database dopo lo scollegamento");
        Assert.False(await system.Db.IdentityContainsTextAsync(free.RefreshToken), "il token di Strava e' ancora nel database dopo lo scollegamento");
        Assert.Equal(1, (await system.Db.IdentityOutboxAsync(owner.UserId)).Count(r => r.Type == EventNames.ConnectionRevoked));
        // Con la password l'utente accede ancora, e l'atleta (ora libero) puo' essere collegato di nuovo.
        Assert.Equal(HttpStatusCode.NoContent, (await system.NewBrowser(owner.Email, owner.Password).SignInAsync()).Status);

        // 4. L'account nato da Strava non ha una password: non puo' scollegare Strava (409), nulla viene cancellato.
        var last = await stravaUser.SendAsync(HttpMethod.Delete, "/api/identity/external/strava");
        Assert.Equal(HttpStatusCode.Conflict, last.Status);
        Assert.Equal("urn:metrica:problem:strava-last-login", last.ProblemType);
        Assert.NotNull(await system.Db.StravaConnectionOfAsync(stravaUser.UserId));
        Assert.Equal(1L, await system.Db.StravaLoginCountAsync(taken.AthleteId));
        Assert.DoesNotContain(await system.Db.IdentityOutboxAsync(stravaUser.UserId), r => r.Type == EventNames.ConnectionRevoked);
        Expect.Status(HttpStatusCode.OK, await stravaUser.GetAsync("/api/activities"));

        system.AssertLogsContainNoPersonalData();
    }
}
