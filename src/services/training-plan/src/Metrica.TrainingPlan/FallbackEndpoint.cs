using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Template;
using Microsoft.AspNetCore.Mvc;

namespace Metrica.TrainingPlan;

/// <summary>
/// Il fallback autenticato del servizio. Senza token valido per l'audience <c>metrica-training-plan</c> ogni percorso e' 401 (e non rivela quali esistano); con un token
/// valido e' 404, anche per un metodo HTTP sbagliato su un percorso esistente (non 405).
/// </summary>
/// <remarks>
/// <para><b>Tipo di contenuto non supportato.</b> Gli endpoint con un corpo JSON dichiarano <c>Accepts</c> (serve al documento OpenAPI): il router, davanti a un corpo
/// <c>text/plain</c>, scarta quegli endpoint e sceglierebbe questo fallback, cioe' un 404 senza spiegazione. Qui si riconosce il caso (una richiesta con corpo, non JSON, su un
/// percorso e un metodo che hanno un endpoint con corpo) e si risponde 415 tramite <see cref="BadHttpRequestException"/>, che il gestore globale
/// (<see cref="UnhandledErrorMiddleware"/>) trasforma in <c>urn:metrica:problem:unsupported-media-type</c>. Ogni altro caso resta il 404 di sempre.</para>
/// </remarks>
internal static class FallbackEndpoint
{
    private static readonly object Gate = new();
    private static List<(string[] Methods, TemplateMatcher Matcher)>? _bodyEndpoints;

    public static IEndpointConventionBuilder MapTrainingPlanFallback(this IEndpointRouteBuilder routes) =>
        routes.MapFallback(Handle).RequireAuthorization().ExcludeFromDescription();

    private static IResult Handle(HttpContext context, [FromServices] EndpointDataSource source)
    {
        var request = context.Request;
        var hasBody = request.ContentLength is > 0 || request.Headers.ContainsKey("Transfer-Encoding");
        if (hasBody && !request.HasJsonContentType() && TargetsABodyEndpoint(source, request))
        {
            throw new BadHttpRequestException("Tipo di contenuto non supportato.", StatusCodes.Status415UnsupportedMediaType);
        }

        return Results.NotFound();
    }

    /// <summary>Vero se esiste un endpoint con corpo JSON (<c>Accepts</c>) per il metodo e la forma del percorso (i vincoli dei parametri non contano: basta la forma).</summary>
    private static bool TargetsABodyEndpoint(EndpointDataSource source, HttpRequest request)
    {
        var endpoints = _bodyEndpoints;
        if (endpoints is null)
        {
            lock (Gate)
            {
                endpoints = _bodyEndpoints ??= [.. source.Endpoints
                    .OfType<RouteEndpoint>()
                    .Where(e => e.RoutePattern.RawText is not null && e.Metadata.GetMetadata<IAcceptsMetadata>() is not null)
                    .Select(e => (
                        Methods: e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.ToArray() ?? [],
                        Matcher: new TemplateMatcher(TemplateParser.Parse(e.RoutePattern.RawText!), new RouteValueDictionary())))];
            }
        }

        var values = new RouteValueDictionary();
        return endpoints.Any(e => e.Methods.Contains(request.Method, StringComparer.OrdinalIgnoreCase) && e.Matcher.TryMatch(request.Path, values));
    }
}
