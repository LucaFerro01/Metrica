using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace Metrica.Gateway;

/// <summary>
/// Difese della rotta pubblica <c>/webhooks/strava/*</c> (DEC-003, DEC-012; REQ-008): la rotta e' anonima, quindi limite di frequenza
/// e limite di corpo propri, applicati PRIMA di YARP (il backend non viene contattato oltre i limiti).
/// <list type="number">
/// <item>Frequenza: <see cref="WebhookOptions.PermitPerMinute"/> richieste al minuto PER INDIRIZZO del client (finestra fissa), oltre 429 con
/// <c>Retry-After</c>. Limite noto: dietro un tunnel l'indirizzo remoto e' quasi sempre loopback, quindi la partizione e' di fatto globale.</item>
/// <item>Corpo: <c>Content-Length</c> oltre <see cref="WebhookOptions.MaxBodyBytes"/> = 413 e <c>Connection: close</c> (come
/// <see cref="RequestBodyLimitMiddleware"/>); per i corpi chunked il limite e' imposto anche a Kestrel con
/// <see cref="IHttpMaxRequestBodySizeFeature"/>.</item>
/// </list>
/// Non registra mai percorso, query o corpo (il segreto sta nel percorso: REQ-026).
/// </summary>
internal sealed class WebhookMiddleware(RequestDelegate next, IOptions<GatewayOptions> options, WebhookRateLimiter limiter)
{
    private static readonly PathString Prefix = new("/webhooks/strava");

    public Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return next(context);
        }

        using (var lease = limiter.Acquire(context.Connection.RemoteIpAddress?.ToString() ?? "sconosciuto"))
        {
            if (!lease.IsAcquired)
            {
                var seconds = lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
                    ? Math.Clamp((int)Math.Ceiling(retryAfter.TotalSeconds), 1, 60)
                    : 60;
                context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                return Task.CompletedTask;
            }
        }

        var maxBodyBytes = options.Value.Webhook.MaxBodyBytes;
        if (context.Request.ContentLength > maxBodyBytes)
        {
            // Il corpo non verra' letto: si chiude la connessione invece di tenerla aperta in attesa di byte inutili.
            context.Response.Headers.Connection = "close";
            return Results.Problem(
                statusCode: StatusCodes.Status413PayloadTooLarge,
                type: "urn:metrica:problem:webhook-body-too-large",
                title: "Richiesta troppo grande.",
                detail: "Il corpo della richiesta supera la dimensione massima consentita.")
                .ExecuteAsync(context);
        }

        // Corpi senza Content-Length (chunked): e' Kestrel a interrompere la lettura oltre il limite della rotta.
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
        {
            bodyLimit.MaxRequestBodySize = maxBodyBytes;
        }

        return next(context);
    }
}

/// <summary>Limitatore di frequenza del webhook: finestra fissa di un minuto per indirizzo; il tetto si legge alla prima richiesta.</summary>
internal sealed class WebhookRateLimiter : IDisposable
{
    private readonly PartitionedRateLimiter<string> _limiter;

    public WebhookRateLimiter(IOptions<GatewayOptions> options)
    {
        _limiter = PartitionedRateLimiter.Create<string, string>(address =>
            RateLimitPartition.GetFixedWindowLimiter(
                address,
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = options.Value.Webhook.PermitPerMinute,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true,
                }));
    }

    public RateLimitLease Acquire(string address) => _limiter.AttemptAcquire(address);

    public void Dispose() => _limiter.Dispose();
}
