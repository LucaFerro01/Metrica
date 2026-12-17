using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Metrica.TrainingPlan;

/// <summary>
/// Gestore globale delle eccezioni non previste: ogni eccezione che esce da un endpoint diventa SEMPRE la stessa risposta 500 di tipo
/// <c>urn:metrica:problem:internal-error</c>, con testi fissi, senza dettagli, senza traccia dello stack e senza il messaggio
/// dell'eccezione, e nei log compare solo il TIPO dell'eccezione e quello della sua causa piu' interna.
/// </summary>
/// <remarks>
/// <para><b>Perche' un middleware e non <c>UseExceptionHandler</c>.</b> Il middleware di ASP.NET Core registra da se' l'eccezione con tutto il
/// messaggio PRIMA di chiamare i gestori: il messaggio di un errore del database o del serializzatore puo' contenere dati del piano. Qui il
/// servizio e' l'unico a decidere cosa si scrive. In Development sostituisce anche la pagina di errore dello sviluppatore, che mostrerebbe
/// lo stack: e' registrato dentro di essa, quindi la intercetta per prima.</para>
/// <para>Una richiesta interrotta dal client (<see cref="OperationCanceledException"/> con <c>RequestAborted</c>) non e' un errore: nessuna
/// risposta e nessun log. Una <see cref="BadHttpRequestException"/> (400, 408, 413, 415) e' un errore del client: problema stabile con lo stato proprio (<see cref="GlobalProblems"/>), nessun log di errore. Se la risposta e' gia' iniziata non si puo' piu' cambiarla: si registra il tipo e si chiude la connessione.</para>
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
            // Una richiesta malformata del client (corpo troncato o troppo grande, tempo scaduto, tipo di contenuto non supportato: 400, 408, 413, 415)
            // non e' un errore del servizio: problema stabile con lo stato proprio, nessun log di errore, nessun testo dell'eccezione.
            if (context.Response.HasStarted)
            {
                context.Abort();
                return;
            }

            ResetResponse(context);
            await GlobalProblems.ClientError(context, bad.StatusCode).ExecuteAsync(context);
        }
        catch (Exception exception)
        {
            // Solo i TIPI (dell'eccezione e della sua causa piu' interna): il messaggio potrebbe contenere dati (piano, identificativi).
            logger.LogError(
                "Eccezione non gestita in una richiesta: {ExceptionType}, causa {RootCauseType}",
                exception.GetType().FullName,
                exception.GetBaseException().GetType().FullName);
            if (context.Response.HasStarted)
            {
                context.Abort();
                return;
            }

            // Nulla del corpo parziale resta: il tipo di contenuto, la lunghezza e le intestazioni di un download si ridefiniscono con la risposta fissa.
            ResetResponse(context);
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await GlobalProblems.InternalError(context).ExecuteAsync(context);
        }
    }

    /// <summary>Toglie dalla risposta (non ancora iniziata) tutto cio' che un endpoint puo' aver gia' impostato per un esito di successo.</summary>
    private static void ResetResponse(HttpContext context)
    {
        var headers = context.Response.Headers;
        context.Response.ContentType = null;
        context.Response.ContentLength = null;
        headers.Remove(Microsoft.Net.Http.Headers.HeaderNames.ContentDisposition);
        headers.Remove(Microsoft.Net.Http.Headers.HeaderNames.ETag);
        headers.Remove("X-Metrica-Export-Warnings");
    }
}
