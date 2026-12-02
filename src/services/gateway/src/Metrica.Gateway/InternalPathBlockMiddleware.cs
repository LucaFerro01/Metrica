using Microsoft.AspNetCore.Http;

namespace Metrica.Gateway;

/// <summary>
/// Blocco dei percorsi interni di <c>identity</c> (DEC-016): la rotta <c>identity</c> e' anonima e inoltra qualunque percorso, quindi
/// senza questo middleware <c>/internal/**</c> (endpoint di servizio) e gli endpoint OIDC non destinati al browser
/// (<c>/connect/token</c>, <c>/connect/revocation</c>, <c>/connect/introspect</c>) sarebbero raggiungibili da Internet. Risponde 404 a corpo
/// vuoto (come un percorso senza rotta) PRIMA di YARP, quindi senza contattare il backend.
/// <para>
/// Il confronto e' sul percorso NORMALIZZATO, perche' il backend lo normalizza a sua volta: percent-encoding decodificato (anche piu' volte,
/// cosi' <c>%2569</c> non sfugge), <c>\</c> trattata come <c>/</c>, barre duplicate e segmenti <c>.</c> eliminati, <c>..</c> risolti, senza
/// distinzione di maiuscole, con o senza barra finale; poi il prefisso di rotta <c>/api/identity</c> si toglie. Il blocco scatta anche se
/// solo una delle due letture (con i <c>..</c> risolti o lasciati) porta sotto <c>/api/identity</c>. Il percorso non si registra mai nei log.
/// </para>
/// Va dopo <see cref="CsrfMiddleware"/> (che resta invariato) e prima di YARP.
/// </summary>
internal sealed class InternalPathBlockMiddleware(RequestDelegate next)
{
    private const int MaxDecodeRounds = 5;

    private static readonly string[] BlockedConnectEndpoints = ["token", "revocation", "introspect"];

    public Task InvokeAsync(HttpContext context)
    {
        if (IsBlocked(context.Request.Path.Value))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        return next(context);
    }

    /// <summary>Vero se il percorso (cosi' come arriva al gateway) porta a un percorso interno o a un endpoint OIDC non pubblico di identity.</summary>
    public static bool IsBlocked(string? path)
    {
        var decoded = Decode(path ?? string.Empty);
        return IsBlocked(Segments(decoded, resolveDots: true)) || IsBlocked(Segments(decoded, resolveDots: false));
    }

    private static bool IsBlocked(List<string> segments)
    {
        if (segments.Count < 2
            || !string.Equals(segments[0], "api", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(segments[1], "identity", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Percorso verso identity dopo la rimozione del prefisso di rotta.
        var rest = segments.Skip(2).ToList();
        if (rest.Count == 0)
        {
            return false;
        }

        if (string.Equals(rest[0], "internal", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return rest.Count == 2
            && string.Equals(rest[0], "connect", StringComparison.OrdinalIgnoreCase)
            && BlockedConnectEndpoints.Contains(rest[1], StringComparer.OrdinalIgnoreCase);
    }

    private static string Decode(string value)
    {
        for (var round = 0; round < MaxDecodeRounds && value.Contains('%', StringComparison.Ordinal); round++)
        {
            string decoded;
            try
            {
                decoded = Uri.UnescapeDataString(value);
            }
            catch (UriFormatException)
            {
                break;
            }

            if (decoded == value)
            {
                break;
            }

            value = decoded;
        }

        return value.Replace('\\', '/');
    }

    private static List<string> Segments(string path, bool resolveDots)
    {
        var segments = new List<string>();
        foreach (var segment in path.Split('/'))
        {
            var trimmed = segment.Trim();
            if (trimmed.Length == 0 || trimmed == ".")
            {
                continue;
            }

            if (trimmed == ".." && resolveDots)
            {
                if (segments.Count > 0)
                {
                    segments.RemoveAt(segments.Count - 1);
                }

                continue;
            }

            segments.Add(trimmed);
        }

        return segments;
    }
}
