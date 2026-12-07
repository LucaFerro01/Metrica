using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Metrica.TestInfrastructure;

/// <summary>Uno sforzo su un segmento nel dettaglio di un'attivita' del finto Strava.</summary>
public sealed record StravaSegmentEffortScript(long Id, string Name, long SegmentId, string SegmentName, int ElapsedTime, int StartIndex, int EndIndex, double Distance);

/// <summary>Gli stream di un'attivita' del finto Strava (un valore per punto, stessa lunghezza per tutte le colonne).</summary>
public sealed record StravaStreamsScript(
    IReadOnlyList<int> Time,
    IReadOnlyList<double[]> LatLng,
    IReadOnlyList<double> Altitude,
    IReadOnlyList<int> HeartRate,
    IReadOnlyList<int> Watts,
    IReadOnlyList<int> Cadence,
    IReadOnlyList<double> VelocitySmooth);

/// <summary>Un'attivita' del finto Strava: <see cref="Streams"/> <c>null</c> = nessuno stream (il finto risponde 404 a <c>/streams</c>).</summary>
public sealed record StravaActivityScript(
    long Id,
    string Name,
    string SportType,
    DateTimeOffset StartDate,
    double Distance,
    int MovingTime,
    int ElapsedTime,
    double TotalElevationGain,
    IReadOnlyList<StravaSegmentEffortScript> Segments,
    StravaStreamsScript? Streams);

/// <summary>Una richiesta ricevuta dall'API (<c>/api/v3/*</c>) del finto Strava, con il valore (grezzo) di <c>Authorization</c>.</summary>
public sealed record StravaApiRequest(string Method, string Path, IReadOnlyDictionary<string, string> Query, string? Authorization);

/// <summary>Risposta difettosa che il finto Strava da' alla prossima richiesta all'API (<see cref="TestStravaServer.EnqueueApiFault"/>).</summary>
public enum StravaApiFault
{
    /// <summary>401.</summary>
    Unauthorized,

    /// <summary>403.</summary>
    Forbidden,

    /// <summary>429 con un corpo di testo (che il client non deve mai propagare).</summary>
    TooManyRequests,

    /// <summary>500.</summary>
    ServerError,

    /// <summary>Chiude la connessione senza rispondere.</summary>
    AbortConnection,

    /// <summary>200 con un corpo che non e' JSON.</summary>
    InvalidBody,

    /// <summary>302 verso un altro indirizzo (che il client non deve seguire).</summary>
    Redirect,

    /// <summary>200 con un corpo enorme (oltre ogni tetto ragionevole) e <c>Content-Length</c> dichiarato.</summary>
    OversizedBody,

    /// <summary>Come <see cref="OversizedBody"/> ma SENZA <c>Content-Length</c> (corpo in streaming a blocchi).</summary>
    OversizedChunkedBody,

    /// <summary>200 con corpo gzip piccolo in rete e di 40 MiB decompresso.</summary>
    GzipBomb,
}

/// <summary>Un evento del webhook di Strava, come lo invia Strava (<c>POST</c> con corpo JSON).</summary>
public sealed record StravaWebhookEvent(
    string ObjectType,
    long ObjectId,
    string AspectType,
    long OwnerId,
    long SubscriptionId,
    long EventTime,
    IReadOnlyDictionary<string, string>? Updates = null);

/// <summary>
/// Parte «API» del finto Strava (<c>/api/v3/athlete/activities</c>, <c>/activities/{id}</c>, <c>/activities/{id}/streams</c>) e invio degli
/// eventi del webhook. Richiede <c>Authorization: Bearer &lt;token&gt;</c> con un token accettato (<see cref="AcceptAccessToken"/>; quello
/// dell'atleta iniziale lo e' di default), registra ogni richiesta e risponde con le intestazioni di utilizzo
/// <c>X-RateLimit-Limit</c>/<c>X-RateLimit-Usage</c> come Strava. Nessuna richiesta ha effetti: e' un finto di sola lettura.
/// </summary>
public sealed partial class TestStravaServer
{
    public const string ApiBasePath = "/api/v3";

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = null, WriteIndented = false };

    private readonly ConcurrentDictionary<string, byte> _accessTokens = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<StravaApiRequest> _apiRequests = new();
    private readonly ConcurrentQueue<StravaApiFault> _apiFaults = new();
    private readonly object _activitiesGate = new();
    private List<StravaActivityScript> _activities = [];
    private int _apiFaultAlways = -1;
    private int _limit15 = 100;
    private int _limitDay = 1000;
    private int _usage15;
    private int _usageDay;
    private int _sendRateHeaders = 1;
    private long _apiDelayMs;

    /// <summary>Indirizzo base dell'API (valore di <c>Strava:ApiBaseUrl</c> nei test): <c>http://127.0.0.1:porta/api/v3</c>.</summary>
    public string ApiBaseUrl => BaseAddress + ApiBasePath;

    /// <summary>Ogni richiesta all'API, in ordine di arrivo (anche quelle a cui si e' risposto con un errore).</summary>
    public IReadOnlyList<StravaApiRequest> ApiRequests => [.. _apiRequests];

    /// <summary>Quante richieste all'API sono arrivate.</summary>
    public int ApiRequestCount => _apiRequests.Count;

    /// <summary>Le richieste all'API che finiscono per <paramref name="suffix"/> (ad esempio <c>/streams</c> o <c>/athlete/activities</c>).</summary>
    public IReadOnlyList<StravaApiRequest> ApiRequestsEndingWith(string suffix) =>
        [.. _apiRequests.Where(r => r.Path.EndsWith(suffix, StringComparison.Ordinal))];

    /// <summary>Fa valere <paramref name="accessToken"/> per l'API (di default solo quello dell'atleta iniziale).</summary>
    public void AcceptAccessToken(string accessToken) => _accessTokens[accessToken] = 0;

    /// <summary>Non fa piu' valere <paramref name="accessToken"/>: l'API risponde 401 a chi lo usa.</summary>
    public void RevokeAccessToken(string accessToken) => _accessTokens.TryRemove(accessToken, out _);

    /// <summary>Sostituisce l'elenco delle attivita' (l'API le restituisce dalla piu' recente).</summary>
    public void SetActivities(IEnumerable<StravaActivityScript> activities)
    {
        lock (_activitiesGate)
        {
            _activities = [.. activities];
        }
    }

    /// <summary>Aggiunge o sostituisce (per id) un'attivita'.</summary>
    public void UpsertActivity(StravaActivityScript activity)
    {
        lock (_activitiesGate)
        {
            _activities = [.. _activities.Where(a => a.Id != activity.Id), activity];
        }
    }

    /// <summary>Toglie un'attivita': l'API risponde 404 al dettaglio e agli stream.</summary>
    public void RemoveActivity(long id)
    {
        lock (_activitiesGate)
        {
            _activities = [.. _activities.Where(a => a.Id != id)];
        }
    }

    /// <summary>Accoda una risposta difettosa per la prossima richiesta all'API (una per richiesta, in ordine).</summary>
    public void EnqueueApiFault(StravaApiFault fault) => _apiFaults.Enqueue(fault);

    /// <summary>Risposta difettosa per OGNI richiesta all'API dopo quelle accodate; <c>null</c> = nessuna.</summary>
    public StravaApiFault? ApiFaultAlways
    {
        get => Volatile.Read(ref _apiFaultAlways) is var v and >= 0 ? (StravaApiFault)v : null;
        set => Volatile.Write(ref _apiFaultAlways, value is { } f ? (int)f : -1);
    }

    /// <summary>Limiti dichiarati nell'intestazione <c>X-RateLimit-Limit</c> (15 minuti, giorno).</summary>
    public void SetRateLimit(int per15Minutes, int perDay)
    {
        Volatile.Write(ref _limit15, per15Minutes);
        Volatile.Write(ref _limitDay, perDay);
    }

    /// <summary>Utilizzo di partenza dichiarato in <c>X-RateLimit-Usage</c>; ogni richiesta lo incrementa di uno prima di rispondere.</summary>
    public void SetUsage(int per15Minutes, int perDay)
    {
        Volatile.Write(ref _usage15, per15Minutes);
        Volatile.Write(ref _usageDay, perDay);
    }

    /// <summary>Attesa prima di rispondere a OGNI richiesta all'API (per tenere un recupero a meta' abbastanza a lungo da osservarlo).</summary>
    public TimeSpan ApiDelay
    {
        get => TimeSpan.FromMilliseconds(Interlocked.Read(ref _apiDelayMs));
        set => Interlocked.Exchange(ref _apiDelayMs, (long)value.TotalMilliseconds);
    }

    /// <summary>Se falso l'API non invia le intestazioni di utilizzo (il client ripiega sul conteggio).</summary>
    public bool SendRateLimitHeaders
    {
        get => Volatile.Read(ref _sendRateHeaders) == 1;
        set => Volatile.Write(ref _sendRateHeaders, value ? 1 : 0);
    }

    /// <summary>Un'attivita' con identificativo, nome e coordinate unici (i test di privacy li cercano nei log).</summary>
    public static StravaActivityScript NewActivity(
        DateTimeOffset startDate,
        int points = 5,
        int segments = 1,
        bool withStreams = true,
        string sportType = "Run")
    {
        var id = Random.Shared.NextInt64(10_000_000_000, 90_000_000_000);
        var tag = Guid.NewGuid().ToString("N")[..8];
        var efforts = Enumerable.Range(0, segments)
            .Select(i => new StravaSegmentEffortScript(
                id * 10 + i, $"Sforzo-{tag}-{i}", id * 100 + i, $"Segmento-{tag}-{i}", 60 + i, i, Math.Min(points - 1, i + 1), 250 + i))
            .ToList();
        StravaStreamsScript? streams = null;
        if (withStreams)
        {
            var baseLat = 45.0 + Random.Shared.NextDouble() / 10;
            var baseLng = 9.0 + Random.Shared.NextDouble() / 10;
            streams = new StravaStreamsScript(
                Enumerable.Range(0, points).Select(i => i * 10).ToList(),
                Enumerable.Range(0, points).Select(i => new[] { Math.Round(baseLat + i * 0.0001, 6), Math.Round(baseLng + i * 0.0001, 6) }).ToList(),
                Enumerable.Range(0, points).Select(i => 100.0 + i).ToList(),
                Enumerable.Range(0, points).Select(i => 120 + i).ToList(),
                Enumerable.Range(0, points).Select(i => 200 + i).ToList(),
                Enumerable.Range(0, points).Select(i => 80 + i).ToList(),
                Enumerable.Range(0, points).Select(i => 3.0 + i / 10.0).ToList());
        }

        return new StravaActivityScript(id, $"Corsa-{tag}", sportType, startDate, 5000 + points, 1500, 1600, 42.5, efforts, streams);
    }

    /// <summary>
    /// Invia a <paramref name="url"/> (l'endpoint del webhook sotto prova) un evento come lo invierebbe Strava e restituisce la risposta.
    /// L'indirizzo lo decide il test: non e' mai quello del finto.
    /// </summary>
    public static async Task<HttpResponseMessage> SendWebhookEventAsync(string url, StravaWebhookEvent webhookEvent, CancellationToken cancellationToken = default)
    {
        using var http = new HttpClient();
        var body = new Dictionary<string, object?>
        {
            ["aspect_type"] = webhookEvent.AspectType,
            ["event_time"] = webhookEvent.EventTime,
            ["object_id"] = webhookEvent.ObjectId,
            ["object_type"] = webhookEvent.ObjectType,
            ["owner_id"] = webhookEvent.OwnerId,
            ["subscription_id"] = webhookEvent.SubscriptionId,
            ["updates"] = webhookEvent.Updates ?? new Dictionary<string, string>(),
        };
        using var content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json");
        return await http.PostAsync(url, content, cancellationToken);
    }

    /// <summary>Invia a <paramref name="url"/> la richiesta di verifica della sottoscrizione (<c>GET</c> con <c>hub.*</c>).</summary>
    public static async Task<HttpResponseMessage> SendWebhookVerificationAsync(string url, string verifyToken, string challenge, CancellationToken cancellationToken = default)
    {
        using var http = new HttpClient();
        var separator = url.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        return await http.GetAsync(
            $"{url}{separator}hub.mode=subscribe&hub.challenge={Uri.EscapeDataString(challenge)}&hub.verify_token={Uri.EscapeDataString(verifyToken)}",
            cancellationToken);
    }

    private void MapApi(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            var delay = ApiDelay;
            if (delay > TimeSpan.Zero && context.Request.Path.StartsWithSegments(ApiBasePath))
            {
                await Task.Delay(delay, context.RequestAborted);
            }

            await next();
        });
        app.MapGet(ApiBasePath + "/athlete/activities", ListActivities);
        app.MapGet(ApiBasePath + "/activities/{id:long}", ActivityDetail);
        app.MapGet(ApiBasePath + "/activities/{id:long}/streams", ActivityStreams);
    }

    private IResult ListActivities(HttpContext context)
    {
        if (Preflight(context) is { } early)
        {
            return early;
        }

        var query = context.Request.Query;
        var before = long.TryParse(query["before"], CultureInfo.InvariantCulture, out var b) ? b : long.MaxValue;
        var after = long.TryParse(query["after"], CultureInfo.InvariantCulture, out var a) ? a : long.MinValue;
        var page = int.TryParse(query["page"], CultureInfo.InvariantCulture, out var p) && p >= 1 ? p : 1;
        var perPage = int.TryParse(query["per_page"], CultureInfo.InvariantCulture, out var pp) && pp is >= 1 and <= 200 ? pp : 30;

        List<StravaActivityScript> snapshot;
        lock (_activitiesGate)
        {
            snapshot = [.. _activities];
        }

        var items = snapshot
            .Where(x => x.StartDate.ToUnixTimeSeconds() < before && x.StartDate.ToUnixTimeSeconds() > after)
            .OrderByDescending(x => x.StartDate)
            .Skip((page - 1) * perPage)
            .Take(perPage)
            .Select(Summary)
            .ToList();
        return Results.Text(JsonSerializer.Serialize(items, Json), "application/json");
    }

    private IResult ActivityDetail(HttpContext context, long id)
    {
        if (Preflight(context) is { } early)
        {
            return early;
        }

        var activity = Find(id);
        if (activity is null)
        {
            return NotFound();
        }

        var detail = Summary(activity);
        var all = context.Request.Query["include_all_efforts"] == "true";
        detail["segment_efforts"] = all
            ? activity.Segments.Select(s => new Dictionary<string, object?>
            {
                ["id"] = s.Id,
                ["name"] = s.Name,
                ["elapsed_time"] = s.ElapsedTime,
                ["moving_time"] = s.ElapsedTime,
                ["start_index"] = s.StartIndex,
                ["end_index"] = s.EndIndex,
                ["distance"] = s.Distance,
                ["segment"] = new Dictionary<string, object?> { ["id"] = s.SegmentId, ["name"] = s.SegmentName, ["distance"] = s.Distance },
            }).ToList()
            : new List<Dictionary<string, object?>>();
        detail["laps"] = new[]
        {
            new Dictionary<string, object?>
            {
                ["id"] = activity.Id * 7,
                ["name"] = "Lap 1",
                ["elapsed_time"] = activity.ElapsedTime,
                ["moving_time"] = activity.MovingTime,
                ["distance"] = activity.Distance,
                ["start_index"] = 0,
                ["end_index"] = Math.Max(0, (activity.Streams?.Time.Count ?? 1) - 1),
                ["lap_index"] = 1,
            },
        };
        return Results.Text(JsonSerializer.Serialize(detail, Json), "application/json");
    }

    private IResult ActivityStreams(HttpContext context, long id)
    {
        if (Preflight(context) is { } early)
        {
            return early;
        }

        var activity = Find(id);
        if (activity?.Streams is not { } streams)
        {
            return NotFound();
        }

        var requested = context.Request.Query["keys"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var available = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["time"] = streams.Time,
            ["latlng"] = streams.LatLng,
            ["altitude"] = streams.Altitude,
            ["heartrate"] = streams.HeartRate,
            ["watts"] = streams.Watts,
            ["cadence"] = streams.Cadence,
            ["velocity_smooth"] = streams.VelocitySmooth,
        };
        var chosen = available.Where(kv => requested.Contains(kv.Key, StringComparer.Ordinal)).ToList();
        var count = streams.Time.Count;
        object Entry(string key, object data) => new Dictionary<string, object?>
        {
            ["type"] = key,
            ["data"] = data,
            ["series_type"] = "distance",
            ["original_size"] = count,
            ["resolution"] = "high",
        };

        if (context.Request.Query["key_by_type"] == "true")
        {
            var keyed = chosen.ToDictionary(kv => kv.Key, kv => Entry(kv.Key, kv.Value), StringComparer.Ordinal);
            return Results.Text(JsonSerializer.Serialize(keyed, Json), "application/json");
        }

        return Results.Text(JsonSerializer.Serialize(chosen.Select(kv => Entry(kv.Key, kv.Value)).ToList(), Json), "application/json");
    }

    private StravaActivityScript? Find(long id)
    {
        lock (_activitiesGate)
        {
            return _activities.FirstOrDefault(a => a.Id == id);
        }
    }

    private static IResult NotFound() =>
        Results.Text("{\"message\":\"Record Not Found\",\"errors\":[{\"resource\":\"Activity\",\"field\":\"id\",\"code\":\"invalid\"}]}", "application/json", statusCode: StatusCodes.Status404NotFound);

    private static Dictionary<string, object?> Summary(StravaActivityScript a) => new()
    {
        ["id"] = a.Id,
        ["name"] = a.Name,
        ["sport_type"] = a.SportType,
        ["type"] = a.SportType,
        ["start_date"] = a.StartDate.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        ["start_date_local"] = a.StartDate.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        ["distance"] = a.Distance,
        ["moving_time"] = a.MovingTime,
        ["elapsed_time"] = a.ElapsedTime,
        ["total_elevation_gain"] = a.TotalElevationGain,
    };

    /// <summary>Risposta 200 JSON di 40 MiB (spazi e un array vuoto), scritta a blocchi: supera ogni tetto dei client.</summary>
    private sealed class OversizedResult(bool declareLength) : IResult
    {
        public const long Size = 40L * 1024 * 1024;

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.ContentType = "application/json";
            if (declareLength)
            {
                httpContext.Response.ContentLength = Size;
            }

            var chunk = new byte[64 * 1024];
            Array.Fill(chunk, (byte)' ');
            for (long sent = 0; sent < Size; sent += chunk.Length)
            {
                await httpContext.Response.Body.WriteAsync(chunk, httpContext.RequestAborted);
            }
        }
    }

    /// <summary>Risposta 200 JSON compressa con gzip: piccola in rete, di 40 MiB una volta decompressa (bomba di decompressione).</summary>
    private sealed class GzipBombResult : IResult
    {
        private static readonly Lazy<byte[]> Compressed = new(() =>
        {
            using var output = new MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(output, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true))
            {
                var chunk = new byte[64 * 1024];
                Array.Fill(chunk, (byte)' ');
                for (long sent = 0; sent < OversizedResult.Size; sent += chunk.Length)
                {
                    gzip.Write(chunk);
                }
            }

            return output.ToArray();
        });

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.ContentType = "application/json";
            httpContext.Response.Headers.ContentEncoding = "gzip";
            await httpContext.Response.Body.WriteAsync(Compressed.Value, httpContext.RequestAborted);
        }
    }

    /// <summary>
    /// Registra la richiesta, conta l'utilizzo e mette le intestazioni di utilizzo; poi applica l'errore impostato o il 401 per un token non
    /// accettato. Restituisce la risposta da dare (o <c>null</c> se la richiesta e' valida e prosegue).
    /// </summary>
    private IResult? Preflight(HttpContext context)
    {
        var query = context.Request.Query.ToDictionary(q => q.Key, q => q.Value.ToString(), StringComparer.Ordinal);
        var authorization = context.Request.Headers.Authorization.ToString();
        _apiRequests.Enqueue(new StravaApiRequest(context.Request.Method, context.Request.Path.Value ?? string.Empty, query, authorization.Length == 0 ? null : authorization));

        var usage15 = Interlocked.Increment(ref _usage15);
        var usageDay = Interlocked.Increment(ref _usageDay);
        if (SendRateLimitHeaders)
        {
            context.Response.Headers["X-RateLimit-Limit"] = $"{Volatile.Read(ref _limit15)},{Volatile.Read(ref _limitDay)}";
            context.Response.Headers["X-RateLimit-Usage"] = $"{usage15},{usageDay}";
        }

        StravaApiFault? fault = _apiFaults.TryDequeue(out var queued) ? queued : ApiFaultAlways;
        switch (fault)
        {
            case StravaApiFault.Unauthorized:
                return Results.Text("{\"message\":\"Authorization Error\",\"errors\":[{\"resource\":\"Athlete\",\"field\":\"access_token\",\"code\":\"invalid\"}]}", "application/json", statusCode: StatusCodes.Status401Unauthorized);
            case StravaApiFault.Forbidden:
                return Results.Text("{\"message\":\"Forbidden\"}", "application/json", statusCode: StatusCodes.Status403Forbidden);
            case StravaApiFault.TooManyRequests:
                return Results.Text("{\"message\":\"Rate Limit Exceeded\",\"errors\":[{\"resource\":\"Application\",\"field\":\"overall rate limit\",\"code\":\"exceeded\"}]}", "application/json", statusCode: StatusCodes.Status429TooManyRequests);
            case StravaApiFault.ServerError:
                return Results.Text("{\"message\":\"Internal Server Error\"}", "application/json", statusCode: StatusCodes.Status500InternalServerError);
            case StravaApiFault.AbortConnection:
                context.Abort();
                return Results.Empty;
            case StravaApiFault.InvalidBody:
                return Results.Text("<html>non json</html>", "application/json");
            case StravaApiFault.Redirect:
                return Results.Redirect(BaseAddress + "/altrove?token=SEGRETO-DEL-REDIRECT");
            case StravaApiFault.OversizedBody:
                return new OversizedResult(declareLength: true);
            case StravaApiFault.OversizedChunkedBody:
                return new OversizedResult(declareLength: false);
            case StravaApiFault.GzipBomb:
                return new GzipBombResult();
        }

        var bearer = authorization.StartsWith("Bearer ", StringComparison.Ordinal) ? authorization["Bearer ".Length..] : null;
        if (bearer is null || !_accessTokens.ContainsKey(bearer))
        {
            return Results.Text("{\"message\":\"Authorization Error\"}", "application/json", statusCode: StatusCodes.Status401Unauthorized);
        }

        return null;
    }
}
