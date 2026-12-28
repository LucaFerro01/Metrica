using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Metrica.Gateway;

/// <summary>
/// File della mappa (DEC-005, DEC-007): <c>GET|HEAD /api/maps/{**path}</c>, solo con sessione, con richieste a intervalli. Si serve
/// solo cio' che sta dentro la cartella configurata e ha un'estensione ammessa; tutto il resto e' 404 a corpo vuoto.
/// Il percorso su disco non si registra mai: al risultato si passa uno stream, non il nome del file.
/// </summary>
internal static class MapFilesEndpoint
{
    private static readonly Dictionary<string, string> ContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".pmtiles"] = "application/octet-stream",
        [".pbf"] = "application/x-protobuf",
        [".json"] = "application/json",
        [".png"] = "image/png",
    };

    public static IEndpointRouteBuilder MapMapFiles(this IEndpointRouteBuilder app)
    {
        app.MapMethods("/api/maps/{**path}", [HttpMethods.Get, HttpMethods.Head], Serve)
            .RequireAuthorization(BffExtensions.SessionPolicy)
            .ExcludeFromDescription();
        return app;
    }

    private static IResult Serve(HttpContext context, IOptions<GatewayOptions> options, IHostEnvironment environment, string? path)
    {
        var directory = options.Value.Maps.EffectiveDirectory(environment.IsDevelopment());
        if (directory is null || !IsAllowed(path, out var contentType) || Open(directory, path!) is not { } file)
        {
            return Results.StatusCode(StatusCodes.Status404NotFound);
        }

        context.Response.Headers.CacheControl = "private, max-age=3600";
        var version = file.LastModified.UtcTicks ^ file.Content.Length;
        return Results.File(
            file.Content,
            contentType,
            lastModified: file.LastModified,
            entityTag: new EntityTagHeaderValue($"\"{version:x}\""),
            enableRangeProcessing: true);
    }

    // Prima del disco: niente segmenti vuoti o che iniziano con "." (compresi "." e ".."), niente "\" (separatore su Windows) ne' ":" (unita' e flussi NTFS).
    private static bool IsAllowed(string? path, out string contentType)
    {
        contentType = string.Empty;
        if (string.IsNullOrEmpty(path)
            || path.AsSpan().IndexOfAny('\\', ':') >= 0
            || path.Split('/').Any(segment => segment.Length == 0 || segment[0] == '.')
            || !ContentTypes.TryGetValue(Path.GetExtension(path), out var type))
        {
            return false;
        }

        contentType = type;
        return true;
    }

    // PhysicalFileProvider risolve il nome restando nella cartella (ed esclude i file nascosti); si crea a ogni richiesta perche'
    // la cartella puo' comparire dopo l'avvio.
    private static (Stream Content, DateTimeOffset LastModified)? Open(string directory, string path)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return null;
            }

            using var provider = new PhysicalFileProvider(directory);
            var file = provider.GetFileInfo(path);
            return file is { Exists: true, IsDirectory: false } ? (file.CreateReadStream(), file.LastModified) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // File occupato, rimosso o illeggibile: 404. L'eccezione non si registra perche' contiene il percorso su disco.
            return null;
        }
    }
}
