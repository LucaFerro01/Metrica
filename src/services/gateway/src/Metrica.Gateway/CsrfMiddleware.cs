using Microsoft.AspNetCore.Http;

namespace Metrica.Gateway;

/// <summary>
/// Protezione CSRF (DEC-011, REQ-021): ogni richiesta con metodo non sicuro (tutto tranne GET, HEAD e OPTIONS) verso <c>/api/*</c>
/// (compresi <c>/api/bff/logout</c> e <c>/api/identity/*</c>) deve portare <c>X-Metrica-Csrf: 1</c>, altrimenti 403 ProblemDetails
/// <c>csrf-required</c>. Un'intestazione personalizzata non si imposta da un form di un altro sito e fa scattare un preflight CORS
/// che il gateway non approva (nessun CORS). E' il PRIMO middleware: il rifiuto avviene prima di limite del corpo, autenticazione,
/// endpoint e proxy, quindi senza leggere il corpo e senza alcun effetto.
/// </summary>
internal sealed class CsrfMiddleware(RequestDelegate next)
{
    public const string HeaderName = "X-Metrica-Csrf";
    public const string HeaderValue = "1";
    public const string ProblemType = "urn:metrica:problem:csrf-required";

    private static readonly PathString ApiPrefix = new("/api");

    public Task InvokeAsync(HttpContext context)
    {
        if (RequiresHeader(context.Request) && !HasHeader(context.Request))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Intestazione anti-CSRF mancante.",
                detail: $"Le richieste con metodo non sicuro richiedono l'intestazione {HeaderName}.",
                type: ProblemType)
                .ExecuteAsync(context);
        }

        return next(context);
    }

    private static bool RequiresHeader(HttpRequest request) =>
        request.Path.StartsWithSegments(ApiPrefix, StringComparison.OrdinalIgnoreCase)
        && !HttpMethods.IsGet(request.Method)
        && !HttpMethods.IsHead(request.Method)
        && !HttpMethods.IsOptions(request.Method);

    // Un solo valore, esattamente "1": niente liste ("1,1") ne' varianti.
    private static bool HasHeader(HttpRequest request) =>
        request.Headers.TryGetValue(HeaderName, out var values) && values.Count == 1 && values[0] == HeaderValue;
}
