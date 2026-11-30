using System.Net;
using System.Text.Json;
using Metrica.ServiceDefaults;

namespace Metrica.Gateway;

/// <summary>Esito di un rinnovo: accettato, rifiutato da identity (la sessione non e' piu' valida) o non raggiungibile.</summary>
internal enum RefreshOutcome
{
    Succeeded,
    Rejected,
    Unavailable,
}

internal sealed record RefreshResult(RefreshOutcome Outcome, SessionTokens? Tokens = null)
{
    /// <summary>Solo l'esito, mai i token.</summary>
    public override string ToString() => $"RefreshResult {{ Outcome = {Outcome} }}";
}

/// <summary>
/// Dichiara sicuro il canale interno http verso identity (DEC-022): fuori da Development OpenIddict richiede che la richiesta
/// sia vista come https, e il canale e' ristretto a loopback (DEC-020), quindi ogni richiesta porta <c>X-Forwarded-Proto: https</c>.
/// Si usa per tutte le chiamate interne del gateway (token, revoca) e per il gestore OIDC.
/// </summary>
internal sealed class InternalChannelHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Remove("X-Forwarded-Proto");
        request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>
/// Chiamate server-a-server del gateway verso identity: rinnovo del token e revoca del refresh token, con le credenziali del
/// client riservato. Nessuna risposta, nessun token, nessun secret e nessuna eccezione finisce nei log (solo il tipo dell'errore).
/// </summary>
internal sealed class OidcBackchannel : IDisposable
{
    private const int MaxResponseBytes = 64 * 1024;

    private readonly BffOptions _options;
    private readonly BffOidcConfigurationManager _endpoints;
    private readonly HttpClient _http;
    private readonly ILogger _logger;

    public OidcBackchannel(BffOptions options, BffOidcConfigurationManager endpoints, HttpClient http, ILogger logger)
    {
        _options = options;
        _endpoints = endpoints;
        _http = http;
        _logger = logger;
    }

    /// <summary>Gestore dei messaggi del canale interno: nessun redirect seguito, intestazione di DEC-022 se l'indirizzo e' http.</summary>
    public static HttpMessageHandler CreateHandler(AuthOptions auth)
    {
        HttpMessageHandler handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false, // refresh token e client secret non passano da un proxy di sistema
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        };
        return new Uri(auth.BackchannelAddress!).Scheme == Uri.UriSchemeHttp ? new InternalChannelHandler(handler) : handler;
    }

    public static HttpClient CreateClient(AuthOptions auth) => new(CreateHandler(auth), disposeHandler: true)
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    public async Task<RefreshResult> RefreshAsync(string refreshToken, DateTimeOffset now)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoints.TokenEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["refresh_token"] = refreshToken,
                    ["client_id"] = _options.ClientId!,
                    ["client_secret"] = _options.ClientSecret!,
                }),
            };
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
            {
                _logger.LogInformation("Rinnovo della sessione rifiutato da identity (stato {Status}).", (int)response.StatusCode);
                return new RefreshResult(RefreshOutcome.Rejected);
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Rinnovo della sessione non riuscito: identity ha risposto {Status}.", (int)response.StatusCode);
                return new RefreshResult(RefreshOutcome.Unavailable);
            }

            using var document = JsonDocument.Parse(await ReadLimitedAsync(response));
            var root = document.RootElement;
            var access = root.TryGetProperty("access_token", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            var newRefresh = root.TryGetProperty("refresh_token", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            if (string.IsNullOrEmpty(access)
                || !root.TryGetProperty("expires_in", out var expiresIn)
                || !expiresIn.TryGetInt64(out var seconds)
                || seconds <= 0)
            {
                _logger.LogWarning("Rinnovo della sessione non riuscito: risposta di identity non valida.");
                return new RefreshResult(RefreshOutcome.Unavailable);
            }

            // Con la rotazione identity restituisce un nuovo refresh token; se non lo restituisce resta valido il precedente.
            return new RefreshResult(
                RefreshOutcome.Succeeded,
                new SessionTokens(access, string.IsNullOrEmpty(newRefresh) ? refreshToken : newRefresh, now.AddSeconds(seconds)));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException or IOException)
        {
            _logger.LogWarning("Rinnovo della sessione non riuscito ({ErrorType}).", ex.GetType().Name);
            return new RefreshResult(RefreshOutcome.Unavailable);
        }
    }

    /// <summary>Revoca il refresh token su identity. Un errore e' tollerato (registrato senza dati): restituisce <c>false</c>.</summary>
    public async Task<bool> RevokeAsync(string refreshToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoints.RevocationEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["token"] = refreshToken,
                    ["token_type_hint"] = "refresh_token",
                    ["client_id"] = _options.ClientId!,
                    ["client_secret"] = _options.ClientSecret!,
                }),
            };
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            _logger.LogWarning("Revoca del refresh token non riuscita: identity ha risposto {Status}.", (int)response.StatusCode);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning("Revoca del refresh token non riuscita ({ErrorType}).", ex.GetType().Name);
            return false;
        }
    }

    public void Dispose() => _http.Dispose();

    private static async Task<string> ReadLimitedAsync(HttpResponseMessage response)
    {
        if (response.Content.Headers.ContentLength > MaxResponseBytes)
        {
            throw new InvalidDataException("Risposta oltre il tetto.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync();
        using var buffer = new MemoryStream();
        var chunk = new byte[8 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
            {
                throw new InvalidDataException("Risposta oltre il tetto.");
            }

            buffer.Write(chunk, 0, read);
        }

        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }
}
