using Microsoft.AspNetCore.Http;
using Yarp.ReverseProxy.Transforms;
using Yarp.ReverseProxy.Transforms.Builder;

namespace Metrica.Gateway;

/// <summary>
/// CONFINE DELLE CREDENZIALI (REQ-020, DEC-012): cio' che il client invia come <c>Authorization</c> o come cookie non arriva mai ai
/// servizi, che ricevono soltanto il token del gateway.
/// <list type="bullet">
/// <item>Rotte dei servizi (ogni rotta diversa da <c>identity</c>, anche una aggiunta per configurazione): si scartano
/// <c>Authorization</c> e TUTTI i cookie (compreso <c>metrica.session</c>) e si aggiunge <c>Authorization: Bearer</c> con
/// l'access token della sessione; senza sessione utilizzabile la richiesta e' chiusa con 401 prima di contattare il servizio.</item>
/// <item>Rotta <c>identity</c>: si scarta <c>Authorization</c> e si inoltrano solo i cookie di <c>identity</c>
/// (<c>metrica.identity</c>, <c>metrica.external</c>, <c>.AspNetCore.Correlation.Strava.*</c>); mai <c>metrica.session</c> ne' i cookie
/// di correlazione e di nonce del client OIDC del gateway. Il token non viene aggiunto: identity e' raggiungibile senza sessione.</item>
/// <item>Rotta <c>strava-webhook</c> (modalita' «pubblica», DEC-016): rotta anonima chiamata da Strava, senza sessione. Si scartano
/// <c>Authorization</c>, <c>Proxy-Authorization</c> e TUTTI i cookie del client, non si aggiunge alcun Bearer e non si cerca la sessione
/// (altrimenti ogni richiesta darebbe 401).</item>
/// </list>
/// Nessun valore scartato o aggiunto viene registrato nei log (REQ-026).
/// </summary>
internal static class CredentialBoundary
{
    /// <summary>Identificativo della rotta di <c>identity</c> nel file di configurazione.</summary>
    public const string IdentityRouteId = "identity";

    /// <summary>Identificativo della rotta pubblica del webhook di Strava nel file di configurazione (DEC-003, DEC-016).</summary>
    public const string WebhookRouteId = "strava-webhook";

    private const string StravaCorrelationPrefix = ".AspNetCore.Correlation.Strava.";

    private static readonly string[] IdentityCookieNames = ["metrica.identity", "metrica.external"];

    public static bool IsIdentityCookie(string name) =>
        IdentityCookieNames.Contains(name, StringComparer.Ordinal) || name.StartsWith(StravaCorrelationPrefix, StringComparison.Ordinal);

    public static void AddTransforms(TransformBuilderContext context)
    {
        var toIdentity = string.Equals(context.Route.RouteId, IdentityRouteId, StringComparison.Ordinal);
        var isPublic = string.Equals(context.Route.RouteId, WebhookRouteId, StringComparison.Ordinal);
        context.AddRequestTransform(async request =>
        {
            var proxy = request.ProxyRequest;
            proxy.Headers.Remove("Authorization");
            proxy.Headers.Remove("Proxy-Authorization");
            proxy.Headers.Remove("Cookie");
            proxy.Headers.Remove("Cookie2");

            if (isPublic)
            {
                // Rotta pubblica: nessuna credenziale in uscita, ne' cookie ne' Bearer, e nessuna sessione richiesta.
                return;
            }

            if (toIdentity)
            {
                var allowed = AllowedIdentityCookies(request.HttpContext.Request.Headers.Cookie);
                if (allowed.Length > 0)
                {
                    proxy.Headers.TryAddWithoutValidation("Cookie", allowed);
                }

                return;
            }

            var token = await request.HttpContext.RequestServices.GetRequiredService<ISessionTokenProvider>()
                .GetAccessTokenAsync(request.HttpContext, request.HttpContext.RequestAborted);
            if (token is null)
            {
                // Sessione sparita nel frattempo o rinnovo rifiutato (oppure rotta senza politica): 401 a corpo vuoto, senza contattare
                // il servizio. YARP interrompe l'inoltro quando una trasformazione imposta la risposta.
                request.HttpContext.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            proxy.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        });
    }

    /// <summary>I soli cookie di identity tra quelli del client, nell'ordine originale (separati da "; "), oppure stringa vuota.</summary>
    public static string AllowedIdentityCookies(IEnumerable<string?> cookieHeaders)
    {
        var kept = new List<string>();
        foreach (var header in cookieHeaders)
        {
            foreach (var pair in (header ?? string.Empty).Split(';'))
            {
                var trimmed = pair.Trim();
                var separator = trimmed.IndexOf('=');
                if (separator > 0 && IsIdentityCookie(trimmed[..separator].TrimEnd()))
                {
                    kept.Add(trimmed);
                }
            }
        }

        return string.Join("; ", kept);
    }
}
