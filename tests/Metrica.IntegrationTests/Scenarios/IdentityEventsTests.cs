using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Metrica.Contracts;
using Metrica.IntegrationTests.Support;
using Metrica.Messaging;
using Metrica.TestInfrastructure;

namespace Metrica.IntegrationTests.Scenarios;

/// <summary>
/// AC-013 (REQ-024): gli eventi di identity sullo stream <c>EVENTS</c>, letti dal SERVER NATS (non dal codice sotto test): un
/// <c>UserRegistered</c> e un <c>ConnectionLinked</c> con i soli campi previsti, senza dati personali; con NATS fermo i messaggi
/// restano nell'outbox di identity e partono al ritorno, una volta sola.
/// </summary>
[Collection(E2eCollection.Name)]
[Trait("Category", "Identity")]
public sealed class IdentityEventsTests(TimescaleFixture db, NatsFixture nats)
{
    private const string IdentitySubjects = "identity.>";

    private static readonly string[] EnvelopeFields = ["id", "type", "version", "occurredAt", "userId", "correlationId", "data"];

    [Fact]
    public async Task Ac013_ARegistrationAndAStravaLink_PublishExactlyOneEventEach_WithoutPersonalData()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, new SystemOptions { Strava = true });
        var strava = system.Strava!;
        var user = system.Session;   // registrato con email e password (UserRegistered "password")
        var athlete = system.NewStravaAthlete("Evento", "Riservato");
        strava.NextAthlete = athlete;
        await user.LinkStravaAsync();   // ConnectionLinked "strava"

        var messages = await WaitForPublishedAsync(system, user.UserId, expected: 2);
        Assert.Equal(2, (await ReadAsync(system)).Count);   // esattamente due su tutto lo stream di identity

        var registered = Assert.Single(messages, m => m.Subject == EventNames.UserRegisteredSubject);
        var linked = Assert.Single(messages, m => m.Subject == EventNames.ConnectionLinkedSubject);
        var rows = await system.Db.IdentityOutboxAsync(user.UserId);
        Assert.All(rows, r => Assert.NotNull(r.PublishedAt));

        AssertEnvelope(registered, EventNames.UserRegistered, user.UserId, rows, dataFields: ["method"]);
        AssertEnvelope(linked, EventNames.ConnectionLinked, user.UserId, rows, dataFields: ["provider"]);
        var registeredData = JsonSerializer.Deserialize<EventEnvelope<UserRegistered>>(registered.Data, ContractJson.Options)!;
        var linkedData = JsonSerializer.Deserialize<EventEnvelope<ConnectionLinked>>(linked.Data, ContractJson.Options)!;
        Assert.Equal(RegistrationMethods.Password, registeredData.Data.Method);
        Assert.Equal(ConnectionProviders.Strava, linkedData.Data.Provider);

        // Nessun dato personale in nessun byte dei due messaggi: email, nome, password, token e id dell'atleta.
        foreach (var message in messages)
        {
            var text = System.Text.Encoding.UTF8.GetString(message.Data);
            foreach (var forbidden in new[]
                     {
                         user.Email, user.DisplayName, user.Password, "Evento", "Riservato", athlete.AccessToken, athlete.RefreshToken,
                         athlete.AthleteId.ToString(System.Globalization.CultureInfo.InvariantCulture), "read,activity", "@",
                     })
            {
                Assert.DoesNotContain(forbidden, text, StringComparison.OrdinalIgnoreCase);
            }
        }

        // Un nuovo utente nato da Strava pubblica UserRegistered "strava" e ConnectionLinked (e basta).
        var other = system.NewStravaAthlete("Altro", "Atleta");
        strava.NextAthlete = other;
        var born = system.NewBrowser();
        await born.SignInWithStravaAsync();
        var bornMessages = await WaitForPublishedAsync(system, born.UserId, expected: 2);
        var bornRegistered = Assert.Single(bornMessages, m => m.Subject == EventNames.UserRegisteredSubject);
        Assert.Equal(RegistrationMethods.Strava, JsonSerializer.Deserialize<EventEnvelope<UserRegistered>>(bornRegistered.Data, ContractJson.Options)!.Data.Method);
        Assert.Single(bornMessages, m => m.Subject == EventNames.ConnectionLinkedSubject);
        Assert.Equal(4, (await ReadAsync(system)).Count);

        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac013_WithNatsDown_TheEventsStayInTheOutbox_AndAreSentOnceAfterTheRestart()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, new SystemOptions { Strava = true, SignInDefaultUser = false });
        var relay = system.Identity.Services.GetRequiredService<OutboxRelayStats>();
        try
        {
            await nats.StopAsync();

            // Registrazione, accesso e collegamento di Strava non dipendono da NATS: gli eventi stanno nell'outbox di identity.
            var user = system.NewBrowser();
            Expect.Status(System.Net.HttpStatusCode.Created, await user.RegisterAsync());
            Assert.NotEqual(Guid.Empty, user.UserId);
            system.Strava!.NextAthlete = system.NewStravaAthlete("Fermo", "Nats");
            var linked = await user.LinkStravaAsync();
            Assert.Equal("/profilo", linked.Last.Location);

            var pending = await system.Db.IdentityOutboxAsync(user.UserId);
            Assert.Equal(
                new[] { EventNames.ConnectionLinked, EventNames.UserRegistered },
                pending.Select(r => r.Type).Order().ToArray());
            Assert.All(pending, r => Assert.Null(r.PublishedAt));

            // NATS resta fermo finche il relay NON HA DAVVERO FALLITO una pubblicazione (come in NatsOutageTests).
            await Eventually.AssertAsync(
                () => Task.FromResult(relay.Failures >= 1), Eventually.Long, "il relay di identity ha registrato una pubblicazione fallita mentre NATS e' fermo");
            Assert.Contains(await system.Db.IdentityOutboxAsync(user.UserId), r => r.Attempts >= 1);
            Assert.All(await system.Db.IdentityOutboxAsync(user.UserId), r => Assert.Null(r.PublishedAt));

            await nats.StartAsync();

            var messages = await WaitForPublishedAsync(system, user.UserId, expected: 2);
            // Una volta sola: due messaggi, con l'id dell'outbox come Nats-Msg-Id, e nessun altro dell'utente.
            Assert.Equal(2, messages.Count);
            var rows = await system.Db.IdentityOutboxAsync(user.UserId);
            Assert.Equal(rows.Select(r => r.Id).Order(), messages.Select(m => Guid.Parse(m.Header("Nats-Msg-Id")!)).Order());
            Assert.Equal(0, relay.Duplicates);   // nessun invio ripetuto che il server abbia dovuto scartare
            Assert.All(rows, r => Assert.NotNull(r.PublishedAt));
            Assert.Single(messages, m => m.Subject == EventNames.UserRegisteredSubject);
            Assert.Single(messages, m => m.Subject == EventNames.ConnectionLinkedSubject);

            system.AssertLogsContainNoPersonalData();
        }
        finally
        {
            // Qualunque cosa accada, gli altri test trovano NATS acceso.
            await nats.EnsureRunningAsync();
        }
    }

    private static Task<IReadOnlyList<StreamMessage>> ReadAsync(EndToEndSystem system) =>
        system.NatsProbe.ReadAsync(EventNames.EventsStream, IdentitySubjects, withPayload: true);

    /// <summary>Attende che l'outbox dell'utente sia tutta pubblicata e restituisce i suoi messaggi letti dal server NATS (esattamente <paramref name="expected"/>).</summary>
    private static async Task<IReadOnlyList<StreamMessage>> WaitForPublishedAsync(EndToEndSystem system, Guid userId, int expected)
    {
        await Eventually.AssertAsync(
            async () => (await system.Db.IdentityOutboxAsync(userId)) is { Count: > 0 } rows && rows.Count == expected && rows.All(r => r.PublishedAt is not null),
            Eventually.Long,
            $"i {expected} eventi dell'utente sono pubblicati dall'outbox di identity");
        var mine = (await ReadAsync(system)).Where(m => EnvelopeOf(m).GetProperty("userId").GetGuid() == userId).ToList();
        Assert.Equal(expected, mine.Count);
        return mine;
    }

    private static JsonElement EnvelopeOf(StreamMessage message) => JsonDocument.Parse(message.Data).RootElement;

    private static void AssertEnvelope(StreamMessage message, string type, Guid userId, IReadOnlyList<IdentityOutboxRow> outbox, string[] dataFields)
    {
        var root = EnvelopeOf(message);
        Assert.Equal(EnvelopeFields.Order(), root.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(type, root.GetProperty("type").GetString());
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.Equal(userId, root.GetProperty("userId").GetGuid());
        Assert.NotEqual(Guid.Empty, root.GetProperty("correlationId").GetGuid());
        Assert.Equal(dataFields.Order(), root.GetProperty("data").EnumerateObject().Select(p => p.Name).Order());

        var id = root.GetProperty("id").GetGuid();
        Assert.Equal(id.ToString(), message.Header("Nats-Msg-Id"));
        Assert.Contains(outbox, r => r.Id == id && r.Subject == message.Subject && r.Type == type);
    }
}
