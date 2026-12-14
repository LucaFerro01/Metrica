using System.Net;
using Metrica.Contracts;
using Metrica.IntegrationTests.Support;
using Metrica.TestInfrastructure;

namespace Metrica.IntegrationTests.Scenarios;

/// <summary>
/// analytics T16, AC-018 (lato servizio) e AC-020 con i servizi veri: il cambio di una soglia dal gateway (sessione BFF e intestazione anti-CSRF)
/// avvia il ricalcolo in background, lo stato passa da <c>recomputing</c> a <c>idle</c> e i risultati cambiano; una scrittura senza l'intestazione
/// e' rifiutata; il token di un altro utente, di un'altra audience o l'assenza di token non danno dati ne' dettagli.
/// </summary>
[Collection(E2eCollection.Name)]
[Trait("Category", AnalyticsSupport.Category)]
public sealed class AnalyticsApiSecurityTests(TimescaleFixture db, NatsFixture nats)
{
    private const int Points = 601;
    private const int Activities = 50;   // 10 lotti da 5: il lavoro dura piu' del controllo dello stato subito dopo la scrittura

    [Fact]
    public async Task Ac018_Ac020_ChangingTheFtp_StartsTheRecompute_StatusGoesFromRecomputingToIdle_AndTheResultsChange()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, AnalyticsSupport.Options);
        var since = AnalyticsSupport.Iso(AnalyticsSupport.DayOf(AnalyticsSupport.DayAt(120)));
        await system.PutProfileValueAsync("ftp", since, 250);
        await system.WaitForIdleAsync();

        var user = system.UserId;
        var ids = new List<Guid>();
        for (var i = 0; i < Activities; i++)
        {
            var id = Guid.NewGuid();
            ids.Add(id);
            var snapshot = AnalyticsSupport.Snapshot(id, "strava", "ext-" + id.ToString("N"), AnalyticsSupport.DayAt(1 + (i % 40), 5 + (i / 40)), Points, 250);
            await system.NatsProbe.PublishAsync(EventNames.ActivityStoredSubject, AnalyticsSupport.StoredEvent(user, snapshot, DateTimeOffset.UtcNow));
        }

        await system.WaitForAnalyticsActivitiesAsync(Activities);
        await system.WaitForPipelineAsync();
        await system.WaitForIdleAsync();
        var probe = ids[0];
        var tssAt250 = AnalyticsSupport.ExpectedConstantPowerTss(Points - 1, 250, 250);
        Assert.Equal(tssAt250, (await system.WaitForMetricsAsync(probe)).GetProperty("load").GetProperty("tss").GetDouble(), 0.5);
        Assert.True((await system.StatusAsync()).AlgorithmVersion > 0);

        // Senza l'intestazione anti-CSRF la scrittura e' rifiutata e nulla cambia.
        var rejected = await system.AnalyticsSendAsync(HttpMethod.Put, "/profile/values", new { kind = "ftp", validFrom = since, value = 200 }, csrf: false);
        Assert.Equal(HttpStatusCode.Forbidden, rejected.Status);
        Assert.Equal("idle", (await system.StatusAsync()).State);

        // Con l'intestazione la soglia cambia e parte il ricalcolo, visibile dallo stato.
        await system.PutProfileValueAsync("ftp", since, 200);
        var during = await system.StatusAsync();
        Assert.Equal("recomputing", during.State);
        Assert.True(during.OpenJobs > 0);
        var idle = await system.WaitForIdleAsync();
        Assert.Equal(0, idle.OpenJobs);

        // I risultati sono quelli della nuova soglia: per tutte le attivita' (anche l'ultima del lotto) e anche nel carico.
        var tssAt200 = AnalyticsSupport.ExpectedConstantPowerTss(Points - 1, 250, 200);
        Assert.True(tssAt200 > tssAt250 + 1);
        foreach (var id in ids)
        {
            var metrics = await system.MetricsAsync(id);
            Assert.Equal(tssAt200, metrics.GetProperty("load").GetProperty("tss").GetDouble(), 0.5);
            Assert.False(metrics.GetProperty("recomputing").GetBoolean());
        }

        Assert.Equal(0, await system.NatsProbe.DlqTotalAsync());
        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac020_OtherUsersOtherAudiencesAndMissingTokens_GetNoDataAndNoDetails()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, AnalyticsSupport.Options);
        await system.PutProfileValueAsync("ftp", AnalyticsSupport.Iso(AnalyticsSupport.DayOf(AnalyticsSupport.DayAt(90))), 250);
        var user = system.UserId;
        var id = Guid.NewGuid();
        var snapshot = AnalyticsSupport.Snapshot(id, "strava", "ext-" + id.ToString("N"), AnalyticsSupport.DayAt(2), Points, 250);
        await system.NatsProbe.PublishAsync(EventNames.ActivityStoredSubject, AnalyticsSupport.StoredEvent(user, snapshot, DateTimeOffset.UtcNow));
        await system.WaitForMetricsAsync(id);
        var path = $"/activities/{id}/metrics";

        // Un altro utente (sessione propria) non vede l'attivita': 404 identico a quello di un'attivita' inesistente, senza dettagli.
        using var other = await system.NewSignedInBrowserAsync();
        var foreign = await system.AnalyticsGetAsync(path, other);
        var missing = await system.AnalyticsGetAsync($"/activities/{Guid.NewGuid()}/metrics", other);
        Assert.Equal(HttpStatusCode.NotFound, foreign.Status);
        Assert.Equal(HttpStatusCode.NotFound, missing.Status);
        AssertNoDetails(foreign.Body, user, id);
        var otherProfile = await system.AnalyticsGetAsync("/profile", other);
        Assert.Equal(HttpStatusCode.OK, otherProfile.Status);
        Assert.DoesNotContain("250", otherProfile.Body, StringComparison.Ordinal);
        AssertNoDetails(otherProfile.Body, user, id);
        var otherRecords = await system.AnalyticsGetAsync("/records", other);
        Assert.Equal(HttpStatusCode.OK, otherRecords.Status);
        Assert.All(
            otherRecords.Document.GetProperty("items").EnumerateArray(),
            r => Assert.True(r.GetProperty("value").ValueKind == System.Text.Json.JsonValueKind.Null && r.GetProperty("activityId").ValueKind == System.Text.Json.JsonValueKind.Null));

        // Senza sessione: 401 dal gateway, senza dettagli.
        using var anonymous = system.NewBrowser();
        var noSession = await system.AnalyticsGetAsync(path, anonymous);
        Assert.Equal(HttpStatusCode.Unauthorized, noSession.Status);
        AssertNoDetails(noSession.Body, user, id);
        Assert.Equal(HttpStatusCode.Unauthorized, (await system.AnalyticsSendAsync(
            HttpMethod.Put, "/profile/values", new { kind = "ftp", validFrom = "2024-01-01", value = 100 }, browser: anonymous)).Status);

        // Direttamente sul servizio: nessun token, token di un'altra audience, token scaduto, token con altro soggetto.
        using var direct = new ServiceClient(system.Analytics!.Address);
        var none = await direct.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, none.Status);
        AssertNoDetails(none.Body, user, id);
        foreach (var audience in new[] { ApiAudiences.Activities, ApiAudiences.Ingestion, ApiAudiences.Identity })
        {
            var wrong = await direct.GetAsync(path, system.TokenHeader(user, audience));
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.Status);
            AssertNoDetails(wrong.Body, user, id);
        }

        var expired = await direct.GetAsync(path, system.TokenHeader(user, ApiAudiences.Analytics, TimeSpan.FromSeconds(-30)));
        Assert.Equal(HttpStatusCode.Unauthorized, expired.Status);
        var otherSubject = await direct.GetAsync(path, system.TokenHeader(Guid.NewGuid(), ApiAudiences.Analytics));
        Assert.Equal(HttpStatusCode.NotFound, otherSubject.Status);
        AssertNoDetails(otherSubject.Body, user, id);
        // Controllo positivo: il token giusto (audience analytics, utente giusto) legge, quindi i rifiuti sopra non erano un errore di rete.
        Expect.Status(HttpStatusCode.OK, await direct.GetAsync(path, system.TokenHeader(user, ApiAudiences.Analytics)));

        // L'identita' del client non conta: un X-User-Id o un userId in query di un altro utente non cambiano il soggetto.
        var spoofed = await direct.GetAsync(
            path + $"?userId={Guid.NewGuid()}", ("X-User-Id", Guid.NewGuid().ToString()), system.TokenHeader(Guid.NewGuid(), ApiAudiences.Analytics));
        Assert.Equal(HttpStatusCode.NotFound, spoofed.Status);

        Assert.Equal(0, await system.NatsProbe.DlqTotalAsync());
        system.AssertLogsContainNoPersonalData();
    }

    /// <summary>
    /// Una richiesta malformata (corpo dichiarato oltre il limite di Kestrel, mai inviato) su un endpoint che legge il corpo e' un errore del
    /// CLIENT: 413 di Kestrel, non il 500 fisso del gestore globale, e nessun log di errore.
    /// </summary>
    [Fact]
    public async Task ARequestWithAnOversizedDeclaredBody_Gets413NotAnInternalError_AndNoErrorLog()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, AnalyticsSupport.Options);
        var mark = system.Logs.Count;
        var uri = new Uri(system.Analytics!.Address);
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(uri.Host, uri.Port);
        var stream = tcp.GetStream();
        var token = system.TokenHeader(system.UserId, ApiAudiences.Analytics).Value;
        string[] headLines =
        [
            "PUT /profile/values HTTP/1.1",
            $"Host: {uri.Authority}",
            $"Authorization: {token}",
            "Content-Type: application/json",
            "Content-Length: 99999999",
            string.Empty,
            "{\"kind\":",
        ];
        var head = string.Join("\r\n", headLines);
        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(head));
        using var reader = new StreamReader(stream, System.Text.Encoding.ASCII);
        var statusLine = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));

        Assert.NotNull(statusLine);
        Assert.StartsWith("HTTP/1.1 4", statusLine, StringComparison.Ordinal);
        Assert.DoesNotContain(
            system.Logs.Entries.Skip(mark),
            e => e.Service == "analytics" && e.Level >= Microsoft.Extensions.Logging.LogLevel.Error);
        // Il servizio risponde ancora normalmente.
        Expect.Status(HttpStatusCode.OK, await system.AnalyticsGetAsync("/status"));
    }

    private static void AssertNoDetails(string body, Guid userId, Guid activityId)
    {
        Assert.DoesNotContain(userId.ToString(), body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(userId.ToString("N"), body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(activityId.ToString(), body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Exception", body, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", body, StringComparison.Ordinal);
        Assert.DoesNotContain("npgsql", body, StringComparison.OrdinalIgnoreCase);
    }
}
