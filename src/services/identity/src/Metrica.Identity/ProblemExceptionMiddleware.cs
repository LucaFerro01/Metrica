using Microsoft.AspNetCore.Http;
using Npgsql;

namespace Metrica.Identity;

/// <summary>
/// Trasforma gli errori in <c>ProblemDetails</c> senza mai riportare l'input:
/// <list type="bullet">
/// <item><see cref="BadHttpRequestException"/> (corpo non JSON, corpo troppo grande) e il 415 e il 413 del binding (tipo di
/// contenuto che non e' JSON, corpo oltre il tetto) diventano <c>400 malformed-request</c>;</item>
/// <item>qualunque altra eccezione diventa <c>500 internal-error</c> e nel log finiscono SOLO i tipi dell'eccezione (e il
/// codice SQLSTATE di PostgreSQL): il messaggio e lo stack possono contenere valori (ad esempio il <c>Detail</c> di una
/// violazione di indice, se la stringa di connessione abilitasse <c>Include Error Detail</c>, riporta l'email) e la pagina di errore di sviluppo mostrerebbe le intestazioni, cookie compresi.</item>
/// </list>
/// Vale per /account/*, /external/* e /internal/*: le risposte di /connect/*, /.well-known/* e i redirect di OpenIddict non si alterano (le richieste HTTP
/// errate fuori da /account/* restano a Kestrel; un guasto vero resta un 500).
/// Sta dentro la pagina di errore di sviluppo e prima di tutto cio' che scrive la risposta.
/// </summary>
internal sealed class ProblemExceptionMiddleware(RequestDelegate next, ILogger<ProblemExceptionMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);

            // Il binding del corpo risponde senza corpo 415 a un tipo di contenuto che non e' JSON e 413 a un corpo oltre il
            // tetto: per i client sono richieste malformate come le altre (un solo codice, come da tabella degli stati).
            // Solo per /account/*: le risposte di /connect/*, /.well-known/* e i redirect di OpenIddict seguono i loro
            // formati (RFC 6749 e OIDC) e non si toccano.
            if (IsAccountRequest(context)
                && context.Response is
                {
                    HasStarted: false,
                    StatusCode: StatusCodes.Status415UnsupportedMediaType or StatusCodes.Status413PayloadTooLarge,
                })
            {
                await AccountProblems.Malformed().ExecuteAsync(context);
            }
        }
        catch (BadHttpRequestException) when (!context.Response.HasStarted && IsAccountRequest(context))
        {
            await AccountProblems.Malformed().ExecuteAsync(context);
        }
        // Una richiesta HTTP errata fuori da /account/* (per esempio un corpo oltre il tetto letto da OpenIddict) non e' un guasto:
        // si lascia a Kestrel, che risponde con il suo stato 4xx senza diventare un 500.
        catch (Exception exception) when ((exception is not BadHttpRequestException || IsAccountRequest(context))
                                          && (exception is not OperationCanceledException || !context.RequestAborted.IsCancellationRequested))
        {
            logger.LogError("Errore inatteso ({ExceptionTypes}).", Describe(exception));

            if (context.Response.HasStarted)
            {
                context.Abort();
                return;
            }

            // Nessun cookie su una risposta di errore (ad esempio una sessione aperta prima del guasto).
            context.Response.Headers.Remove("Set-Cookie");
            await AccountProblems.Internal().ExecuteAsync(context);
        }
    }

    // /account/*, /external/* (T07) e /internal/* (strava-sync T03: canale verso ingestion): API JSON e ritorno da Strava; senza, un guasto nel ritorno mostrerebbe la pagina di errore di
    // sviluppo (che riporta intestazioni e cookie) o lascerebbe il framework a registrare il messaggio dell'eccezione.
    private static bool IsAccountRequest(HttpContext context) =>
        context.Request.Path.StartsWithSegments("/account", StringComparison.OrdinalIgnoreCase)
        || context.Request.Path.StartsWithSegments("/external", StringComparison.OrdinalIgnoreCase)
        || context.Request.Path.StartsWithSegments("/internal", StringComparison.OrdinalIgnoreCase);

    private static string Describe(Exception exception)
    {
        var parts = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            parts.Add(current is PostgresException postgres
                ? $"{current.GetType().Name}:{postgres.SqlState}"
                : current.GetType().Name);
        }

        return string.Join(" <- ", parts);
    }
}
