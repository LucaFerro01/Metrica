using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Metrica.IntegrationTests.Files;
using Metrica.IntegrationTests.Support;
using Metrica.TestInfrastructure;

namespace Metrica.IntegrationTests.Scenarios;

/// <summary>
/// REQ-034: nei log dei TRE servizi (messaggi, valori di stato, scope, eccezioni; tutti i livelli, fino a Trace) non compaiono
/// coordinate GPS, valori di frequenza cardiaca o potenza, contenuto o nome dei file, corpo degli eventi. Gli stessi controlli
/// girano alla fine degli altri scenari (file grandi, errori, DLQ, NATS fermo); qui un percorso che li tocca tutti con valori
/// distintivi (FC 173 e 171, potenza 389 e 387).
/// </summary>
[Collection(E2eCollection.Name)]
public sealed class LogPrivacyTests(TimescaleFixture db, NatsFixture nats, Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public async Task Req034_ImportDuplicateErrorsAndDeadLetter_LeaveNoPersonalDataInTheLogs()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats);

        var gpx = new GpxTrack
        {
            Seed = Guid.NewGuid(),
            Points = 400,
            Start = new DateTimeOffset(2024, 8, 1, 6, 0, 0, TimeSpan.Zero),
            ConstantHeartRate = 173,
            ConstantPower = 389,
        }.Build();
        var fit = new FitRide { Seed = Guid.NewGuid(), ConstantHeartRate = 171, ConstantPower = 387 }.Build();

        Expect.Status(HttpStatusCode.Accepted, await system.UploadAsync(gpx));
        Expect.Status(HttpStatusCode.Accepted, await system.UploadAsync(fit));
        Expect.Status(HttpStatusCode.OK, await system.UploadAsync(gpx));   // duplicato
        var item = await system.Api.WaitForActivityAsync(gpx.Sha256);
        await system.Api.WaitForActivityAsync(fit.Sha256);
        await system.Api.DetailOfAsync(item.Id);
        Expect.Status(HttpStatusCode.NotFound, await system.Api.DetailAsync(Guid.NewGuid()));

        // File non validi con dati veri dentro (GPX troncato, FIT falso) e con un nome distintivo.
        var broken = Encoding.UTF8.GetString(gpx.Content);
        var truncated = new GeneratedFile($"troncato-{Guid.NewGuid():N}.gpx", Encoding.UTF8.GetBytes(broken[..(broken.Length / 3)]), gpx.Probes);
        Expect.Status(HttpStatusCode.UnprocessableEntity, await system.UploadAsync(truncated));
        var fake = new GeneratedFile($"finto-{Guid.NewGuid():N}.fit", Encoding.UTF8.GetBytes(broken[..2000]), gpx.Probes);
        Expect.Status(HttpStatusCode.UnprocessableEntity, await system.UploadAsync(fake));
        var text = new GeneratedFile($"note-{Guid.NewGuid():N}.txt", gpx.Content, gpx.Probes);
        Expect.Status(HttpStatusCode.UnsupportedMediaType, await system.UploadAsync(text));

        // Eventi non elaborabili con contenuto distintivo: finiscono in DLQ, ma il loro contenuto non va nei log.
        var marker = $"segreto-{Guid.NewGuid():N}";
        system.Protect(new PrivacyProbes().AddText("contenuto dell'evento non elaborabile", marker));
        await system.NatsProbe.PublishEventAsync(Encoding.UTF8.GetBytes($"{{ non json {marker} {gpx.Probes.Count}"));
        var invalid = EventFactory.Mutate(
            EventFactory.Valid(system.UserId, externalId: $"hash-{marker}"),
            root => root["data"]!["stream"]!["latitude"]!.AsArray().RemoveAt(0));
        await system.NatsProbe.PublishEventAsync(invalid);
        await Eventually.ValueAsync(
            () => system.NatsProbe.DlqCountAsync(), count => count >= 2, Eventually.Normal, "i due messaggi non elaborabili sono in DLQ");

        // Nel database e' arrivato tutto, e i log non sono vuoti (anche di livello Debug/Trace): il controllo non passa a vuoto.
        Assert.True(system.Logs.Count > 50, $"pochi log catturati: {system.Logs.Count}");
        Assert.Contains(system.Logs.Entries, e => e.Service == "ingestion");
        Assert.Contains(system.Logs.Entries, e => e.Service == "activities");
        Assert.Contains(system.Logs.Entries, e => e.Service == "gateway");

        foreach (var group in system.Logs.Entries.GroupBy(e => (e.Service, e.Level)).OrderBy(g => g.Key.Service).ThenBy(g => g.Key.Level))
        {
            output.WriteLine($"{group.Key.Service,-10} {group.Key.Level,-11} {group.Count()} voci");
        }

        output.WriteLine($"Ricerche eseguite su ogni voce: {system.PrivacyProbeCount}.");
        system.AssertLogsContainNoPersonalData();
    }
}

/// <summary>
/// Dimostra che il controllo sui log NON passa a vuoto: lo stesso provider dei test cattura e il rilevatore segnala una perdita
/// in ogni forma (messaggio, valore di stato, scope, eccezione, altro separatore decimale, altra precisione) e non segnala il
/// rumore innocuo (tempi in ms, porte, identificativi).
/// </summary>
public sealed class LogLeakDetectorTests
{
    private static readonly GpxTrack Track = new()
    {
        Seed = Guid.NewGuid(),
        Points = 200,
        Start = new DateTimeOffset(2024, 8, 1, 6, 0, 0, TimeSpan.Zero),
        ConstantHeartRate = 173,
        ConstantPower = 389,
    };

    [Fact]
    public void EveryKindOfLeak_IsDetected()
    {
        var probes = Track.Probes("giro.gpx");
        var lat = Track.ExpectedLatitude(0);
        var lon = Track.ExpectedLongitude(0);
        var (logger, sink) = NewLogger();

        logger.LogInformation("Punto {Latitude}", lat);                                                      // messaggio
        logger.LogInformation("Letto un punto");
        using (logger.BeginScope(new Dictionary<string, object> { ["lat"] = lat.ToString("F7", System.Globalization.CultureInfo.GetCultureInfo("it-IT")) }))
        {
            logger.LogInformation("Elaborazione in corso");                                                  // valore di scope, virgola come separatore
        }

        logger.Log(LogLevel.Information, new EventId(1), new List<KeyValuePair<string, object?>> { new("hr", 173) }, null, (_, _) => "Frequenza non nel messaggio");
        logger.LogError(new InvalidOperationException($"errore con {Track.NameMarker}"), "Fallito");          // eccezione
        logger.LogWarning("coordinata troncata {Value}", lat.ToString("F4", System.Globalization.CultureInfo.InvariantCulture));
        logger.LogDebug("potenza {Power} W", 389);
        logger.LogTrace("{Event}", "{\"timeOffsetSeconds\":[0,1,2]}");
        logger.LogInformation("longitudine {Longitude}", lon);

        var findings = probes.Find(sink.Entries);

        Assert.Equal(9, sink.Entries.Count);
        foreach (var index in Enumerable.Range(0, sink.Entries.Count).Except([1]))
        {
            Assert.True(
                probes.Find([sink.Entries[index]]).Count > 0,
                $"voce {index} non rilevata: {sink.Entries[index].Text}");
        }

        Assert.NotEmpty(findings);
        Assert.Empty(probes.Find([sink.Entries[1]]));   // la voce senza dati non e' un falso positivo
    }

    [Theory]
    [InlineData("Frequenza media 173.0")]
    [InlineData("Frequenza 173bpm")]
    [InlineData("Potenza 389W")]
    [InlineData("Valori [170,173,175]")]
    [InlineData("Valori [170, 173, 175]")]
    [InlineData("heartRate=173")]
    public void NumberVariants_AreDetected(string line)
    {
        var probes = new PrivacyProbes().AddNumber("frequenza cardiaca", 173).AddNumber("potenza", 389);
        var (logger, sink) = NewLogger();

        logger.LogInformation("{Line}", line);

        Assert.NotEmpty(probes.Find(sink.Entries));
    }

    [Fact]
    public void CoordinatePairs_AreDetected_ButNotDigitsOfALongerNumber()
    {
        // "41.1234,12.5": il secondo valore dopo la virgola e' una coordinata; "145.1234" non e' 45.1234.
        var longitude = new PrivacyProbes().AddCoordinate("longitudine", 12.5);
        var latitude = new PrivacyProbes().AddCoordinate("latitudine", 45.1234567);
        var (logger, sink) = NewLogger();

        logger.LogInformation("Punto 41.1234,12.5");
        logger.LogInformation("Valore 145.1234");
        logger.LogInformation("Punto 45,1234567 (it-IT)");

        // Una coordinata esatta con pochi decimali (45.1) non e' il prefisso di un tempo in ms (45.1358ms, 45,1358), ma si vede da sola.
        var shortLatitude = new PrivacyProbes().AddCoordinate("latitudine", 45.1);
        logger.LogInformation("Socket.ReceiveAsync Size: 43 Elapsed: 45.1358ms ElapsedMs=45,1358");
        logger.LogInformation("Punto 45.1 e 9.1");
        logger.LogInformation("Punto 45,1;9,1");
        Assert.Empty(shortLatitude.Find([sink.Entries[3]]));
        Assert.NotEmpty(shortLatitude.Find([sink.Entries[4]]));
        Assert.NotEmpty(shortLatitude.Find([sink.Entries[5]]));

        Assert.NotEmpty(longitude.Find([sink.Entries[0]]));
        Assert.Empty(latitude.Find([sink.Entries[1]]));
        Assert.NotEmpty(latitude.Find([sink.Entries[2]]));
    }

    [Fact]
    public void HarmlessNoise_IsNotFlagged()
    {
        var probes = Track.Probes("giro.gpx");
        var (logger, sink) = NewLogger();

        logger.LogInformation("Request finished HTTP/1.1 POST http://127.0.0.1:50173/uploads - 202 - 173.2518ms");
        logger.LogInformation("Socket.ReceiveAsync Size: 71 Elapsed: 173,1861 (it-IT) e 173.1861 (invariante)");
        logger.LogInformation("Socket.ReceiveAsync Size: 20196 Elapsed: 173.104ms || state: Size=20196; ElapsedMs=173.104");
        logger.LogInformation("Executed DbCommand (173ms) [Parameters=[], CommandType='Text', CommandTimeout='30']");
        logger.LogInformation("Connection id \"0HN5173A\" accepted on 127.0.0.1:38917");
        logger.LogInformation("Evento {EventId} del consumatore activities-activity-imported ({Sequence})", Guid.NewGuid(), 17389);
        logger.LogInformation("Model: a.ElapsedSeconds, a.AvgHeartRate, Activity.AvgPowerWatts");
        logger.LogInformation("Elapsed 173ms; 12,173 e 0.173 e 1173 sono altri numeri; porta 127.0.0.1:50173");
        logger.LogInformation("Punto 145.1234 e 1,145.1234");
        logger.LogInformation("ParentId=173f0ec59556b5cb ConnectionId=0HNQ389ABC SpanId=389a1b2c3d4e5f60");

        Assert.Empty(probes.Find(sink.Entries));
    }

    // ---- DEC-009: nei log di trasporto di NATS contatori, durate e nomi casuali coincidono con i valori di prova ----------------

    [Theory]
    [InlineData("Connect: ClientId = 230, Verbose = False")]
    [InlineData("Socket.ReceiveAsync Size: 71 ElapsedMs=230,305")]
    [InlineData("Subscribe _INBOX.4kQz7mVbU9.1")]
    public void NatsTransportNoise_IsNotFlagged_EvenAfterMerge(string line)
    {
        var probes = new PrivacyProbes().AddNumber("potenza", 230).AddCoordinate("longitudine", 9.1);
        var (logger, sink) = NewLogger("NATS.Client.Core.NatsConnection");

        logger.LogTrace("{Line}", line);

        Assert.Empty(probes.Find(sink.Entries));
        Assert.Empty(new PrivacyProbes().Merge(probes).Find(sink.Entries));

        // Controllo positivo: la stessa riga, fuori da NATS, e' segnalata.
        var (serviceLogger, serviceSink) = NewLogger("Metrica.Activities.Consumer");
        serviceLogger.LogTrace("{Line}", line);
        Assert.NotEmpty(probes.Find(serviceSink.Entries));
    }

    [Fact]
    public void NatsTransportCategory_StillFlags_SecretsJwtEmailPreciseCoordinatesAndFileFragments_EvenAfterMerge()
    {
        var probes = new PrivacyProbes().AddJwtPattern().AddEmailPattern().AddCoordinate("latitudine", 45.1234567).AddText("nome del file", "giro-segreto.gpx");
        probes.AddSecret("password", "pw-0123456789abcdef");
        var merged = new PrivacyProbes().Merge(probes);
        var (logger, sink) = NewLogger("NATS.Client.Core.NatsConnection");

        logger.LogTrace("password pw-0123456789abcdef");
        logger.LogTrace("token {Token}", SampleJwt);
        logger.LogTrace("punto 45.1235");          // 4 decimali (arrotondata)
        logger.LogTrace("punto 45,1234567");       // 7 decimali, virgola
        logger.LogTrace("file giro-segreto.gpx");
        logger.LogTrace("utente atleta@example.test");

        Assert.Equal(6, sink.Entries.Count);
        foreach (var entry in sink.Entries)
        {
            Assert.NotEmpty(probes.Find([entry]));
            Assert.NotEmpty(merged.Find([entry]));
        }

        Assert.Equal(probes.Count, merged.Count);
        Assert.Equal(1, merged.SecretCount);
    }

    [Theory]
    [InlineData("Metrica.Activities.Consumer", "ClientId = 230,")]
    [InlineData("Metrica.Activities.Consumer", "longitudine 9.1")]
    [InlineData("Metrica.NATS.Client.Adapter", "potenza 230")]   // conta il prefisso, non la presenza del nome
    public void OtherCategories_StillFlag_NumbersAndShortCoordinates_EvenAfterMerge(string category, string line)
    {
        var probes = new PrivacyProbes().AddNumber("potenza", 230).AddCoordinate("longitudine", 9.1);
        var (logger, sink) = NewLogger(category);

        logger.LogTrace("{Line}", line);

        Assert.NotEmpty(probes.Find(sink.Entries));
        Assert.NotEmpty(new PrivacyProbes().Merge(probes).Find(sink.Entries));
    }

    private const string SampleJwt =
        "eyJhbGciOiJSUzI1NiIsImtpZCI6InRlc3QiLCJ0eXAiOiJhdCtqd3QifQ.eyJzdWIiOiIxMjM0NTY3OC0xMjM0LTEyMzQtMTIzNC0xMjM0NTY3ODkwYWIifQ.c2lnbmF0dXJlLWRpLXByb3ZhLTAxMjM0NTY3ODk";

    [Fact]
    public void AnyJwt_IsDetected_InMessageStateScopeAndException_WithoutKnowingItsValue()
    {
        var probes = new PrivacyProbes().AddJwtPattern();
        var (logger, sink) = NewLogger();

        logger.LogInformation("Authorization: Bearer {Token}", SampleJwt);                                       // messaggio
        logger.Log(LogLevel.Debug, new EventId(2), new List<KeyValuePair<string, object?>> { new("t", SampleJwt) }, null, (_, _) => "senza token");   // stato
        using (logger.BeginScope(new Dictionary<string, object> { ["id_token"] = SampleJwt }))
        {
            logger.LogInformation("In uno scope");                                                              // scope
        }

        logger.LogError(new InvalidOperationException("token " + SampleJwt[..70]), "Fallito");                   // eccezione, token troncato

        Assert.Equal(4, sink.Entries.Count);
        foreach (var entry in sink.Entries)
        {
            Assert.NotEmpty(probes.Find([entry]));
        }
    }

    [Fact]
    public void Jwt_DoesNotFlag_WordsThatOnlyLookLikeOne()
    {
        var probes = new PrivacyProbes().AddJwtPattern();
        var (logger, sink) = NewLogger();

        logger.LogInformation("Il prefisso eyJ da solo, oppure eyJ.abc, non e' un token");
        logger.LogInformation("Chiave eyJhbGci senza punto e senza firma");
        logger.LogInformation("Request finished HTTP/1.1 GET http://127.0.0.1:5083/.well-known/jwks - 200");
        logger.LogInformation("Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerHandler: token validato per {Audience}", "metrica-ingestion");
        logger.LogInformation("Evento {EventId} utente {UserId}", Guid.NewGuid(), Guid.NewGuid());

        Assert.Empty(probes.Find(sink.Entries));
    }

    [Fact]
    public void AnyEmailAddress_IsDetected_ButNotWordsWithAnAtSign()
    {
        var probes = new PrivacyProbes().AddEmailPattern();
        var (logger, sink) = NewLogger();

        logger.LogInformation("Registrazione di {Email}", "mario.rossi+prova@esempio.test");
        logger.Log(LogLevel.Information, new EventId(3), new List<KeyValuePair<string, object?>> { new("Email", "UTENTE-1@Esempio.IT") }, null, (_, _) => "senza email");
        logger.LogError(new InvalidOperationException("duplicato per x_y-z@sub.dominio.example.com"), "Fallito");
        var positives = sink.Entries.Count;

        logger.LogInformation("Pacchetto Microsoft.Extensions.Logging@10.0.1 e Foo@1.2.3");
        logger.LogInformation("Parametro @p0 = 5 alle 12:00 @ casa; utente@localhost; a@b");
        logger.LogInformation("Executed DbCommand [Parameters=[@id='abc'], CommandType='Text']");

        Assert.Equal(3, positives);
        foreach (var entry in sink.Entries.Take(positives))
        {
            Assert.NotEmpty(probes.Find([entry]));
        }

        Assert.Empty(probes.Find(sink.Entries.Skip(positives)));
    }

    [Fact]
    public void RegisteredSecrets_AreDetected_InEveryForm_ShortOrUnrelatedValuesAreNot()
    {
        var probes = new PrivacyProbes();
        Assert.True(probes.AddSecret("password", "pw-0123456789abcdef"));
        Assert.True(probes.AddSecret("state", "CfDJ8+/state=="));
        Assert.True(probes.AddSecret("codice", "code-9f8e7d6c5b4a"));
        Assert.False(probes.AddSecret("password", "pw-0123456789abcdef"));   // gia' registrato
        Assert.False(probes.AddSecret("password", "corta"));                 // troppo corto: input banale del test
        Assert.False(probes.AddSecret("password", null));
        Assert.Equal(3, probes.SecretCount);
        var (logger, sink) = NewLogger();

        logger.LogInformation("Accesso con password {Password}", "pw-0123456789abcdef");                  // messaggio
        logger.LogInformation("GET /external/strava/callback?code=code-9f8e7d6c5b4a&state=CfDJ8%2B%2Fstate%3D%3D HTTP/1.1");   // query (percentuale)
        logger.Log(LogLevel.Debug, new EventId(4), new List<KeyValuePair<string, object?>> { new("State", "CfDJ8+/state==") }, null, (_, _) => "senza valori");   // stato
        using (logger.BeginScope(new Dictionary<string, object> { ["Code"] = "code-9f8e7d6c5b4a" }))
        {
            logger.LogInformation("In uno scope");                                                          // scope
        }

        logger.LogError(new InvalidOperationException("password pw-0123456789abcdef"), "Fallito");          // eccezione
        var positives = sink.Entries.Count;

        logger.LogInformation("Una frase con la parola corta e un pw-012345 diverso, e code-9f8e7d6c5b4 senza l'ultimo carattere");
        logger.LogInformation("Maiuscole diverse: PW-0123456789ABCDEF");   // il confronto e' esatto

        Assert.Equal(5, positives);
        foreach (var entry in sink.Entries.Take(positives))
        {
            Assert.NotEmpty(probes.Find([entry]));
        }

        Assert.Empty(probes.Find(sink.Entries.Skip(positives)));
    }

    [Fact]
    public void Merge_CarriesTheSecrets_AndASecretAlreadyKnownIsNotRegisteredTwice()
    {
        var first = new PrivacyProbes();
        first.AddSecret("password", "pw-aaaaaaaaaaaa");
        var second = new PrivacyProbes().Merge(first);
        Assert.Equal(1, second.SecretCount);
        Assert.False(second.AddSecret("password", "pw-aaaaaaaaaaaa"));
        var (logger, sink) = NewLogger();
        logger.LogInformation("password pw-aaaaaaaaaaaa");

        Assert.NotEmpty(second.Find(sink.Entries));
    }

    [Fact]
    public async Task BrowserSession_RegistersEveryPasswordItSends_FailedAttemptsAndNewPasswordsIncluded()
    {
        // Nessun server: la richiesta fallisce, ma le password sono registrate prima dell'invio (e quelle banali no).
        var probes = new PrivacyProbes();
        using var browser = new BrowserSession("http://127.0.0.1:1", "http://localhost:1", secrets: probes);
        Assert.Equal(1, probes.SecretCount);   // la password dell'utente, gia' dal costruttore

        await Assert.ThrowsAnyAsync<HttpRequestException>(() => browser.PostIdentityAsync("account/login", new { email = "x@esempio.test", password = "password-sbagliata-123" }));
        await Assert.ThrowsAnyAsync<HttpRequestException>(
            () => browser.PostIdentityAsync("account/password", new { currentPassword = "attuale-sbagliata-123", newPassword = "nuova-password-0123456789" }));
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => browser.PostIdentityAsync("account/password", new { currentPassword = browser.Password, newPassword = "corta" }));

        Assert.Equal(4, probes.SecretCount);
        var (logger, sink) = NewLogger();
        logger.LogInformation("{Value}", "password-sbagliata-123");
        logger.LogInformation("{Value}", "attuale-sbagliata-123");
        logger.LogInformation("{Value}", "nuova-password-0123456789");
        logger.LogInformation("{Value}", browser.Password);
        foreach (var entry in sink.Entries)
        {
            Assert.NotEmpty(probes.Find([entry]));
        }
    }

    [Fact]
    public void Findings_NeverContainTheSensitiveValueOrTheLogExcerptThatHoldsIt()
    {
        var probes = new PrivacyProbes().AddJwtPattern().AddEmailPattern();
        probes.AddSecret("password", "pw-0123456789abcdef");
        var (logger, sink) = NewLogger();
        logger.LogInformation("password pw-0123456789abcdef, email mario.rossi@esempio.test, token {Token}", SampleJwt);

        var findings = probes.Find(sink.Entries);

        Assert.Equal(3, findings.Count);
        Assert.All(findings, f =>
        {
            Assert.DoesNotContain("pw-0123456789abcdef", f, StringComparison.Ordinal);
            Assert.DoesNotContain("mario.rossi", f, StringComparison.Ordinal);
            Assert.DoesNotContain("eyJhbGciOiJSUzI1NiIs", f, StringComparison.Ordinal);
            Assert.DoesNotContain("password pw", f, StringComparison.Ordinal);
        });
        Assert.Contains(findings, f => f.Contains("<valore registrato #1>", StringComparison.Ordinal));
    }

    [Fact]
    public void EmailSecrets_AreDetected_InEveryForm_WithAnyCase()
    {
        var probes = new PrivacyProbes();
        Assert.True(probes.AddSecret("email", "Mario.Rossi+prova@esempio.test", ignoreCase: true));
        var (logger, sink) = NewLogger();

        logger.LogInformation("email {Email}", "Mario.Rossi+prova@esempio.test");                 // cosi' com'e'
        logger.LogInformation("GET /x?email=Mario.Rossi%2Bprova%40esempio.test");                    // query
        logger.LogInformation("body {Body}", "{\"email\":\"Mario.Rossi\u002Bprova@esempio.test\"}");   // JSON con escape
        logger.LogInformation("in maiuscolo MARIO.ROSSI+PROVA@ESEMPIO.TEST");                        // maiuscole diverse
        logger.LogInformation("un'altra email altro.utente@esempio.test");

        foreach (var entry in sink.Entries.Take(4))
        {
            Assert.NotEmpty(probes.Find([entry]));
        }

        Assert.Empty(probes.Find([sink.Entries[4]]));
    }

    // ---- strava-sync T15 (REQ-004, REQ-026): i valori e i pattern della sincronizzazione Strava ----------------------------------

    private const string PathSecret = "wh-0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string VerifyToken = "vt-fedcba9876543210fedcba9876543210";
    private const string StravaToken = "acc-aaaabbbbccccddddeeeeffff00001111";
    private const string ActivityName = "Giro del Lago Segreto 7f3a";

    [Fact]
    public void StravaPatterns_DetectOpaqueBearerTokens_TheWebhookPathSecretAndTheChallengeParameters_InEveryKindOfEntry()
    {
        var probes = new PrivacyProbes().AddStravaPatterns();
        var (logger, sink) = NewLogger();

        logger.LogInformation("Authorization: Bearer {Token}", StravaToken);                                         // token opaco: non e' un JWT
        logger.LogInformation("Request starting POST http://127.0.0.1:5083/webhooks/strava/{Secret}", PathSecret);   // percorso con il segreto
        logger.LogInformation("GET /WEBHOOKS/Strava/qualunque-cosa HTTP/1.1");                                        // maiuscole e segmento qualunque
        logger.LogInformation("GET /webhooks/strava?hub.mode=subscribe&hub.verify_token=abc&hub.challenge=xyz");      // sfida con valori
        logger.LogInformation("GET /x?hub.challenge%3Dxyz hub.verify_token%3Dabc");                                   // con percentuale
        logger.Log(LogLevel.Debug, new EventId(5), new List<KeyValuePair<string, object?>> { new("Path", "/webhooks/strava/" + PathSecret) }, null, (_, _) => "senza segreto");   // stato
        using (logger.BeginScope(new Dictionary<string, object> { ["RequestPath"] = "/webhooks/strava/" + PathSecret }))
        {
            logger.LogInformation("In uno scope");                                                                   // scope
        }

        logger.LogError(new InvalidOperationException("Bearer " + StravaToken), "Fallito");                           // eccezione

        Assert.Equal(8, sink.Entries.Count);
        foreach (var index in Enumerable.Range(0, sink.Entries.Count))
        {
            Assert.True(probes.Find([sink.Entries[index]]).Count > 0, $"voce {index} non rilevata: {sink.Entries[index].Text}");
        }

        Assert.All(probes.Find(sink.Entries), f =>
        {
            Assert.DoesNotContain(PathSecret, f, StringComparison.Ordinal);
            Assert.DoesNotContain(StravaToken, f, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void StravaPatterns_DoNotFlag_TheMaskedPathRouteTemplatesOrWordsThatOnlyLookLikeThem()
    {
        var probes = new PrivacyProbes().AddStravaPatterns().AddWebhookBody();
        var (logger, sink) = NewLogger();

        logger.LogInformation("POST /webhooks/strava/* 200");                                   // percorso mascherato (span)
        logger.LogInformation("Route strava-webhook: {Template}", "/webhooks/strava/{**remainder}");          // modello della rotta del gateway
        logger.LogInformation("Percorso /webhooks/strava senza segmento");
        logger.LogInformation("Schema Bearer, Bearer authentication e Bearer was not authenticated");   // nessun valore lungo dopo Bearer
        logger.LogInformation("Il parametro hub e il valore challenge, verify_token da solo");
        logger.LogInformation("Model: w.OwnerId, e.object_id, e.owner_id, Executed DbCommand [Parameters=[@owner_id='?']]");   // modello di EF Core

        Assert.Empty(probes.Find(sink.Entries));
    }

    [Fact]
    public void WebhookBody_IsDetected_ByTheNamesOfItsJsonFields()
    {
        var probes = new PrivacyProbes().AddWebhookBody();
        var (logger, sink) = NewLogger();

        logger.LogInformation("Evento {Body}", "{\"aspect_type\":\"create\",\"event_time\":1700000000,\"object_id\":42,\"object_type\":\"activity\",\"owner_id\":7,\"subscription_id\":9,\"updates\":{}}");
        logger.Log(LogLevel.Trace, new EventId(6), new List<KeyValuePair<string, object?>> { new("body", "{\"updates\":{\"title\":\"x\"}}") }, null, (_, _) => "senza corpo");
        logger.LogError(new InvalidOperationException("corpo {\"owner_id\":7}"), "Fallito");

        foreach (var entry in sink.Entries)
        {
            Assert.NotEmpty(probes.Find([entry]));
        }
    }

    [Fact]
    public void StravaValues_PathSecretVerifyTokenTokensAndNames_AreDetected_InTheFormsALogCouldHoldThem()
    {
        var probes = new PrivacyProbes();
        Assert.True(probes.AddSecret("segreto del percorso", PathSecret));
        Assert.True(probes.AddSecret("token di verifica", VerifyToken));
        Assert.True(probes.AddSecret("token di Strava", StravaToken));
        probes.AddText("nome di un'attivita'", ActivityName);
        var (logger, sink) = NewLogger();

        logger.LogInformation("Inoltro a /webhooks/strava/{Secret}", PathSecret);
        logger.LogInformation("GET /webhooks/strava/x?hub.verify_token={Token}", Uri.EscapeDataString(VerifyToken));
        logger.LogInformation("Risposta con {Body}", "{\"access_token\":\"" + StravaToken + "\"}");
        logger.Log(LogLevel.Debug, new EventId(7), new List<KeyValuePair<string, object?>> { new("Name", ActivityName.ToUpperInvariant()) }, null, (_, _) => "senza nome");   // maiuscole diverse
        logger.LogError(new InvalidOperationException("attivita' " + ActivityName), "Fallito");
        var positives = sink.Entries.Count;
        logger.LogInformation("Un percorso diverso /webhooks/strava/* e un token diverso acc-aaaabbbbccccddddeeeeffff0000");

        foreach (var entry in sink.Entries.Take(positives))
        {
            Assert.NotEmpty(probes.Find([entry]));
        }

        Assert.Empty(probes.Find(sink.Entries.Skip(positives)));
    }

    [Fact]
    public void TheLedgerCheck_FlagsAnInjectedLeak_AndIsCleanOnceItIsRemoved()
    {
        var probes = new PrivacyProbes().AddJwtPattern().AddEmailPattern().AddStravaPatterns().AddWebhookBody();
        probes.AddSecret("token di Strava", StravaToken);
        probes.AddSecret("segreto del percorso", PathSecret);
        probes.AddText("nome di un segmento", ActivityName);

        // Un log di ciascuno dei quattro servizi, senza dati sensibili: il controllo non passa a vuoto e non trova nulla.
        static LogSink FourServices(Action<ILogger>? extra = null)
        {
            var sink = new LogSink();
            foreach (var service in new[] { "identity", "ingestion", "activities", "gateway" })
            {
                var factory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(sink.ProviderFor(service)));
                var logger = factory.CreateLogger("prova");
                logger.LogInformation("Servizio {Service} avviato", service);
                if (service == "ingestion")
                {
                    extra?.Invoke(logger);
                }
            }

            return sink;
        }

        Assert.Empty(LogLeakLedger.Evaluate("pulito", FourServices().Entries, probes));

        // Perdite iniettate, una per tipo di valore: ciascuna e' rilevata e il rapporto non contiene il valore.
        foreach (var inject in new Action<ILogger>[]
        {
            logger => logger.LogDebug("Strava: richiesta inviata con Authorization {Token}", "Bearer " + StravaToken),
            logger => logger.LogInformation("Richiesta a /webhooks/strava/{Secret}", PathSecret),
            logger => logger.LogWarning("Segmento {Name}", ActivityName),
            logger => logger.LogInformation("Evento {Body}", "{\"owner_id\":7}"),
        })
        {
            var leaking = LogLeakLedger.Evaluate("con perdita", FourServices(inject).Entries, probes);
            Assert.NotEmpty(leaking);
            Assert.All(leaking, problem =>
            {
                Assert.DoesNotContain(StravaToken, problem, StringComparison.Ordinal);
                Assert.DoesNotContain(PathSecret, problem, StringComparison.Ordinal);
            });
        }

        // Rimossa la perdita, il controllo torna pulito.
        Assert.Empty(LogLeakLedger.Evaluate("rimossa", FourServices().Entries, probes));

        // Il controllo non passa a vuoto: senza il log di un servizio, o senza valori registrati, e' esso stesso un problema.
        var onlyOne = new LogSink();
        LoggerFactory.Create(b => b.AddProvider(onlyOne.ProviderFor("gateway"))).CreateLogger("prova").LogInformation("solo il gateway");
        Assert.Equal(3, LogLeakLedger.Evaluate("a vuoto", onlyOne.Entries, probes).Count);
        Assert.Contains(LogLeakLedger.Evaluate("senza valori", FourServices().Entries, new PrivacyProbes()), p => p.Contains("nessun valore sensibile", StringComparison.Ordinal));
    }

    private static (ILogger Logger, LogSink Sink) NewLogger(string category = "prova")
    {
        var sink = new LogSink();
        var factory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(sink.ProviderFor("prova")));
        return (factory.CreateLogger(category), sink);
    }
}
