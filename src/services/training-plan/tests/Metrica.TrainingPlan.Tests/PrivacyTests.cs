using System.Text;
using System.Text.RegularExpressions;
using Metrica.Contracts;
using Metrica.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static Metrica.TrainingPlan.Tests.ActivityEvents;

namespace Metrica.TrainingPlan.Tests;

/// <summary>Orologio che, a comando, solleva un'eccezione con un messaggio pieno di dati: forza un 500 in un endpoint che legge l'ora, senza toccare il codice di produzione.</summary>
internal sealed class FaultableClock(DateTimeOffset now, Func<Exception> fault) : TimeProvider
{
    public volatile bool Fail;

    public override DateTimeOffset GetUtcNow() => Fail ? throw fault() : now;
}

/// <summary>
/// Privacy dei log (REQ-034, REQ-041; AC-024): UNA sessione completa dell'API e dei consumatori con dati sintetici marcati (soglie FTP 297,37 W e LTHR 171,43 bpm, titoli e
/// id esterni con marcatori, un'email, l'id dell'utente e i token), con TUTTI i log del processo catturati a livello Trace: quelli dell'host ASP.NET, di EF Core (comandi SQL con i loro parametri), dei consumatori, del client di analytics e del gestore globale degli errori. La sessione percorre ogni operazione del registro, gli errori 400, 401, 404,
/// 409, 415, 428, salvataggio e rimozione di un'attivita' via NATS e un 500 forzato con un messaggio pieno di dati. Nessun marcatore, id utente, token o email deve comparire nei log.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Privacy")]
public sealed class PrivacyTests(TimescaleFixture db, NatsFixture nats)
{
    private const string Email = "atleta.sintetico@example.test";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private const string Ftp = "297.37";
    private const string Lthr = "171.43";

    private static readonly Regex JwtShape = new(@"eyJ[A-Za-z0-9_\-]{8,}", RegexOptions.Compiled);
    private static readonly Regex EmailShape = new(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+\.[A-Za-z]{2,}", RegexOptions.Compiled);

    private static string ProfileWithMarkers() => SyntheticAnalytics.Profile(
        EntryFor("ftp", "W", Ftp), EntryFor("lthr", "bpm", Lthr), EntryFor("run_threshold_pace", "m/s", "4.0"), EntryFor("hr_max", "bpm", "190"), EntryFor("hr_rest", "bpm", "50"));

    private static string EntryFor(string kind, string unit, string value) =>
        $$"""{"kind":"{{kind}}","unit":"{{unit}}","inForce":{"id":"11111111-1111-1111-1111-111111111111","kind":"{{kind}}","validFrom":"2026-01-01","valueNumber":{{value}},"valueText":null},"history":[]}""";

    [Fact]
    public async Task AFullSession_OfTheApiAndTheConsumers_LeavesNoDataInAnyLog()
    {
        var logs = new CapturingLogs();
        var secretMessage = "segreto";
        var user = Guid.NewGuid();
        var clock = new FaultableClock(TemplateRig.DefaultNow, () => new InvalidOperationException($"{secretMessage} {Email} {Ftp} {user} {Lthr}", new FormatException(Email)));
        await using var scenario = await ActivityConsumersHostTests.Scenario.CreateAsync(nats);
        await using var analytics = SyntheticAnalytics.WithData(ProfileWithMarkers(), SyntheticAnalytics.FullZones);
        var settings = new Dictionary<string, string?>
        {
            ["Nats:Url"] = nats.Url,
            ["Consumers:ActivityStored:BackoffMilliseconds:0"] = "100",
            ["Consumers:ActivityUpdated:BackoffMilliseconds:0"] = "100",
            ["Consumers:ActivityRemoved:BackoffMilliseconds:0"] = "100",
            ["Logging:LogLevel:Microsoft.AspNetCore"] = "Trace",
            ["Logging:LogLevel:Microsoft.EntityFrameworkCore"] = "Trace",
            ["Logging:LogLevel:System.Net.Http"] = "Trace",
        };
        await using var rig = await TemplateRig.StartAsync(
            db, analytics, logs, traceLogs: true, extraSettings: settings,
            configureServices: services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            });
        var world = await World.CreateAsync(db, rig, user, marker: "Zqx" + Guid.NewGuid().ToString("N")[..10]);
        var emailEntry = await rig.CreateEntryAsync(user, CalendarSamples.NewEntry("2026-03-04", $"Corsa di {Email}", "run", TemplateSamples.MinimalDocument));
        var tokens = new List<string>();

        async Task<ApiReply> Call(ApiOp op, string? ifMatch = null, string? body = null)
        {
            var reply = await op.SendAsync(rig, user, world, ifMatch, body: body);
            tokens.Add(rig.LastToken!);
            return reply;
        }

        // 1. Ogni operazione del registro, con l'ETag giusto dove serve (le ultime ad agire sulla stessa risorsa possono trovarla cancellata: va bene, il log c'e' comunque).
        foreach (var op in ApiOps.All)
        {
            string? etag = null;
            if (op.IfMatch)
            {
                var read = await rig.GetAsync(user, op.Subject switch
                {
                    Subject.Template => $"/templates/{world.TemplateId}",
                    Subject.Entry => $"/calendar/entries/{world.EntryId}",
                    _ => $"/plans/{world.PlanId}",
                });
                etag = read.ETag ?? "\"1\"";
            }

            await Call(op, etag);
        }

        // 2. Consumatori: un salvataggio con marcatori, una rimozione.
        var externalId = $"ext-{world.Marker}-evento";
        var stored = Stored(user, Snapshot(externalId, moving: 600), T0);
        await scenario.PublishAsync(EventNames.ActivityStoredSubject, Serialize(stored));
        await Eventually.AssertAsync(async () => await MatchData.FactAsync(db, user, externalId) is not null, Timeout, "fatto salvato dal consumatore");
        // L'evento rifiutato (DLQ) e' coperto da ActivityConsumersHostTests.NoLogLineCarriesPersonalOrHealthData_WhileEventsAreAppliedAndRejected: portarne uno qui lascia un messaggio
        // sulla DLQ che il test successivo (AnInvalidEvent_GoesToTheDlq...) trova in piu'.
        await scenario.PublishAsync(EventNames.ActivityRemovedSubject, Serialize(Removed(user, externalId, T0.AddHours(1))));
        await Eventually.AssertAsync(async () => (await MatchData.FactAsync(db, user, externalId))?.DeletedAt is not null, Timeout, "fatto rimosso dal consumatore");

        // 3. Errori del client e dell'autenticazione, con dati nel corpo e nei percorsi.
        var hostileBody = "{\"name\":\"" + world.Marker + " " + Email + "\",\"sport\":\"run\",\"description\":\"FTP " + Ftp + " LTHR " + Lthr
            + "\",\"document\":{\"schemaVersion\":1,\"sport\":\"run\",\"nodes\":[{\"type\":\"step\",\"kind\":\"WRONG-" + world.Marker + "\"}]}}";
        Assert.Equal(400, (await rig.PostAsync(user, hostileBody)).Code);
        Assert.Equal(400, (await rig.PostAsync(user, $"{{\"nome\": \"{world.Marker}\"")).Code);   // JSON troncato con il marcatore
        Assert.Equal(415, (await rig.SendAsync(user, HttpMethod.Post, "/templates", $"nome={world.Marker}&email={Email}", contentType: "text/plain")).Code);
        Assert.Equal(404, (await rig.GetAsync(user, $"/templates/{Guid.NewGuid()}")).Code);
        Assert.Equal(404, (await rig.GetAsync(user, $"/percorso-inesistente/{world.Marker}?email={Email}&ftp={Ftp}")).Code);
        Assert.Equal(401, (await rig.GetAsync(null, $"/calendar?from=2026-01-01&to=2026-01-31&marcatore={world.Marker}")).Code);
        Assert.Equal(401, (await rig.SendAsync(user, HttpMethod.Get, "/templates", audience: "altra-audience")).Code);
        tokens.Add(rig.LastToken!);
        var spare = await rig.CreateAsync(user, TemplateSamples.Ac001("Spare-" + world.Marker));
        Assert.Equal(428, (await rig.SendAsync(user, HttpMethod.Delete, $"/templates/{spare.Id}")).Code);
        Assert.Equal(409, (await rig.DeleteAsync(user, spare.Id, "\"999\"")).Code);
        Assert.Equal(400, (await rig.GetAsync(user, $"/calendar?from={world.Marker}&to={Email}")).Code);

        // 4. Un 500 forzato: l'eccezione ha un messaggio pieno di dati, la risposta e il log no.
        clock.Fail = true;
        var failed = await rig.GetAsync(user, "/dashboard");
        clock.Fail = false;
        tokens.Add(rig.LastToken!);
        Assert.Equal(500, failed.Code);
        Assert.Equal("internal-error", failed.ProblemCode);
        foreach (var leaked in new[] { secretMessage, Email, Ftp, Lthr, user.ToString("D") })
        {
            Assert.DoesNotContain(leaked, failed.Body, StringComparison.OrdinalIgnoreCase);
        }

        // ---- Verifica: la sessione ha prodotto i log di ogni strato (altrimenti il test non proverebbe nulla) ----
        var entries = logs.Entries;
        var all = string.Join('\n', entries);
        Assert.Contains(entries, e => e.StartsWith("Microsoft.EntityFrameworkCore.Database.Command|", StringComparison.Ordinal));
        Assert.Contains(entries, e => e.StartsWith("Microsoft.AspNetCore.", StringComparison.Ordinal));
        Assert.Contains(entries, e => e.Contains("Eccezione non gestita", StringComparison.Ordinal));
        Assert.True(entries.Count > 200, $"troppo pochi log per una sessione intera: {entries.Count}");

        var forbidden = new List<string>
        {
            world.Marker, externalId, Ftp, Lthr, Email, secretMessage, "WRONG-",
            user.ToString("D"), user.ToString("N"), world.EntryId.ToString("D"), world.TemplateId.ToString("D"), world.PlanId.ToString("D"), world.ActivityId.ToString("D"),
            emailEntry.Id.ToString("D"),
        };
        forbidden.AddRange(tokens.Distinct());
        foreach (var value in forbidden)
        {
            Assert.False(all.Contains(value, StringComparison.OrdinalIgnoreCase), $"un log contiene un dato riservato ({Describe(value)}): {FirstLineWith(entries, value)}");
        }

        Assert.DoesNotMatch(JwtShape, all);
        Assert.DoesNotMatch(EmailShape, all);
        Assert.DoesNotContain("Bearer ", all, StringComparison.OrdinalIgnoreCase);
    }

    private static string Describe(string value) => value.Length > 6 ? value[..6] + "..." : value;

    private static string FirstLineWith(IReadOnlyList<string> entries, string value)
    {
        var line = entries.FirstOrDefault(e => e.Contains(value, StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
        var at = line.IndexOf(value, StringComparison.OrdinalIgnoreCase);
        return at < 0 ? line : line[Math.Max(0, at - 120)..Math.Min(line.Length, at + 120)];
    }
}
