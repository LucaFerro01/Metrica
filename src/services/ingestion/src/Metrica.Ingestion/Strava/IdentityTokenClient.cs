using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Metrica.Ingestion.Strava;

/// <summary>
/// Client di <c>identity</c> (strava-sync T08; DEC-001, DEC-002, DEC-011). Token di servizio con <c>client_credentials</c> per il client
/// <c>metrica-ingestion</c> (scope <c>identity-internal</c>) dall'indirizzo INTERNO di <c>identity</c>, in cache fino a poco prima della
/// scadenza e rinnovato da una sola richiesta alla volta; se <c>identity</c> rifiuta il token (401) se ne chiede uno nuovo una volta sola.
/// <c>HttpClient</c> proprio (non la fabbrica, che registrerebbe gli indirizzi), creato alla prima chiamata: nessun redirect, nessun cookie,
/// tempo massimo di 10 secondi sull'intera operazione, tetto di 64 KiB sulle risposte, nessun proxy. Con un indirizzo http si invia
/// <c>X-Forwarded-Proto: https</c> (DEC-022 di identity: il canale interno su loopback e' dichiarato sicuro dal chiamante).
/// </summary>
/// <remarks>
/// Privacy (REQ-026): nei log solo il nome dell'operazione e lo stato HTTP; mai indirizzi, token, segreto, corpi, intestazioni o
/// identificativi. Le eccezioni hanno messaggio fisso e nessuna eccezione interna. Il token Strava restituito non si conserva.
/// </remarks>
internal sealed partial class IdentityTokenClient(IOptions<IdentityClientOptions> options, TimeProvider clock, ILogger<IdentityTokenClient> logger)
    : IIdentityTokenClient, IDisposable
{
    /// <summary>Tetto di ogni risposta di identity (sono piccole: un token, un id utente).</summary>
    public const int MaxResponseBytes = 64 * 1024;

    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Margine di rinnovo del token di servizio: 60 secondi, o la meta' della sua vita se e' piu' corta.</summary>
    private static readonly TimeSpan RenewMargin = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private readonly Lazy<HttpClient> _http = new(() => GuardedHttp.CreateClient(decompress: false, useProxy: false));
    private string? _serviceToken;
    private DateTimeOffset _renewAt;

    private enum Operation
    {
        ServiceToken,
        StravaToken,
        AthleteLookup,
        Deauthorize,
    }

    public async Task<IdentityTokenResult> GetStravaTokenAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var body = JsonSerializer.Serialize(new { userId });
        var reply = await SendInternalAsync(Operation.StravaToken, HttpMethod.Post, "internal/strava/tokens", body, cancellationToken);
        switch (reply.Status)
        {
            case 200:
                return ParseToken(reply.Body);
            case 404 when IsProblem(reply.Body, ProblemNotLinked):
                return new IdentityTokenResult.NotLinked();
            case 409:
                return new IdentityTokenResult.ReauthRequired();
            default:
                throw Fail(reply.Status);
        }
    }

    public async Task<Guid?> FindUserByAthleteAsync(long athleteId, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(athleteId);
        var reply = await SendInternalAsync(
            Operation.AthleteLookup, HttpMethod.Get, "internal/strava/athletes/" + athleteId.ToString(CultureInfo.InvariantCulture), null, cancellationToken);
        switch (reply.Status)
        {
            case 200:
                return ParseUser(reply.Body);
            case 404 when IsProblem(reply.Body, ProblemNotFound):
                return null;
            default:
                throw Fail(reply.Status);
        }
    }

    public async Task<bool> MarkDeauthorizedAsync(long athleteId, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(athleteId);
        var reply = await SendInternalAsync(Operation.Deauthorize, HttpMethod.Post, "internal/strava/deauthorized", JsonSerializer.Serialize(new { athleteId }), cancellationToken);
        return reply.Status switch
        {
            204 or 200 => true,
            404 when IsProblem(reply.Body, ProblemNotFound) => false,
            _ => throw Fail(reply.Status),
        };
    }

    public void Dispose()
    {
        if (_http.IsValueCreated)
        {
            _http.Value.Dispose();
        }

        _tokenGate.Dispose();
    }

    /// <summary>Chiamata a un endpoint interno col token di servizio: 401 → un solo nuovo token e un solo nuovo tentativo.</summary>
    private async Task<GuardedReply> SendInternalAsync(Operation operation, HttpMethod method, string relative, string? jsonBody, CancellationToken ct)
    {
        var settings = Configured();
        string? rejected = null;
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetServiceTokenAsync(settings, rejected, ct);
            using var request = NewRequest(settings, method, relative);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (jsonBody is not null)
            {
                request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            }

            var reply = await TransportAsync(operation, request, ct);
            if (reply.Status != 401)
            {
                return reply;
            }

            if (attempt == 1)
            {
                throw new IdentityClientException(IdentityFailure.Unauthorized);
            }

            rejected = token;   // identity non riconosce il token: si scarta quello in cache e se ne chiede uno nuovo (una volta sola)
            LogServiceTokenRejected();
        }
    }

    private async Task<string> GetServiceTokenAsync(IdentityClientOptions settings, string? rejected, CancellationToken ct)
    {
        await _tokenGate.WaitAsync(ct);
        try
        {
            if (rejected is not null && _serviceToken == rejected)
            {
                _serviceToken = null;
            }

            if (_serviceToken is not null && clock.GetUtcNow() < _renewAt)
            {
                return _serviceToken;
            }

            _serviceToken = null;
            using var request = NewRequest(settings, HttpMethod.Post, "connect/token");
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = settings.ClientId.Trim(),
                ["client_secret"] = settings.ClientSecret!.Trim(),
                ["scope"] = IdentityClientOptions.InternalScope,
            });
            var reply = await TransportAsync(Operation.ServiceToken, request, ct);
            if (reply.Status != 200)
            {
                throw Fail(reply.Status);
            }

            var (token, lifetime) = ParseServiceToken(reply.Body);
            var margin = TimeSpan.FromTicks(Math.Min(RenewMargin.Ticks, lifetime.Ticks / 2));
            _serviceToken = token;
            _renewAt = clock.GetUtcNow() + lifetime - margin;
            LogServiceTokenObtained();
            return token;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private async Task<GuardedReply> TransportAsync(Operation operation, HttpRequestMessage request, CancellationToken ct)
    {
        LogRequest(operation);
        GuardedReply reply;
        try
        {
            reply = await GuardedHttp.SendAsync(_http.Value, request, RequestTimeout, MaxResponseBytes, status => status is 200 or 404, ct);
        }
        catch (HttpTransportException)
        {
            LogUnreachable(operation);
            throw new IdentityClientException(IdentityFailure.Unavailable);
        }

        LogResponse(operation, reply.Status);
        if (reply.BodyTooLarge)
        {
            throw new IdentityClientException(IdentityFailure.Unavailable);
        }

        return reply;
    }

    private HttpRequestMessage NewRequest(IdentityClientOptions settings, HttpMethod method, string relative)
    {
        var baseUri = new Uri(settings.InternalAddress!.Trim().TrimEnd('/') + "/", UriKind.Absolute);
        var request = new HttpRequestMessage(method, new Uri(baseUri, relative));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (baseUri.Scheme == Uri.UriSchemeHttp)
        {
            // DEC-022: fuori da Development identity richiede una richiesta "sicura"; su http (solo loopback) lo dichiariamo noi.
            request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        }

        return request;
    }

    private IdentityClientOptions Configured()
    {
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.InternalAddress)
            || string.IsNullOrWhiteSpace(settings.ClientSecret)
            || string.IsNullOrWhiteSpace(settings.ClientId)
            || !Uri.TryCreate(settings.InternalAddress.Trim(), UriKind.Absolute, out _))
        {
            throw new IdentityClientException(IdentityFailure.NotConfigured);
        }

        return settings;
    }

    /// <summary>Che cosa significa uno stato inatteso: 400 e reindirizzamenti sono rifiuti, 401/403 il client non e' accettato, 429/5xx si riprova.</summary>
    private static IdentityClientException Fail(int status) => new(status switch
    {
        401 or 403 => IdentityFailure.Unauthorized,
        429 or >= 500 => IdentityFailure.Unavailable,
        _ => IdentityFailure.Rejected,
    });

    private const string ProblemNotLinked = "urn:metrica:problem:not-linked";
    private const string ProblemNotFound = "urn:metrica:problem:not-found";

    /// <summary>
    /// Un 404 vale come «non collegato»/«non trovato» solo se e' il ProblemDetails di identity col tipo atteso: un 404 di un altro server (il
    /// gateway, un percorso o un indirizzo sbagliato) e' un rifiuto (<see cref="IdentityFailure.Rejected"/>), non un dato.
    /// </summary>
    private static bool IsProblem(byte[]? body, string type)
    {
        if (body is null)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("type", out var t)
                && t.ValueKind == JsonValueKind.String
                && t.GetString() == type;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static (string Token, TimeSpan Lifetime) ParseServiceToken(byte[]? body)
    {
        try
        {
            using var document = JsonDocument.Parse(body ?? throw new JsonException());
            var root = document.RootElement;
            var token = root.GetProperty("access_token").GetString();
            var seconds = root.GetProperty("expires_in").GetInt64();
            if (string.IsNullOrWhiteSpace(token) || seconds <= 0)
            {
                throw new JsonException();
            }

            return (token, TimeSpan.FromSeconds(Math.Min(seconds, 24 * 3600)));
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new IdentityClientException(IdentityFailure.Unavailable);
        }
    }

    private static IdentityTokenResult ParseToken(byte[]? body)
    {
        try
        {
            using var document = JsonDocument.Parse(body ?? throw new JsonException());
            var root = document.RootElement;
            var token = root.GetProperty("accessToken").GetString();
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new JsonException();
            }

            var scope = root.TryGetProperty("scope", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() ?? string.Empty : string.Empty;
            return new IdentityTokenResult.Success(token, root.GetProperty("athleteId").GetInt64(), scope, root.GetProperty("expiresAt").GetDateTimeOffset());
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new IdentityClientException(IdentityFailure.Unavailable);
        }
    }

    private static Guid ParseUser(byte[]? body)
    {
        try
        {
            using var document = JsonDocument.Parse(body ?? throw new JsonException());
            var userId = document.RootElement.GetProperty("userId").GetGuid();
            return userId == Guid.Empty ? throw new JsonException() : userId;
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new IdentityClientException(IdentityFailure.Unavailable);
        }
    }

    // Solo il nome dell'operazione e lo stato HTTP: niente indirizzi, token, corpi, intestazioni o identificativi.
    [LoggerMessage(EventId = 1, Level = LogLevel.Trace, Message = "identity: richiesta {Operation} inviata")]
    private partial void LogRequest(Operation operation);

    [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "identity: richiesta {Operation} conclusa con stato {Status}")]
    private partial void LogResponse(Operation operation, int status);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "identity: richiesta {Operation} senza risposta (rete, tempo scaduto o corpo anomalo)")]
    private partial void LogUnreachable(Operation operation);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "identity: token di servizio ottenuto")]
    private partial void LogServiceTokenObtained();

    [LoggerMessage(EventId = 5, Level = LogLevel.Information, Message = "identity: token di servizio rifiutato, se ne chiede uno nuovo")]
    private partial void LogServiceTokenRejected();
}
