using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Metrica.Ingestion.Jobs;

namespace Metrica.Ingestion.Strava;

/// <summary>
/// <c>HttpClient</c> condiviso (singleton) verso l'API di Strava, creato alla prima richiesta con l'indirizzo di <c>Strava:ApiBaseUrl</c>
/// (DEC-011: a mano, non dalla fabbrica che registrerebbe gli URL). Nessun redirect ne' cookie; decompressione abilitata (il tetto di
/// dimensione vale sul corpo decompresso).
/// </summary>
internal sealed class StravaHttp(IOptions<StravaOptions> options) : IDisposable
{
    private readonly Lazy<HttpClient> _client = new(() => GuardedHttp.CreateClient(decompress: true, useProxy: true));

    public HttpClient Client => _client.Value;

    /// <summary>Indirizzo base con la barra finale, cosi' i percorsi relativi si aggiungono invece di sostituire l'ultimo segmento.</summary>
    public Uri BaseUri => new(options.Value.ApiBaseUrl.Trim().TrimEnd('/') + "/", UriKind.Absolute);

    public void Dispose()
    {
        if (_client.IsValueCreated)
        {
            _client.Value.Dispose();
        }
    }
}

/// <summary>
/// Client dell'API di Strava (strava-sync T08; REQ-026, DEC-011, DEC-013). Per ogni chiamata: controlla il limitatore, chiede il token a
/// <c>identity</c> (non lo conserva, DEC-002), invia la richiesta e registra nel limitatore la risposta con le intestazioni
/// <c>X-RateLimit-*</c>. 429 o limite raggiunto → <see cref="StravaRateLimitedException"/> (il lavoro riparte al reset senza consumare un
/// tentativo); 401 → un nuovo token UNA volta, e solo se <c>identity</c> ne da' uno diverso; 404 di dettaglio e stream → <c>null</c>;
/// 5xx, rete, tempo scaduto → <see cref="StravaApiError.Unavailable"/> (il riprovare e' del worker). Nessun redirect seguito.
/// </summary>
/// <remarks>
/// Privacy: nei log solo nome dell'operazione e stato; mai URL, query, token, intestazioni, corpi o identificativi; le eccezioni hanno messaggio
/// fisso e nessuna eccezione interna. Tetti sul corpo: 4 MiB l'elenco, 8 MiB il dettaglio, 32 MiB gli stream (100.000 punti con 7 colonne ne
/// occupano circa 10); tempo massimo di 30 secondi per richiesta.
/// </remarks>
internal sealed partial class StravaApiClient(
    StravaHttp http,
    StravaRateLimiter limiter,
    IIdentityTokenClient identity,
    TimeProvider clock,
    ILogger<StravaApiClient> logger) : IStravaApiClient
{
    public const int MaxListBytes = 4 * 1024 * 1024;
    public const int MaxDetailBytes = 8 * 1024 * 1024;
    public const int MaxStreamsBytes = 32 * 1024 * 1024;

    /// <summary>Chiavi degli stream richieste (DEC-013).</summary>
    public const string StreamKeys = "time,latlng,altitude,heartrate,watts,cadence,velocity_smooth";

    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private enum Operation
    {
        ListActivities,
        GetActivity,
        GetStreams,
    }

    public async Task<IReadOnlyList<StravaActivitySummary>> ListActivitiesAsync(
        Guid userId, DateTimeOffset before, int page, int perPage, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(perPage, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(perPage, 200);

        var relative = string.Create(
            CultureInfo.InvariantCulture, $"athlete/activities?before={before.ToUnixTimeSeconds()}&page={page}&per_page={perPage}");
        var reply = await SendAsync(userId, Operation.ListActivities, relative, MaxListBytes, cancellationToken);
        return reply.Status == 200 ? ParseList(reply.Body) : throw Fail(reply.Status);
    }

    public async Task<JsonDocument?> GetActivityAsync(Guid userId, long activityId, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(activityId);
        var relative = string.Create(CultureInfo.InvariantCulture, $"activities/{activityId}?include_all_efforts=true");
        var reply = await SendAsync(userId, Operation.GetActivity, relative, MaxDetailBytes, cancellationToken);
        return reply.Status switch
        {
            200 => ParseDocument(reply.Body),
            404 => null,
            _ => throw Fail(reply.Status),
        };
    }

    public async Task<JsonDocument?> GetStreamsAsync(Guid userId, long activityId, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(activityId);
        var relative = string.Create(CultureInfo.InvariantCulture, $"activities/{activityId}/streams?keys={StreamKeys}&key_by_type=true");
        var reply = await SendAsync(userId, Operation.GetStreams, relative, MaxStreamsBytes, cancellationToken);
        return reply.Status switch
        {
            200 => ParseDocument(reply.Body),
            404 => null,
            _ => throw Fail(reply.Status),
        };
    }

    /// <summary>Una richiesta all'API con limitatore e token; 401 → un solo nuovo token (diverso) e un solo nuovo tentativo.</summary>
    private async Task<GuardedReply> SendAsync(Guid userId, Operation operation, string relative, int maxBytes, CancellationToken ct)
    {
        await limiter.EnsureAvailableAsync(ct);   // prima di tutto: in pausa non si disturba nemmeno identity
        var token = await TokenAsync(userId, ct);

        var reply = await SendOnceAsync(operation, relative, token, maxBytes, ct);
        if (reply.Status != 401)
        {
            return reply;
        }

        var renewed = await TokenAsync(userId, ct);
        if (renewed == token)
        {
            throw new StravaApiException(StravaApiError.Unauthorized, 401);   // identity non ha un token migliore: riprovare sarebbe inutile
        }

        LogTokenRenewed(operation);
        await limiter.EnsureAvailableAsync(ct);
        reply = await SendOnceAsync(operation, relative, renewed, maxBytes, ct);
        return reply.Status == 401 ? throw new StravaApiException(StravaApiError.Unauthorized, 401) : reply;
    }

    private async Task<GuardedReply> SendOnceAsync(Operation operation, string relative, string token, int maxBytes, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(http.BaseUri, relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        LogRequest(operation);
        GuardedReply reply;
        try
        {
            reply = await GuardedHttp.SendAsync(http.Client, request, RequestTimeout, maxBytes, status => status is 200, ct);
        }
        catch (HttpTransportException)
        {
            LogUnreachable(operation);
            throw new StravaApiException(StravaApiError.Unavailable);
        }

        LogResponse(operation, reply.Status);

        // Strava ha risposto: la richiesta e' contata (anche se il corpo non e' utilizzabile). La registrazione non si annulla col chiamante.
        var headers = StravaRateLimitHeaders.Parse(reply.RateLimit, reply.RateUsage);
        await limiter.RecordResponseAsync(headers, tooManyRequests: reply.Status == 429, CancellationToken.None);
        if (reply.Status == 429)
        {
            var resetAt = await limiter.GetPausedUntilAsync(CancellationToken.None) ?? clock.GetUtcNow().AddMinutes(1);
            throw new StravaRateLimitedException(resetAt);
        }

        return reply.BodyTooLarge ? throw new StravaApiException(StravaApiError.TooLarge, reply.Status) : reply;
    }

    private async Task<string> TokenAsync(Guid userId, CancellationToken ct)
    {
        var result = await identity.GetStravaTokenAsync(userId, ct);
        return result switch
        {
            IdentityTokenResult.Success success => success.AccessToken,
            IdentityTokenResult.NotLinked => throw new StravaApiException(StravaApiError.NotLinked),
            _ => throw new StravaApiException(StravaApiError.ReauthRequired),   // l'unico caso rimasto (il tipo e' chiuso)
        };
    }

    private static StravaApiException Fail(int status) => status switch
    {
        401 => new(StravaApiError.Unauthorized, status),
        403 => new(StravaApiError.Forbidden, status),
        >= 500 => new(StravaApiError.Unavailable, status),
        _ => new(StravaApiError.Rejected, status),
    };

    private static JsonDocument ParseDocument(byte[]? body)
    {
        try
        {
            return JsonDocument.Parse(body ?? throw new JsonException());
        }
        catch (JsonException)
        {
            throw new StravaApiException(StravaApiError.Malformed, 200);
        }
    }

    private static List<StravaActivitySummary> ParseList(byte[]? body)
    {
        using var document = ParseDocument(body);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new StravaApiException(StravaApiError.Malformed, 200);
        }

        var list = new List<StravaActivitySummary>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("id", out var id)
                || id.ValueKind != JsonValueKind.Number
                || !id.TryGetInt64(out var activityId)
                || activityId <= 0)
            {
                continue;   // una voce senza id utilizzabile non si puo' recuperare: non fa fallire l'intera pagina
            }

            DateTimeOffset? start = item.TryGetProperty("start_date", out var date)
                && date.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(date.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                    ? parsed
                    : null;
            list.Add(new StravaActivitySummary(activityId, start));
        }

        return list;
    }

    // Solo il nome dell'operazione e lo stato HTTP: niente URL, query, token, intestazioni, corpi o identificativi.
    [LoggerMessage(EventId = 1, Level = LogLevel.Trace, Message = "Strava: richiesta {Operation} inviata")]
    private partial void LogRequest(Operation operation);

    [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "Strava: richiesta {Operation} conclusa con stato {Status}")]
    private partial void LogResponse(Operation operation, int status);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "Strava: richiesta {Operation} senza risposta (rete o tempo scaduto)")]
    private partial void LogUnreachable(Operation operation);

    [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "Strava: token rifiutato per {Operation}, nuovo tentativo con un token rinnovato")]
    private partial void LogTokenRenewed(Operation operation);
}
