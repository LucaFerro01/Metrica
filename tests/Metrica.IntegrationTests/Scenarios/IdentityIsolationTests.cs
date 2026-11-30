using System.Net;
using Metrica.Contracts;
using Metrica.IntegrationTests.Files;
using Metrica.IntegrationTests.Support;
using Metrica.TestInfrastructure;

namespace Metrica.IntegrationTests.Scenarios;

/// <summary>AC-004 (due utenti reali) e AC-006 (token non validi direttamente sui servizi).</summary>
[Collection(E2eCollection.Name)]
[Trait("Category", "Identity")]
public sealed class IdentityIsolationTests(TimescaleFixture db, NatsFixture nats)
{
    [Fact]
    public async Task Ac004_UserBNeverSeesUserAsActivity_EvenWithHostileIdentityHints()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats);
        var userB = await system.NewSignedInBrowserAsync();
        var apiB = new GatewayApi(userB);
        Assert.NotEqual(system.UserId, userB.UserId);

        var file = new GpxTrack { Seed = Guid.NewGuid(), Points = 120, Start = new DateTimeOffset(2024, 6, 10, 6, 0, 0, TimeSpan.Zero) }.Build();
        system.Protect(file.Probes);
        // A carica il suo file portando con se' suggerimenti d'identita' di B.
        var upload = await system.Session.UploadAsync(
            GatewayApi.UploadPath + $"?userId={userB.UserId}&UserId={userB.UserId}", file.FileName, file.Content, headers: ("X-User-Id", userB.UserId.ToString()));
        Expect.Status(HttpStatusCode.Accepted, upload);

        var item = await system.Api.WaitForActivityAsync(file.Sha256);
        Assert.Equal(item.Id, (await system.Api.DetailOfAsync(item.Id)).Id);
        Assert.Equal(1, (await system.Api.ListPageAsync()).Total);

        // B: elenco vuoto, dettaglio 404 (come per un id inesistente), anche indicando A in query o intestazione.
        Assert.Equal(0, (await apiB.ListPageAsync()).Total);
        var missing = await apiB.DetailAsync(Guid.NewGuid());
        var foreign = await apiB.DetailAsync(item.Id);
        Expect.Status(HttpStatusCode.NotFound, foreign);
        Assert.Equal(missing.StableBody(), foreign.StableBody());
        var userA = system.UserId;
        foreach (var hint in new[] { $"?userId={userA}", $"?pageSize=100&UserId={userA}" })
        {
            Assert.Equal(0, (await apiB.ListPageAsync(hint)).Total);
            Expect.Status(HttpStatusCode.NotFound, await apiB.DetailAsync(item.Id, hint));
        }

        var hostile = await userB.GetAsync("/api/activities?pageSize=100", ("X-User-Id", userA.ToString()));
        Expect.Status(HttpStatusCode.OK, hostile);
        Assert.Equal(0, hostile.AsList().Total);

        // Nel database l'attivita' e' di A e di nessun altro, e l'upload e' di A.
        Assert.Single(await system.Db.ActivitiesOfAsync(userA));
        Assert.Empty(await system.Db.ActivitiesOfAsync(userB.UserId));
        Assert.Equal(1L, await system.Db.UploadCountAsync(userA));
        Assert.Equal(0L, await system.Db.UploadCountAsync(userB.UserId));
        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac006_ServicesReachedDirectly_Reject_EveryInvalidToken_With401_EvenWithIdentityHints()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats);
        var victim = Guid.NewGuid();
        var file = new GpxTrack { Seed = Guid.NewGuid(), Points = 40, Start = new DateTimeOffset(2024, 6, 20, 6, 0, 0, TimeSpan.Zero) }.Build();
        system.Protect(file.Probes);

        // Ogni token ha un solo difetto per volta e, dove l'errore e' un altro (audience, scadenza...), e' firmato con la chiave vera.
        (string Name, string? Authorization)[] Cases(string audience) =>
        [
            ("nessun token", null),
            ("scaduto", Bearer(system.Tokens.Create(system.UserId, audience, defect: TokenDefect.Expired))),
            ("scaduto da un secondo", Bearer(system.Tokens.Create(system.UserId, audience, lifetime: TimeSpan.FromSeconds(-1)))),
            ("firma di un'altra chiave", Bearer(system.Tokens.Create(system.UserId, audience, defect: TokenDefect.SignedByOtherKey))),
            ("kid della chiave vera, firma altrui", Bearer(system.Tokens.Create(system.UserId, audience, defect: TokenDefect.ForgedKeyId))),
            ("audience errata, firmato con la chiave vera", Bearer(system.Tokens.Create(system.UserId, audience, defect: TokenDefect.WrongAudience))),
            ("audience dell'altro servizio", Bearer(system.Tokens.Create(system.UserId, audience == ApiAudiences.Ingestion ? ApiAudiences.Activities : ApiAudiences.Ingestion))),
            ("alg none", Bearer(system.Tokens.Create(system.UserId, audience, defect: TokenDefect.AlgNone))),
            ("HS256 con la chiave pubblica", Bearer(system.Tokens.Create(system.UserId, audience, defect: TokenDefect.HmacWithPublicKey))),
            ("payload sostituito", Bearer(system.Tokens.Create(system.UserId, audience, defect: TokenDefect.TamperedPayload))),
            ("issuer errato", Bearer(system.Tokens.Create(system.UserId, audience, defect: TokenDefect.WrongIssuer))),
            ("tipo JWT invece di at+jwt", Bearer(system.Tokens.Create(system.UserId, audience, defect: TokenDefect.WrongType))),
            ("non ancora valido", Bearer(system.Tokens.Create(system.UserId, audience, defect: TokenDefect.NotYetValid))),
            ("schema sbagliato", "Basic dXRlbnRlOnBhc3N3b3Jk"),
        ];

        foreach (var (name, authorization) in Cases(ApiAudiences.Activities))
        {
            var headers = Headers(authorization, victim);
            var response = await system.ActivitiesClient.GetAsync($"/activities?userId={victim}", headers);
            Assert.True(response.Status == HttpStatusCode.Unauthorized, $"activities, {name}: atteso 401, ricevuto {(int)response.Status}");
            var detail = await system.ActivitiesClient.GetAsync($"/activities/{Guid.NewGuid()}?userId={victim}", headers);
            Assert.True(detail.Status == HttpStatusCode.Unauthorized, $"activities (dettaglio), {name}: atteso 401, ricevuto {(int)detail.Status}");
        }

        foreach (var (name, authorization) in Cases(ApiAudiences.Ingestion))
        {
            var response = await system.IngestionClient.UploadAsync(
                $"/uploads?userId={victim}", file.FileName, file.Content, false, Headers(authorization, victim));
            Assert.True(response.Status == HttpStatusCode.Unauthorized, $"ingestion, {name}: atteso 401, ricevuto {(int)response.Status} {response.Body}");
        }

        // Nulla e' stato creato dai rifiuti...
        Assert.Equal(0L, await system.Db.UploadCountAsync());
        Assert.Empty(await system.Db.OutboxAsync());

        // ...e il controllo positivo (token valido, firmato con la stessa chiave) passa: i 401 non erano un guasto.
        var ok = await system.IngestionClient.UploadAsync("/uploads", file.FileName, file.Content, false, system.TokenHeader(system.UserId, ApiAudiences.Ingestion));
        Expect.Status(HttpStatusCode.Accepted, ok);
        Expect.Status(HttpStatusCode.OK, await system.ActivitiesClient.GetAsync("/activities", system.TokenHeader(system.UserId, ApiAudiences.Activities)));
        system.AssertLogsContainNoPersonalData();
    }

    private static string Bearer(string token) => "Bearer " + token;

    private static (string Name, string Value)[] Headers(string? authorization, Guid victim) =>
        authorization is null
            ? [("X-User-Id", victim.ToString())]
            : [("X-User-Id", victim.ToString()), ("Authorization", authorization)];
}
