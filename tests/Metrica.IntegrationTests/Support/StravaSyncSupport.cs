using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Metrica.Contracts;
using Metrica.TestInfrastructure;

namespace Metrica.IntegrationTests.Support;

/// <summary>Stato di sincronizzazione letto da <c>GET /api/ingestion/strava/sync</c> (il contratto HTTP, come lo legge il web).</summary>
internal sealed record SyncStatus(
    string Status, int FoundCount, int ImportedCount, int FailedCount, string? ErrorCode, DateTimeOffset? LastSyncedAt, DateTimeOffset? PausedUntil);

/// <summary>Valori del webhook di Strava dello scenario (<c>Strava:Webhook:*</c>): solo di prova, non devono comparire nei log.</summary>
internal sealed record StravaWebhookSettings(string PathSecret, string VerifyToken, long SubscriptionId);

/// <summary>
/// Operazioni ricorrenti degli scenari <c>Category=StravaSync</c> (strava-sync T14): collegare un atleta, aspettare lo stato, inviare gli
/// eventi del webhook attraverso il GATEWAY, chiamare direttamente gli endpoint interni di identity con un token di servizio vero.
/// </summary>
internal static class StravaSyncSupport
{
    public const string Category = "StravaSync";

    /// <summary>Opzioni di sistema: i quattro servizi, il finto Strava e la sincronizzazione accesa.</summary>
    public static readonly SystemOptions Options = new() { StravaSync = true };

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static long _eventTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>
    /// Se mancano meno di <paramref name="margin"/> al prossimo :00/:15/:30/:45 UTC aspetta di averlo superato: il limitatore di ingestion
    /// allinea le finestre di Strava a quei confini e una pausa o un conteggio non devono cambiare a meta' di uno scenario.
    /// </summary>
    public static async Task WaitPastQuarterHourBoundaryAsync(TimeSpan? margin = null)
    {
        var now = DateTimeOffset.UtcNow;
        var next = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute / 15 * 15, 0, TimeSpan.Zero).AddMinutes(15);
        if (next - now < (margin ?? TimeSpan.FromSeconds(20)))
        {
            await Task.Delay(next - now + TimeSpan.FromSeconds(1));
        }
    }

    /// <summary>Un'attivita' del finto Strava iniziata <paramref name="daysAgo"/> giorni fa (identificativo, nome e coordinate unici).</summary>
    public static StravaActivityScript Recent(double daysAgo, int points = 6, int segments = 2, bool withStreams = true, string sport = "Run") =>
        TestStravaServer.NewActivity(DateTimeOffset.UtcNow.AddDays(-daysAgo), points, segments, withStreams, sport);

    /// <summary>Lo stream di <paramref name="points"/> punti, uno al secondo (nessun test deve produrre durate implausibili).</summary>
    public static StravaStreamsScript SecondBySecond(int points, double baseLat = 45.1, double baseLng = 9.1) =>
        new(
            [.. Enumerable.Range(0, points)],
            [.. Enumerable.Range(0, points).Select(i => new[] { Math.Round(baseLat + i * 0.000001, 6), Math.Round(baseLng + i * 0.000001, 6) })],
            [.. Enumerable.Range(0, points).Select(i => 100.0 + i % 50)],
            [.. Enumerable.Range(0, points).Select(i => 120 + i % 40)],
            [.. Enumerable.Range(0, points).Select(i => 200 + i % 30)],
            [.. Enumerable.Range(0, points).Select(i => 80 + i % 10)],
            [.. Enumerable.Range(0, points).Select(i => 3.0 + (i % 10) / 10.0)]);

    public static string ExternalId(this StravaActivityScript activity) => activity.Id.ToString(CultureInfo.InvariantCulture);

    /// <summary>Registra nomi di attivita' e di segmenti e la prima coordinata: non devono comparire in nessun log (REQ-026).</summary>
    public static void ProtectActivities(this EndToEndSystem system, params StravaActivityScript[] activities)
    {
        var probes = new PrivacyProbes();
        foreach (var activity in activities)
        {
            probes.AddText("nome di un'attivita' Strava", activity.Name);
            foreach (var segment in activity.Segments)
            {
                probes.AddText("nome di un segmento Strava", segment.SegmentName);
            }

            if (activity.Streams is { LatLng.Count: > 0 } streams)
            {
                probes.AddCoordinate("latitudine di un'attivita' Strava", streams.LatLng[0][0]);
                probes.AddCoordinate("longitudine di un'attivita' Strava", streams.LatLng[0][1]);
            }
        }

        system.Protect(probes);
    }

    /// <summary>
    /// Collega Strava dal profilo come il web (<c>/api/identity/external/strava/link</c>): il finto emette <paramref name="athlete"/> e ne
    /// accetta l'access token; identity pubblica <c>ConnectionLinked</c> e ingestion avvia il recupero storico.
    /// </summary>
    public static async Task LinkStravaAsync(this EndToEndSystem system, StravaAthleteScript athlete)
    {
        var strava = system.Strava!;
        strava.NextAthlete = athlete;
        strava.AcceptAccessToken(athlete.AccessToken);
        var outcome = await system.Session.LinkStravaAsync();
        Assert.True(outcome.Last.IsRedirect && outcome.Last.Location == "/profilo", $"Collegamento di Strava non riuscito: {(int)outcome.Last.Status} {Expect.Safe(outcome.Last.Body)}");
    }

    public static async Task<SyncStatus> SyncStatusAsync(this EndToEndSystem system, BrowserSession? browser = null)
    {
        var response = await (browser ?? system.Session).GetAsync("/api/ingestion/strava/sync");
        Assert.True(response.Status == HttpStatusCode.OK, $"GET /api/ingestion/strava/sync: {(int)response.Status} {Expect.Safe(response.Body)}");
        return JsonSerializer.Deserialize<SyncStatus>(response.Body, Web)!;
    }

    /// <summary>Attende che lo stato di sincronizzazione dell'utente dello scenario sia <paramref name="status"/> (<c>completed</c>, <c>error</c>, <c>revoked</c>...).</summary>
    public static Task<SyncStatus> WaitForSyncAsync(this EndToEndSystem system, string status, TimeSpan? timeout = null) =>
        Eventually.ValueAsync(
            () => system.SyncStatusAsync(),
            s => s.Status == status,
            timeout ?? Eventually.Long,
            $"lo stato della sincronizzazione e' '{status}'",
            s => $"{s.Status} trovate {s.FoundCount}, importate {s.ImportedCount}, fallite {s.FailedCount}, errore {s.ErrorCode ?? "-"}");

    /// <summary>Attende che le attivita' con fonte <c>strava</c> dell'utente siano esattamente <paramref name="count"/> e le restituisce (dalla piu' recente).</summary>
    public static async Task<IReadOnlyList<ListItem>> WaitForStravaActivitiesAsync(this EndToEndSystem system, int count, TimeSpan? timeout = null)
    {
        var page = await Eventually.ValueAsync(
            () => system.Api.ListPageAsync("?source=strava&pageSize=100"),
            p => p.Total == count,
            timeout ?? Eventually.Long,
            $"l'elenco ha {count} attivita' con fonte strava",
            p => $"{p.Total} attivita'");
        return page.Items;
    }

    // ---- Webhook, sempre attraverso il gateway ---------------------------------------------------------------------------------

    /// <summary>Indirizzo del webhook come lo vede Strava: il GATEWAY, percorso <c>/webhooks/strava/{segreto}</c>.</summary>
    public static string WebhookUrl(this EndToEndSystem system, string? pathSecret = null) =>
        $"{system.Gateway.Address}/webhooks/strava/{pathSecret ?? system.Webhook!.PathSecret}";

    /// <summary>Un evento del webhook con un <c>event_time</c> mai usato prima (altrimenti sarebbe un duplicato).</summary>
    public static StravaWebhookEvent ActivityEvent(this EndToEndSystem system, StravaAthleteScript athlete, long activityId, string aspect, long? eventTime = null) =>
        new("activity", activityId, aspect, athlete.AthleteId, system.Webhook!.SubscriptionId, eventTime ?? Interlocked.Increment(ref _eventTime));

    /// <summary>L'evento <c>athlete</c> di revoca dell'autorizzazione (<c>updates.authorized = false</c>).</summary>
    public static StravaWebhookEvent DeauthorizationEvent(this EndToEndSystem system, StravaAthleteScript athlete) =>
        new(
            "athlete", athlete.AthleteId, "update", athlete.AthleteId, system.Webhook!.SubscriptionId, Interlocked.Increment(ref _eventTime),
            new Dictionary<string, string> { ["authorized"] = "false" });

    /// <summary>Invia l'evento al webhook attraverso il gateway, senza sessione ne' intestazione anti-CSRF (come Strava). Restituisce lo stato.</summary>
    public static async Task<HttpStatusCode> SendWebhookAsync(this EndToEndSystem system, StravaWebhookEvent webhookEvent, string? pathSecret = null)
    {
        // I valori portati dall'evento (titolo di un aggiornamento...) e il percorso usato (anche sbagliato: lo sceglie un estraneo) non vanno nei log.
        foreach (var (key, value) in webhookEvent.Updates ?? new Dictionary<string, string>())
        {
            system.Secrets.AddSecret($"valore di '{key}' nell'evento del webhook", value);
        }

        if (pathSecret is not null)
        {
            system.Secrets.AddSecret("percorso del webhook scelto dal chiamante", pathSecret);
        }

        using var response = await TestStravaServer.SendWebhookEventAsync(system.WebhookUrl(pathSecret), webhookEvent);
        return response.StatusCode;
    }

    /// <summary>Un evento valido inviato e accettato (200); attende anche che sia stato elaborato (il lavoro <c>webhook_event</c> smistato).</summary>
    public static async Task SendAcceptedWebhookAsync(this EndToEndSystem system, StravaWebhookEvent webhookEvent)
    {
        var status = await system.SendWebhookAsync(webhookEvent);
        Assert.Equal(HttpStatusCode.OK, status);
        await Eventually.AssertAsync(
            async () => await system.Db.UnprocessedWebhookEventCountAsync() == 0,
            Eventually.Normal,
            "ogni evento del webhook e' stato elaborato");
    }

    // ---- Endpoint interno di identity, con un token di servizio VERO -------------------------------------------------------------

    /// <summary>Un token di servizio emesso da identity con <c>client_credentials</c> (scope <c>identity-internal</c>), come fa ingestion.</summary>
    public static async Task<string> ServiceTokenAsync(this EndToEndSystem system, string? clientSecret = null, string clientId = "metrica-ingestion")
    {
        using var client = new ServiceClient(system.Identity.Address);
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret ?? system.IngestionClientSecret,
            ["scope"] = "identity-internal",
        });
        var response = await client.SendAsync(HttpMethod.Post, "/connect/token", form);
        Assert.True(response.Status == HttpStatusCode.OK, $"client_credentials: {(int)response.Status} {Expect.Safe(response.Body)}");
        var token = response.Document.GetProperty("access_token").GetString()!;
        system.Secrets.AddSecret("token di servizio emesso da identity", token);
        return token;
    }

    /// <summary><c>POST /internal/strava/tokens</c> direttamente su identity (non esiste attraverso il gateway).</summary>
    public static async Task<ApiResponse> InternalTokensAsync(this EndToEndSystem system, string bearer, Guid userId)
    {
        using var client = new ServiceClient(system.Identity.Address);
        return await client.SendAsync(
            HttpMethod.Post,
            "/internal/strava/tokens",
            new StringContent(JsonSerializer.Serialize(new { userId }), Encoding.UTF8, "application/json"),
            ("Authorization", "Bearer " + bearer));
    }

    /// <summary>Il valore di <c>stravaStatus</c> di <c>GET /api/identity/account/me</c> (<c>none</c>, <c>active</c>, <c>reauth_required</c>).</summary>
    public static async Task<string> StravaConnectionStatusAsync(this EndToEndSystem system)
    {
        var me = await system.Session.GetAsync("/api/identity/account/me");
        Assert.True(me.Status == HttpStatusCode.OK, $"GET /api/identity/account/me: {(int)me.Status} {Expect.Safe(me.Body)}");
        return me.Document.GetProperty("stravaStatus").GetString()!;
    }

    /// <summary>Gli identificativi (Strava) richiesti al dettaglio <c>/activities/{id}</c>, nell'ordine in cui il finto li ha ricevuti.</summary>
    public static IReadOnlyList<long> DetailRequestsOf(this TestStravaServer strava, int skip = 0) =>
        [.. strava.ApiRequests.Skip(skip)
            .Select(r => Regex.Match(r.Path, @"^/api/v3/activities/(\d+)$"))
            .Where(m => m.Success)
            .Select(m => long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))];

    /// <summary>Un messaggio <c>ActivityImported</c> con fonte Strava, come lo pubblicherebbe ingestion, con una versione scelta dal test.</summary>
    public static EventEnvelope<ActivityImported> StravaImport(
        Guid userId, string externalId, DateTimeOffset start, DateTimeOffset sourceUpdatedAt, Sport sport = Sport.Swim, int points = 3)
    {
        var envelope = EventFactory.Valid(userId, start, externalId, sport, points);
        return envelope with { Data = envelope.Data with { Source = "strava", SourceUpdatedAt = sourceUpdatedAt } };
    }

    /// <summary>Pubblica sullo stream reale e attende che il consumatore di activities abbia finito (nulla in attesa ne' da confermare).</summary>
    public static async Task PublishAndDrainAsync(this EndToEndSystem system, EventEnvelope<ActivityImported> envelope)
    {
        var inboxBefore = await system.Db.InboxCountAsync();
        await system.NatsProbe.PublishEventAsync(envelope);
        await Eventually.AssertAsync(
            async () => await system.Db.InboxCountAsync() > inboxBefore && await system.NatsProbe.DurableDrainedAsync(),
            Eventually.Normal,
            "activities ha elaborato il messaggio pubblicato dal test");
    }
}
