using System.Globalization;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace Metrica.Identity;

/// <summary>
/// Limite delle chiamate agli endpoint interni <c>/internal/*</c> PER CHIAMANTE AUTENTICATO (strava-sync T03): partizione =
/// il <c>client_id</c> del token. Sta come filtro dell'endpoint, DOPO l'autenticazione (il limitatore di ASP.NET Core gira prima
/// dell'autenticazione e non conoscerebbe il chiamante): le richieste anonime o con token sbagliato non consumano il tetto del
/// chiamante vero. Tetto: <c>Identity:RateLimit:InternalPermitPerMinute</c>, letto alla prima richiesta.
/// </summary>
internal sealed class InternalCallerLimiter : IDisposable
{
    private readonly PartitionedRateLimiter<string> _limiter;

    public InternalCallerLimiter(IOptions<IdentityServiceOptions> options)
    {
        _limiter = PartitionedRateLimiter.Create<string, string>(caller =>
            RateLimitPartition.GetFixedWindowLimiter(
                caller,
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = options.Value.RateLimit.InternalPermitPerMinute,
                    Window = ServiceRateLimits.Window,
                    QueueLimit = 0,
                    AutoReplenishment = true,
                }));
    }

    public RateLimitLease Acquire(string caller) => _limiter.AttemptAcquire(caller);

    public void Dispose() => _limiter.Dispose();

    /// <summary>Filtro di endpoint: 429 con <c>Retry-After</c> oltre il tetto del chiamante.</summary>
    public static async ValueTask<object?> FilterAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var caller = http.User.FindFirst(OpenIddict.Abstractions.OpenIddictConstants.Claims.ClientId)?.Value ?? "?";
        using var lease = http.RequestServices.GetRequiredService<InternalCallerLimiter>().Acquire(caller);
        if (lease.IsAcquired)
        {
            return await next(context);
        }

        ServiceRateLimits.SetRetryAfter(http, lease);
        return AccountProblems.RateLimited();
    }
}

internal static class ServiceRateLimits
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    /// <summary><c>Retry-After</c> in secondi interi, tra 1 e la durata della finestra (come il limitatore degli account).</summary>
    public static void SetRetryAfter(HttpContext http, RateLimitLease lease)
    {
        var seconds = lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
            ? Math.Clamp((int)Math.Ceiling(retryAfter.TotalSeconds), 1, (int)Window.TotalSeconds)
            : (int)Window.TotalSeconds;
        http.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// Limite delle richieste <c>client_credentials</c> a <c>/connect/token</c> PER CLIENT E INDIRIZZO (strava-sync T03, DEC-016: seconda
/// difesa dopo il blocco del gateway). Gira prima di OpenIddict, quindi conta anche i tentativi con il segreto sbagliato: chi prova
/// a indovinarlo si ferma al tetto (<c>Identity:RateLimit:TokenPermitPerMinute</c>) senza impedire al client vero, che arriva da
/// un altro indirizzo, di avere il suo contatore. Le richieste di altri grant (codice, rinnovo) non sono toccate. Il corpo del form
/// si legge una volta sola (la lettura e' in cache: OpenIddict la riusa); un corpo che non si legge passa a OpenIddict, che lo rifiuta.
/// </summary>
internal sealed class ClientCredentialsRateLimitMiddleware
{
    private const string TokenPath = "/connect/token";
    private const int MaxClientIdLength = 128;

    private readonly RequestDelegate _next;
    private readonly PartitionedRateLimiter<string> _limiter;

    public ClientCredentialsRateLimitMiddleware(RequestDelegate next, IOptions<IdentityServiceOptions> options)
    {
        _next = next;
        _limiter = PartitionedRateLimiter.Create<string, string>(key =>
            RateLimitPartition.GetFixedWindowLimiter(
                key,
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = options.Value.RateLimit.TokenPermitPerMinute,
                    Window = ServiceRateLimits.Window,
                    QueueLimit = 0,
                    AutoReplenishment = true,
                }));
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (HttpMethods.IsPost(context.Request.Method)
            && context.Request.Path.Equals(TokenPath, StringComparison.OrdinalIgnoreCase)
            && context.Request.HasFormContentType
            && await ClientCredentialsClientAsync(context) is { } clientId)
        {
            var key = clientId + "|" + AccountServiceCollectionExtensions.ClientKey(context.Connection.RemoteIpAddress);
            using var lease = _limiter.AttemptAcquire(key);
            if (!lease.IsAcquired)
            {
                ServiceRateLimits.SetRetryAfter(context, lease);
                await AccountProblems.RateLimited().ExecuteAsync(context);
                return;
            }
        }

        await _next(context);
    }

    /// <summary>L'identificativo del client se la richiesta e' un <c>client_credentials</c> (anche vuoto: <c>"?"</c>), altrimenti <c>null</c>.</summary>
    private static async Task<string?> ClientCredentialsClientAsync(HttpContext context)
    {
        try
        {
            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            if (form["grant_type"] != "client_credentials")
            {
                return null;
            }

            var clientId = form["client_id"].ToString();
            if (clientId.Length == 0 && context.Request.Headers.Authorization.ToString() is { } header
                && header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            {
                clientId = ClientIdOfBasic(header["Basic ".Length..]);
            }

            return clientId.Length is > 0 and <= MaxClientIdLength ? clientId : "?";
        }
        catch (Exception exception) when (exception is InvalidDataException or BadHttpRequestException or IOException)
        {
            return null;   // corpo illeggibile: lo gestisce OpenIddict (che lo rifiuta)
        }
    }

    private static string ClientIdOfBasic(string credentials)
    {
        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(credentials.Trim()));
            var separator = decoded.IndexOf(':', StringComparison.Ordinal);
            return Uri.UnescapeDataString(separator < 0 ? decoded : decoded[..separator]);
        }
        catch (FormatException)
        {
            return string.Empty;
        }
    }
}
