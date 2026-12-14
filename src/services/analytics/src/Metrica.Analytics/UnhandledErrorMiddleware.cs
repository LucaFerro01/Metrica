using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Metrica.Analytics;

/// <summary>
/// Gestore globale delle eccezioni non previste (REQ-009, REQ-026): ogni eccezione che esce da un endpoint (una query che fallisce, un
/// valore non serializzabile salvato nel database, un difetto) diventa SEMPRE la stessa risposta 500 di tipo
/// <c>urn:metrica:problem:internal-error</c>, con testi fissi, senza dettagli, senza traccia dello stack e senza il messaggio
/// dell'eccezione, e nei log compare solo il TIPO dell'eccezione e quello della sua causa piu' interna.
/// </summary>
/// <remarks>
/// <para><b>Perche' un middleware e non <c>UseExceptionHandler</c>.</b> Il middleware di ASP.NET Core registra da se' l'eccezione con tutto il
/// messaggio (categoria <c>Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware</c>) PRIMA di chiamare i gestori: il messaggio di un
/// errore del database o del serializzatore puo' contenere dati (valori di una chiave duplicata, un numero non serializzabile). Qui il
/// servizio e' l'unico a decidere cosa si scrive. In Development sostituisce anche la pagina di errore dello sviluppatore, che mostrerebbe
/// lo stack: e' registrato dentro di essa, quindi la intercetta per prima.</para>
/// <para>Una richiesta interrotta dal client (<see cref="OperationCanceledException"/> con <c>RequestAborted</c>) non e' un errore: nessuna
/// risposta e nessun log. Una <see cref="BadHttpRequestException"/> di Kestrel (400, 408, 413) e' un errore del client: stato proprio, nessun log di errore. Se la risposta e' gia' iniziata non si puo' piu' cambiarla: si registra il tipo e si chiude la connessione.</para>
/// </remarks>
internal sealed class UnhandledErrorMiddleware(RequestDelegate next, ILogger<UnhandledErrorMiddleware> logger)
{
    /// <summary>Tipo fisso (URN) della risposta.</summary>
    public const string ProblemType = "urn:metrica:problem:internal-error";

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // Il client se n'e' andato: niente da rispondere ne' da registrare.
        }
        catch (BadHttpRequestException bad)
        {
            // Una richiesta malformata del client (corpo troncato, troppo grande, tempo scaduto: 400, 408, 413) non e' un errore del servizio:
            // si risponde con il suo stato, senza corpo e senza log di errore.
            if (context.Response.HasStarted)
            {
                context.Abort();
                return;
            }

            context.Response.StatusCode = bad.StatusCode;
        }
        catch (Exception exception)
        {
            // Solo i TIPI (dell'eccezione e della sua causa piu' interna, cosi' un DbUpdateException ha una causa leggibile): il messaggio
            // potrebbe contenere dati (profilo, stream, identificativi).
            logger.LogError(
                "Eccezione non gestita in una richiesta: {ExceptionType}, causa {RootCauseType}",
                exception.GetType().FullName,
                exception.GetBaseException().GetType().FullName);
            if (context.Response.HasStarted)
            {
                context.Abort();
                return;
            }

            // Nulla del corpo parziale resta: il tipo di contenuto e la lunghezza si ridefiniscono con la risposta fissa.
            context.Response.ContentType = null;
            context.Response.ContentLength = null;
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await Results.Problem(
                    type: ProblemType,
                    title: "Errore interno",
                    statusCode: StatusCodes.Status500InternalServerError,
                    detail: "Il servizio non è riuscito a completare la richiesta.")
                .ExecuteAsync(context);
        }
    }
}
