using System.Net;
using System.Net.Http.Headers;

namespace Metrica.Ingestion.Strava;

/// <summary>La richiesta non ha avuto una risposta utilizzabile dal trasporto (irraggiungibile, interrotta, tempo scaduto). Nessun testo di sistema: il chiamante vede solo il tipo.</summary>
internal sealed class HttpTransportException() : Exception("Il trasporto HTTP non ha prodotto una risposta.");

/// <summary>
/// Risposta di una richiesta guardata: stato, le due intestazioni di utilizzo di Strava (grezze) e il corpo (se richiesto e dentro il tetto).
/// <see cref="BodyTooLarge"/> vale quando il corpo supera il tetto: lo stato e le intestazioni restano disponibili, il corpo no.
/// </summary>
internal readonly record struct GuardedReply(int Status, string? RateLimit, string? RateUsage, byte[]? Body, bool BodyTooLarge);

/// <summary>
/// Regole comuni dei client HTTP fatti a mano (DEC-011, come <c>StravaRefreshClient</c> di identity e il gateway): <c>SocketsHttpHandler</c> senza
/// redirect ne' cookie, tempo massimo sull'INTERA operazione (intestazioni e corpo, non solo le intestazioni) e tetto sul corpo letto.
/// Nulla di cio' che passa di qui (indirizzi, intestazioni, corpi) finisce in un log o in un'eccezione.
/// </summary>
internal static class GuardedHttp
{
    public static HttpClient CreateClient(bool decompress, bool useProxy)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = useProxy,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = decompress ? DecompressionMethods.All : DecompressionMethods.None,
        };

        // Il tempo massimo lo da SendAsync con un token: HttpClient.Timeout non coprirebbe la lettura del corpo.
        return new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>
    /// Invia la richiesta e legge il corpo (solo se <paramref name="wantBody"/> lo chiede per quello stato) fino a <paramref name="maxBodyBytes"/>.
    /// L'annullamento di <paramref name="cancellationToken"/> si propaga; il tempo scaduto e ogni errore di rete sono <see cref="HttpTransportException"/>.
    /// </summary>
    public static async Task<GuardedReply> SendAsync(
        HttpClient http,
        HttpRequestMessage request,
        TimeSpan timeout,
        int maxBodyBytes,
        Func<int, bool> wantBody,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeout);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            var status = (int)response.StatusCode;
            var limit = First(response.Headers, "X-RateLimit-Limit");
            var usage = First(response.Headers, "X-RateLimit-Usage");
            if (!wantBody(status))
            {
                return new GuardedReply(status, limit, usage, null, false);
            }

            if (response.Content.Headers.ContentLength is { } declared && declared > maxBodyBytes)
            {
                return new GuardedReply(status, limit, usage, null, true);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(linked.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, linked.Token)) > 0)
            {
                if (buffer.Length + read > maxBodyBytes)
                {
                    return new GuardedReply(status, limit, usage, null, true);
                }

                buffer.Write(chunk, 0, read);
            }

            return new GuardedReply(status, limit, usage, buffer.ToArray(), false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpTransportException();   // tempo massimo scaduto
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidOperationException)
        {
            throw new HttpTransportException();
        }
    }

    private static string? First(HttpResponseHeaders headers, string name) =>
        headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
}
