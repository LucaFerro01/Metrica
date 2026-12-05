using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Metrica.IntegrationTests.Support;
using Metrica.TestInfrastructure;
using Xunit.Abstractions;

namespace Metrica.IntegrationTests.Scenarios;

/// <summary>
/// strava-sync T15, AC-015 (REQ-004, REQ-026): privacy dei log e delle tracce nella sincronizzazione Strava, sui quattro servizi veri.
/// I client HTTP verso Strava e verso identity non registrano URL, intestazioni di autorizzazione ne' token; il gateway sulla rotta pubblica
/// del webhook non registra il segreto del percorso, il token di verifica ne' i corpi; gli span non portano il segreto del percorso
/// (<c>url.path</c> mascherato). Il controllo generico di fine scenario (<see cref="LogLeakLedger"/>) vale comunque per ogni scenario.
/// </summary>
[Collection(E2eCollection.Name)]
[Trait("Category", "Privacy")]
[Trait("Category", StravaSyncSupport.Category)]
public sealed class StravaSyncPrivacyTests(TimescaleFixture db, NatsFixture nats, ITestOutputHelper output)
{
    private const string MaskedPath = "/webhooks/strava/*";

    /// <summary>Percorso completo di una sincronizzazione: storico, evento di creazione, aggiornamento con un titolo, cancellazione, revoca.</summary>
    private static async Task<StravaAthleteScript> RunFullSyncAsync(EndToEndSystem system)
    {
        var strava = system.Strava!;
        var history = Enumerable.Range(0, 3).Select(i => StravaSyncSupport.Recent(1 + (i * 5))).ToList();
        var fresh = StravaSyncSupport.Recent(0.2);
        var doomed = StravaSyncSupport.Recent(0.3);
        system.ProtectActivities([.. history, fresh, doomed]);
        strava.SetActivities(history);

        var athlete = system.NewStravaAthlete();
        await system.LinkStravaAsync(athlete);
        await system.WaitForSyncAsync("completed");

        strava.UpsertActivity(fresh);
        strava.UpsertActivity(doomed);
        using (var challenge = await TestStravaServer.SendWebhookVerificationAsync(system.WebhookUrl(), system.Webhook!.VerifyToken, "sfida-" + Guid.NewGuid().ToString("N")))
        {
            Assert.Equal(HttpStatusCode.OK, challenge.StatusCode);
        }

        await system.SendAcceptedWebhookAsync(system.ActivityEvent(athlete, fresh.Id, "create"));
        await system.SendAcceptedWebhookAsync(system.ActivityEvent(athlete, doomed.Id, "create"));
        await system.WaitForStravaActivitiesAsync(5);

        // Aggiornamento con un titolo nel corpo dell'evento (il valore e' registrato dal supporto): non deve finire in nessun log.
        var renamed = $"Nome nel corpo {Guid.NewGuid():N}";
        await system.SendAcceptedWebhookAsync(system.ActivityEvent(athlete, fresh.Id, "update") with { Updates = new Dictionary<string, string> { ["title"] = renamed } });
        await system.SendAcceptedWebhookAsync(system.ActivityEvent(athlete, doomed.Id, "delete"));
        await system.WaitForStravaActivitiesAsync(4);

        await system.SendAcceptedWebhookAsync(system.DeauthorizationEvent(athlete));
        await system.WaitForSyncAsync("revoked");
        return athlete;
    }

    [Fact]
    public async Task Ac015_TheHttpClientsToStravaAndIdentity_LogNoUrlNoAuthorizationHeaderAndNoToken()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, StravaSyncSupport.Options);
        await RunFullSyncAsync(system);

        // Anche una chiamata interna a identity con un token di servizio vero (il token entra tra i valori da cercare).
        var bearer = await system.ServiceTokenAsync();
        var internalCall = await system.InternalTokensAsync(bearer, Guid.NewGuid());
        Assert.True((int)internalCall.Status < 500, $"endpoint interno: {(int)internalCall.Status}");

        var entries = system.Logs.Entries;
        string[] clientCategories = ["StravaApiClient", "IdentityTokenClient", "StravaTokenService", "StravaOAuthHandler", "System.Net.Http"];
        var clientEntries = entries.Where(e => clientCategories.Any(c => e.Category.Contains(c, StringComparison.Ordinal))).ToList();
        foreach (var group in clientEntries.GroupBy(e => (e.Service, e.Category)).OrderBy(g => g.Key.Service).ThenBy(g => g.Key.Category))
        {
            output.WriteLine($"{group.Key.Service,-10} {group.Key.Category} {group.Count()} voci (max {group.Max(e => e.Level)})");
        }

        // Controllo positivo: i due client di ingestion hanno davvero scritto (a Trace, Debug...), altrimenti non si prova nulla.
        Assert.Contains(clientEntries, e => e.Service == "ingestion" && e.Category.Contains("StravaApiClient", StringComparison.Ordinal));
        Assert.Contains(clientEntries, e => e.Service == "ingestion" && e.Category.Contains("IdentityTokenClient", StringComparison.Ordinal));

        string[] forbidden =
        [
            "://", "/api/v3", "/internal/", "/connect/token", "/oauth/token", "Authorization", "Bearer", "client_secret", "access_token", "refresh_token",
            system.Strava!.BaseAddress, system.Identity.Address, system.Ingestion.Address,
        ];
        foreach (var entry in clientEntries)
        {
            foreach (var word in forbidden)
            {
                Assert.False(
                    entry.Text.Contains(word, StringComparison.OrdinalIgnoreCase),
                    $"[{entry.Service}] {entry.Category}: il log di un client HTTP contiene «{(word.StartsWith("http", StringComparison.Ordinal) ? "un indirizzo di servizio" : word)}» (livello {entry.Level})");
            }
        }

        // In nessun log dei quattro servizi: ne' un percorso dell'API di Strava ne' l'indirizzo del finto Strava.
        foreach (var entry in entries)
        {
            Assert.DoesNotContain("/api/v3/", entry.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(system.Strava.BaseAddress, entry.Text, StringComparison.Ordinal);
        }

        system.AssertLogsContainNoPersonalData();
    }

    [Fact]
    public async Task Ac015_TheGatewayOnTheWebhookRoute_LogsNeitherThePathSecretNorTheVerifyTokenNorTheBodies_WhateverTheOutcome()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, StravaSyncSupport.Options);
        var athlete = system.NewStravaAthlete();
        await system.LinkStravaAsync(athlete);
        await system.WaitForSyncAsync("completed");
        var webhook = system.Webhook!;
        var mark = system.Logs.Count;
        using var client = new ServiceClient(system.Gateway.Address);

        // Cio' che sceglie un estraneo (percorso, token, corpo) e' anch'esso un valore da non trovare nei log.
        var wrongToken = "vt-sbagliato-" + Guid.NewGuid().ToString("N");
        var wrongSegment = "segmento-" + Guid.NewGuid().ToString("N");
        var bodyMarker = "corpo-" + Guid.NewGuid().ToString("N");
        system.Secrets.AddSecret("token di verifica sbagliato", wrongToken);
        system.Secrets.AddSecret("segmento sbagliato del percorso", wrongSegment);
        system.Secrets.AddSecret("contenuto di un corpo rifiutato", bodyMarker);

        using (var ok = await TestStravaServer.SendWebhookVerificationAsync(system.WebhookUrl(), webhook.VerifyToken, "sfida-" + Guid.NewGuid().ToString("N")))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        using (var bad = await TestStravaServer.SendWebhookVerificationAsync(system.WebhookUrl(), wrongToken, "x"))
        {
            Assert.True((int)bad.StatusCode is >= 400 and < 500, $"token di verifica sbagliato: {(int)bad.StatusCode}");
        }

        using (var wrongPath = await TestStravaServer.SendWebhookVerificationAsync(system.WebhookUrl(wrongSegment), webhook.VerifyToken, "x"))
        {
            Assert.Equal(HttpStatusCode.NotFound, wrongPath.StatusCode);
        }

        await system.SendAcceptedWebhookAsync(system.ActivityEvent(athlete, 4242, "create"));
        Assert.Equal(HttpStatusCode.NotFound, await system.SendWebhookAsync(system.ActivityEvent(athlete, 4243, "create"), wrongSegment));

        var path = $"/webhooks/strava/{webhook.PathSecret}";
        var malformed = await client.SendAsync(HttpMethod.Post, path, new StringContent($"{{ non json {bodyMarker}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.Status);
        var big = await client.SendAsync(HttpMethod.Post, path, new StringContent("{\"pad\":\"" + new string('a', 100 * 1024) + bodyMarker + "\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.Status);
        var wrongMethod = await client.SendAsync(HttpMethod.Put, path, new StringContent(bodyMarker, Encoding.UTF8, "application/json"));
        Assert.True((int)wrongMethod.Status is >= 400 and < 500, $"PUT sul webhook: {(int)wrongMethod.Status}");

        // Controllo positivo: il gateway ha scritto qualcosa su queste richieste (a tutti i livelli), quindi la ricerca non e' a vuoto.
        var gateway = system.Logs.Since(mark).Where(e => e.Service == "gateway").ToList();
        foreach (var group in gateway.GroupBy(e => e.Category).OrderBy(g => g.Key))
        {
            output.WriteLine($"gateway {group.Key} {group.Count()} voci");
        }

        Assert.True(gateway.Count >= 5, $"pochi log del gateway sulle richieste del webhook: {gateway.Count}");
        // Il middleware di host filtering scrive una voce, con gli scope della richiesta, per OGNUNA delle otto richieste: li' si vedrebbe un percorso.
        Assert.True(
            gateway.Count(e => e.Category.EndsWith("HostFilteringMiddleware", StringComparison.Ordinal)) >= 8,
            "il gateway non ha scritto le voci per richiesta: il controllo sugli scope sarebbe a vuoto");

        var findings = system.BuildLeakProbes().Find(system.Logs.Entries);
        Assert.True(findings.Count == 0, $"Perdite nei log ({findings.Count}):\n{string.Join('\n', findings.Distinct().Take(20))}");
    }

    [Fact]
    public async Task Ac015_TheSpans_MaskThePathOfTheWebhook_AndCarryNoSecretInAnyTag()
    {
        using var spans = new SpanRecorder();
        await using var system = await EndToEndSystem.StartAsync(db, nats, StravaSyncSupport.Options);
        var athlete = await RunFullSyncAsync(system);

        // Anche i percorsi sbagliati (sotto lo stesso prefisso) e il percorso del segreto con maiuscole diverse.
        var wrongSegment = "sbagliato-" + Guid.NewGuid().ToString("N");
        system.Secrets.AddSecret("segmento sbagliato del percorso", wrongSegment);
        using var client = new ServiceClient(system.Gateway.Address);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(HttpMethod.Post, $"/webhooks/strava/{wrongSegment}", new StringContent("{}", Encoding.UTF8, "application/json"))).Status);
        Assert.Equal(HttpStatusCode.NotFound, await system.SendWebhookAsync(system.ActivityEvent(athlete, 1, "create"), wrongSegment.ToUpperInvariant()));

        var all = spans.Snapshot();
        Assert.True(all.Count > 20, $"pochi span catturati: {all.Count}");
        foreach (var group in all.GroupBy(s => (s.Source, s.Kind)).OrderBy(g => g.Key.Source).ThenBy(g => g.Key.Kind))
        {
            output.WriteLine($"{group.Key.Source,-45} {group.Key.Kind,-9} {group.Count()} span");
        }

        // 1. Gli span del webhook ci sono e portano il percorso mascherato (server: gateway e ingestion; client: il gateway verso ingestion).
        var webhookServer = all.Where(s => s.Kind == ActivityKind.Server && s.Tag("url.path") is { } p && p.StartsWith("/webhooks/strava", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.True(webhookServer.Count >= 8, $"span server del webhook: {webhookServer.Count}");
        Assert.All(webhookServer, s => Assert.Equal(MaskedPath, s.Tag("url.path")));
        Assert.All(webhookServer, s => Assert.Null(s.Tag("url.query")));
        var webhookClient = all.Where(s => s.Kind == ActivityKind.Client && s.Tag("url.full") is { } u && u.Contains("/webhooks/strava", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.NotEmpty(webhookClient);
        Assert.All(webhookClient, s => Assert.EndsWith(MaskedPath, s.Tag("url.full"), StringComparison.Ordinal));

        // 2. Nessun segmento dopo il prefisso, in nessun tag, nome o evento di nessuno span (il modello di rotta con le graffe non e' un segreto).
        var leaks = new PrivacyProbes().AddStravaPatterns();
        var probes = system.BuildLeakProbes();
        var asEntries = all.Select(s => new LogEntry("traccia", s.Source, LogLevel.Information, default, s.Dump)).ToList();
        var findings = probes.Find(asEntries).Concat(leaks.Find(asEntries)).Distinct().ToList();
        Assert.True(findings.Count == 0, $"Perdite negli span ({findings.Count}):\n{string.Join('\n', findings.Take(20))}");

        // 3. Residuo dichiarato: gli id di attivita' e di atleta restano nel percorso degli span HTTP in uscita (/api/v3/activities/{id},
        //    /internal/strava/athletes/{id}); sono identificativi numerici di Strava, non credenziali, e la query e' gia' oscurata dalla strumentazione.
        //    Qui non si asserisce l'id (non e' una garanzia), si verifica solo che i valori di query non compaiano e si documenta cosa c'e'.
        var outgoing = all.Where(s => s.Kind == ActivityKind.Client && s.Tag("url.full") is not null).ToList();
        foreach (var shape in outgoing.Select(s => System.Text.RegularExpressions.Regex.Replace(new Uri(s.Tag("url.full")!).AbsolutePath, @"\d{4,}", "{n}")).Distinct().OrderBy(x => x))
        {
            output.WriteLine($"span HTTP in uscita, percorso: {shape}");
        }

        Assert.All(outgoing, s => Assert.DoesNotContain("keys=", s.Tag("url.full"), StringComparison.OrdinalIgnoreCase));
    }

    private sealed record SpanInfo(string Source, string Name, ActivityKind Kind, IReadOnlyDictionary<string, string?> Tags, string Dump)
    {
        public string? Tag(string key) => Tags.GetValueOrDefault(key);
    }

    /// <summary>Ascolta tutti gli <see cref="ActivitySource"/> del processo (i quattro servizi girano nel processo dei test) e conserva gli span chiusi.</summary>
    private sealed class SpanRecorder : IDisposable
    {
        private readonly ConcurrentQueue<SpanInfo> _spans = new();
        private readonly ActivityListener _listener;

        public SpanRecorder()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = _ => true,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = Record,
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public IReadOnlyList<SpanInfo> Snapshot() => [.. _spans];

        public void Dispose() => _listener.Dispose();

        private void Record(Activity activity)
        {
            // I valori sono letti a span chiuso: gli arricchimenti (mascheramento) sono gia' stati applicati.
            var tags = new Dictionary<string, string?>(StringComparer.Ordinal);
            var dump = new StringBuilder(activity.DisplayName).Append(' ').Append(activity.OperationName);
            foreach (var tag in activity.TagObjects)
            {
                tags[tag.Key] = tag.Value?.ToString();
                dump.Append(' ').Append(tag.Key).Append('=').Append(tag.Value);
            }

            foreach (var item in activity.Events)
            {
                dump.Append(" evento ").Append(item.Name);
                foreach (var tag in item.Tags)
                {
                    dump.Append(' ').Append(tag.Key).Append('=').Append(tag.Value);
                }
            }

            foreach (var item in activity.Baggage)
            {
                dump.Append(" baggage ").Append(item.Key).Append('=').Append(item.Value);
            }

            _spans.Enqueue(new SpanInfo(activity.Source.Name, activity.DisplayName, activity.Kind, tags, dump.ToString()));
        }
    }
}
