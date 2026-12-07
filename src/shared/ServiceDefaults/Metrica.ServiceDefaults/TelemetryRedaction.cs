using System.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace Metrica.ServiceDefaults;

/// <summary>
/// Mascheramento degli span (REQ-026, DEC-012): il webhook di Strava ha il segreto nel PERCORSO (<c>/webhooks/strava/{segreto}</c>) e il
/// token di verifica nella query della sfida, quindi <c>url.path</c>, <c>url.query</c>, <c>url.full</c> e gli equivalenti della vecchia
/// convenzione (<c>http.target</c>, <c>http.url</c>) degli span che li riguardano non devono mai portarli all'esportatore. Vale per gli span
/// di ASP.NET Core (server) e per quelli del client HTTP (il gateway che inoltra a ingestion); la query dei percorsi protetti si toglie del tutto.
/// </summary>
internal static class TelemetryRedaction
{
    /// <summary>Prefisso (per segmenti, senza distinzione di maiuscole) dei percorsi il cui resto e' un segreto.</summary>
    internal const string SensitivePrefix = "/webhooks/strava";

    /// <summary>Valore che sostituisce il percorso: il prefisso resta riconoscibile, il segreto no.</summary>
    internal const string MaskedPath = SensitivePrefix + "/*";

    internal static bool IsSensitivePath(string? path) =>
        path is not null && new PathString(path).StartsWithSegments(new PathString(SensitivePrefix), StringComparison.OrdinalIgnoreCase);

    /// <summary>Span del server (ASP.NET Core): sostituisce i tag del percorso e toglie la query.</summary>
    internal static void RedactServer(Activity activity, HttpRequest request)
    {
        if (!IsSensitivePath(request.Path.Value))
        {
            return;
        }

        Replace(activity, "url.path", MaskedPath);
        Replace(activity, "url.query", null);
        Replace(activity, "http.target", MaskedPath);
    }

    /// <summary>Span del client HTTP: stessa regola per <c>url.full</c> (l'URL assoluto verso il servizio) e per <c>http.url</c>.</summary>
    internal static void RedactClient(Activity activity, HttpRequestMessage request)
    {
        if (request.RequestUri is not { IsAbsoluteUri: true } uri || !IsSensitivePath(uri.AbsolutePath))
        {
            return;
        }

        var masked = uri.GetLeftPart(UriPartial.Authority) + MaskedPath;
        Replace(activity, "url.full", masked);
        Replace(activity, "http.url", masked);
        Replace(activity, "url.path", MaskedPath);
        Replace(activity, "url.query", null);
    }

    // Si tocca solo cio' che lo span ha gia' (nessun tag inventato); un valore nullo toglie il tag.
    private static void Replace(Activity activity, string key, string? value)
    {
        if (activity.GetTagItem(key) is not null)
        {
            activity.SetTag(key, value);
        }
    }
}
