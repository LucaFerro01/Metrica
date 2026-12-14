using System.Net;
using System.Text;
using Metrica.Contracts;
using Metrica.IntegrationTests.Files;
using Metrica.IntegrationTests.Support;
using Metrica.TestInfrastructure;

namespace Metrica.IntegrationTests.Scenarios;

/// <summary>
/// analytics T16, AC-022 (REQ-026, REQ-034): nei log e nelle tracce di analytics, activities e gateway non compaiono i valori del profilo
/// fisiologico (peso, altezza, eta' e data di nascita, sesso, frequenze cardiache, soglia di potenza), ne' i valori degli stream (frequenze e
/// potenze), ne' l'identificativo della persona (formati D e N); neppure quando il database solleva un errore che li riporta nel messaggio
/// (filtro di produzione della categoria dei comandi di EF). E il controllo di regressione: analytics non pubblica nulla sul bus.
/// </summary>
[Collection(E2eCollection.Name)]
[Trait("Category", AnalyticsSupport.Category)]
public sealed class AnalyticsPrivacyTests(TimescaleFixture db, NatsFixture nats)
{
    // Valori sentinella del profilo: distintivi (non compaiono in nessun altro modo nei log), nei limiti di validita' di analytics.
    private const string Weight = "71.4731";
    private const string Height = "183.9127";
    private const string HeartRateMax = "197.3419";
    private const string HeartRateRest = "47.2983";
    private const string Ftp = "263.4817";
    private const string BirthDate = "1977-03-29";
    private const string Sex = "female";
    private const int StreamPower = 277;
    private const int StreamHeartRate = 167;

    private static readonly string[] AnalyticsServices = ["analytics", "activities", "gateway"];

    [Fact]
    public async Task Ac022_LogsAndSpans_OfAnalyticsActivitiesAndGateway_CarryNoProfileValueNoStreamValueNoPersonIdentifier()
    {
        using var spans = new AnalyticsSupport.SpanRecorder();
        await using var system = await EndToEndSystem.StartAsync(db, nats, AnalyticsSupport.Options);
        var probes = Probes(system);

        await SeedProfileAsync(system);
        var start = AnalyticsSupport.DayAt(4).UtcDateTime;
        var file = new FitRide { Seed = Guid.NewGuid(), Records = 1201, ConstantPower = StreamPower, ConstantHeartRate = StreamHeartRate, StartAt = start }.Build();
        Expect.Status(HttpStatusCode.Accepted, await system.UploadAsync(file));
        var item = await system.Api.WaitForActivityAsync(file.Sha256);
        await system.WaitForMetricsAsync(item.Id);
        await system.WaitForIdleAsync();

        // Tutte le letture, le scritture accettate e quelle rifiutate (con i valori sentinella nel corpo o nell'indirizzo).
        var day = AnalyticsSupport.Iso(AnalyticsSupport.DayOf(new DateTimeOffset(start)));
        foreach (var path in new[]
        {
            "/profile", $"/zones?on={day}", $"/load?from={day}&to={day}", $"/summaries?from={day}&to={day}&period=week",
            "/records", "/estimates", $"/compare?aFrom={day}&aTo={day}&bFrom={day}&bTo={day}", "/profile/proposals", "/status", "/load/settings",
        })
        {
            Assert.True((int)(await system.AnalyticsGetAsync(path)).Status < 500, path);
        }

        var invalid = await system.AnalyticsSendAsync(HttpMethod.Put, "/profile/values", new { kind = "weight", validFrom = day, value = 9999.4817 });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.Status);
        Assert.DoesNotContain("9999.4817", invalid.Body, StringComparison.Ordinal);
        probes.AddText("peso fuori limite", "9999.4817");
        Assert.True((int)(await system.AnalyticsGetAsync($"/records?weight={Weight}&sex={Sex}&hrMax={HeartRateMax}")).Status < 500);
        Assert.Equal(HttpStatusCode.NotFound, (await system.AnalyticsGetAsync($"/activities/{Guid.NewGuid()}/metrics")).Status);
        using var anonymous = system.NewBrowser();
        Assert.Equal(HttpStatusCode.Unauthorized, (await system.AnalyticsGetAsync($"/profile?weight={Weight}", anonymous)).Status);
        // Un cambio di soglia fa partire anche il ricalcolo in background: anche i suoi log e le sue tracce sono controllati.
        await system.PutProfileValueAsync("ftp", AnalyticsSupport.Iso(AnalyticsSupport.DayOf(AnalyticsSupport.DayAt(100))), 255.7);
        await system.WaitForIdleAsync();
        await system.WaitForPipelineAsync();

        AssertNothingFound(system, spans, probes);
    }

    [Fact]
    public async Task Ac022_ADatabaseErrorThatCarriesTheValuesInItsMessage_DoesNotReachTheLogsOrTheSpans()
    {
        using var spans = new AnalyticsSupport.SpanRecorder();
        await using var system = await EndToEndSystem.StartAsync(db, nats, AnalyticsSupport.Options);
        var probes = Probes(system);
        await SeedProfileAsync(system);
        var since = AnalyticsSupport.Iso(AnalyticsSupport.DayOf(AnalyticsSupport.DayAt(60)));
        var mark = system.Logs.Count;

        try
        {
            // 1. Errore in scrittura: il trigger riporta utente, tipo, valore e data nel messaggio (come una violazione di chiave).
            await system.Db.InstallProfilePoisonAsync(onInsert: true, onSelect: false);
            probes.AddText("peso della scrittura rifiutata dal database", "66.5937");
            var write = await system.AnalyticsSendAsync(HttpMethod.Put, "/profile/values", new { kind = "weight", validFrom = since, value = 66.5937 });
            Assert.Equal(HttpStatusCode.InternalServerError, write.Status);
            Assert.DoesNotContain("66.5937", write.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(system.UserId.ToString(), write.Body, StringComparison.OrdinalIgnoreCase);
            await system.Db.RemoveProfilePoisonAsync();

            // 2. Errore in lettura: una regola di sicurezza sulla riga che riporta utente e valore nel messaggio.
            await system.Db.InstallProfilePoisonAsync(onInsert: false, onSelect: true);
            var read = await system.AnalyticsGetAsync("/profile");
            Assert.Equal(HttpStatusCode.InternalServerError, read.Status);
            Assert.DoesNotContain(Weight, read.Body, StringComparison.Ordinal);
        }
        finally
        {
            await system.Db.RemoveProfilePoisonAsync();
        }

        // Controllo positivo: il servizio e' rimasto in piedi e, tolto l'errore, risponde (quindi i 500 erano quelli indotti).
        Expect.Status(HttpStatusCode.OK, await system.AnalyticsGetAsync("/profile"));
        // Il database ha davvero sollevato l'errore con i valori: tra i log del servizio c'e' traccia dell'errore (il tipo, non il testo).
        var errors = system.Logs.Entries.Skip(mark).Where(e => e.Service == "analytics" && e.Level >= Microsoft.Extensions.Logging.LogLevel.Warning).ToList();
        Assert.NotEmpty(errors);
        // La categoria dei comandi di EF resta a Warning (decisione): l'errore del comando e' registrato (visibilita' per chi gestisce il servizio)
        // e non porta i valori (il controllo di AssertNothingFound lo prova); a Information (testo dei comandi) e' invece silenziata.
        Assert.Contains(errors, e => e.Category == "Microsoft.EntityFrameworkCore.Database.Command" && e.Level == Microsoft.Extensions.Logging.LogLevel.Error);
        Assert.DoesNotContain(system.Logs.Entries, e => e.Service == "analytics" && e.Category == "Microsoft.EntityFrameworkCore.Database.Command" && e.Level < Microsoft.Extensions.Logging.LogLevel.Warning);

        AssertNothingFound(system, spans, probes);
    }

    /// <summary>
    /// Lo stesso criterio per activities: un evento che il database rifiuta (un vincolo violato, il cui messaggio riporta la riga intera con
    /// l'utente e i valori) non porta nei log ne' i valori ne' l'identificativo della persona.
    /// </summary>
    [Fact]
    public async Task Ac022_ADatabaseErrorInActivities_DoesNotLeakTheRowOrThePersonIdentifier()
    {
        const double ForbiddenLapDistance = 424242.4242;
        var options = AnalyticsSupport.Options with
        {
            Activities = new Dictionary<string, string>
            {
                ["Consumers:ActivityImported:MaxDeliver"] = "2",
                ["Consumers:ActivityImported:BackoffMilliseconds:0"] = "200",
            },
        };
        await using var system = await EndToEndSystem.StartAsync(db, nats, options);
        var poisoned = EventFactory.Valid(
            system.UserId,
            externalId: $"hash-veleno-{Guid.NewGuid():N}",
            laps: [new LapData(new DateTimeOffset(2024, 6, 1, 6, 0, 0, TimeSpan.Zero), 10, ForbiddenLapDistance)]);
        await system.Db.ExecuteAsync(
            $"ALTER TABLE activities.activity_laps ADD CONSTRAINT it_forbidden_lap CHECK (distance_meters <> {ForbiddenLapDistance.ToString(System.Globalization.CultureInfo.InvariantCulture)})");
        try
        {
            await system.NatsProbe.PublishEventAsync(poisoned);
            await Eventually.ValueAsync(
                () => system.NatsProbe.DlqCountAsync(), count => count >= 1, Eventually.Normal, "l'evento rifiutato dal database arriva in DLQ", count => $"{count}");
        }
        finally
        {
            await system.Db.ExecuteAsync("ALTER TABLE activities.activity_laps DROP CONSTRAINT IF EXISTS it_forbidden_lap");
        }

        var probes = new PrivacyProbes();
        probes.AddText("distanza del giro rifiutato", "424242.4242");
        probes.AddText("identificativo della persona (D)", system.UserId.ToString("D"));
        probes.AddText("identificativo della persona (N)", system.UserId.ToString("N"));
        var findings = probes.Find(system.Logs.Entries.Where(e => e.Service is "activities" or "gateway" or "analytics")).Distinct().Take(10).ToList();
        Assert.True(findings.Count == 0, $"Valori o identificativi nei log di activities ({findings.Count}):{Environment.NewLine}{string.Join(Environment.NewLine, findings)}");
    }

    [Fact]
    public async Task Regression_AnalyticsPublishesNothing_AndTheActivityEventsCarryNoProfileData()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, AnalyticsSupport.Options);
        await SeedProfileAsync(system);
        var file = new FitRide { Seed = Guid.NewGuid(), Records = 301, ConstantPower = StreamPower, StartAt = AnalyticsSupport.DayAt(6).UtcDateTime }.Build();
        Expect.Status(HttpStatusCode.Accepted, await system.UploadAsync(file));
        var item = await system.Api.WaitForActivityAsync(file.Sha256);
        await system.WaitForMetricsAsync(item.Id);
        // Un cambio di soglia (ricalcolo), una conferma/rifiuto di proposte non pubblicano nulla.
        await system.PutProfileValueAsync("ftp", AnalyticsSupport.Iso(AnalyticsSupport.DayOf(AnalyticsSupport.DayAt(100))), 255.7);
        await system.WaitForIdleAsync();
        await system.WaitForPipelineAsync();

        // Nessun subject di analytics, in nessuno dei due stream; e activities ha pubblicato la sua attivita' (il controllo non e' a vuoto).
        Assert.Equal(0, await system.NatsProbe.EventsCountAsync("analytics.>"));
        var all = await system.NatsProbe.AllEventsAsync();
        Assert.NotEmpty(all);
        Assert.DoesNotContain(all, m => m.Subject.StartsWith("analytics.", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(all, m => m.Subject == EventNames.ActivityStoredSubject);
        Assert.Equal(0, await system.NatsProbe.DlqTotalAsync());

        // Nessun messaggio (ActivityStored compreso) porta valori del profilo: ne' i sentinella, ne' i nomi dei tipi del profilo.
        foreach (var message in all)
        {
            var body = Encoding.UTF8.GetString(message.Data);
            foreach (var sentinel in new[] { Weight, Height, HeartRateMax, HeartRateRest, Ftp, BirthDate, "255.7" })
            {
                Assert.DoesNotContain(sentinel, body, StringComparison.Ordinal);
            }

            foreach (var field in new[] { "weight", "height", "birthDate", "birth_date", "hrMax", "hr_max", "ftp", "sex" })
            {
                Assert.DoesNotContain($"\"{field}\"", body, StringComparison.OrdinalIgnoreCase);
            }
        }

    }

    private PrivacyProbes Probes(EndToEndSystem system)
    {
        var probes = new PrivacyProbes();
        probes.Merge(system.BuildLeakProbes());
        foreach (var (name, value) in new[]
        {
            ("peso", Weight), ("altezza", Height), ("FC massima", HeartRateMax), ("FC a riposo", HeartRateRest),
            ("soglia di potenza", Ftp), ("data di nascita", BirthDate), ("sesso", Sex),
        })
        {
            probes.AddText($"{name} del profilo", value);
        }

        // Anche l'eta' derivata e l'anno di nascita non devono comparire come tali nei log di analytics.
        probes.AddText("anno e mese di nascita", "1977-03");
        probes.AddNumber("potenza dello stream", StreamPower);
        probes.AddNumber("frequenza cardiaca dello stream", StreamHeartRate);
        return probes;
    }

    private static async Task SeedProfileAsync(EndToEndSystem system)
    {
        var since = AnalyticsSupport.Iso(AnalyticsSupport.DayOf(AnalyticsSupport.DayAt(120)));
        await system.PutProfileValueAsync("weight", since, double.Parse(Weight, System.Globalization.CultureInfo.InvariantCulture));
        await system.PutProfileValueAsync("height", since, double.Parse(Height, System.Globalization.CultureInfo.InvariantCulture));
        await system.PutProfileValueAsync("hr_max", since, double.Parse(HeartRateMax, System.Globalization.CultureInfo.InvariantCulture));
        await system.PutProfileValueAsync("hr_rest", since, double.Parse(HeartRateRest, System.Globalization.CultureInfo.InvariantCulture));
        await system.PutProfileValueAsync("ftp", since, double.Parse(Ftp, System.Globalization.CultureInfo.InvariantCulture));
        await system.PutProfileValueAsync("birth_date", since, BirthDate);
        await system.PutProfileValueAsync("sex", since, Sex);
    }

    /// <summary>
    /// Log (tutti i servizi: i valori e gli identificativi del profilo non compaiono mai) e tracce; l'identificativo della persona (formati D e N)
    /// si cerca nei soli servizi di analytics, activities e gateway (identity lo conosce per ragioni sue).
    /// </summary>
    private static void AssertNothingFound(EndToEndSystem system, AnalyticsSupport.SpanRecorder spans, PrivacyProbes probes)
    {
        var entries = system.Logs.Entries;
        Assert.Contains(entries, e => e.Service == "analytics");
        var traces = spans.AsEntries();
        Assert.True(traces.Count > 20, $"pochi span catturati: {traces.Count}");

        var findings = probes.Find(entries).Concat(probes.Find(traces)).Distinct().Take(20).ToList();
        Assert.True(findings.Count == 0, $"Dati del profilo, dello stream o identificativi nei log o nelle tracce ({findings.Count}):\n{string.Join('\n', findings)}");

        var persons = new PrivacyProbes();
        persons.AddText("identificativo della persona (D)", system.UserId.ToString("D"));
        persons.AddText("identificativo della persona (N)", system.UserId.ToString("N"));
        var scoped = entries.Where(e => AnalyticsServices.Contains(e.Service)).ToList();
        var personFindings = persons.Find(scoped).Concat(persons.Find(traces)).Distinct().Take(20).ToList();
        Assert.True(personFindings.Count == 0, $"Identificativo della persona nei log o nelle tracce ({personFindings.Count}):\n{string.Join('\n', personFindings)}");
    }
}
