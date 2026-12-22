namespace Metrica.TrainingPlan;

/// <summary>Codici stabili del motivo per cui <c>analytics</c> non ha fornito un dato. Solo codici: mai testo libero, valori o identificativi.</summary>
internal static class AnalyticsReasons
{
    /// <summary>La richiesta in corso non porta un <c>Authorization</c> (o non c'e' una richiesta): non si chiama analytics.</summary>
    public const string NoToken = "no-token";

    /// <summary>Nessuna risposta entro il tempo massimo.</summary>
    public const string Timeout = "timeout";

    /// <summary>401 o 403: il token non e' accettato.</summary>
    public const string Unauthorized = "unauthorized";

    /// <summary>5xx.</summary>
    public const string ServerError = "server-error";

    /// <summary>400: la richiesta non e' valida per analytics, un difetto di questo servizio (si registra solo il codice del problema).</summary>
    public const string BadRequest = "bad-request";

    /// <summary>404.</summary>
    public const string NotFound = "not-found";

    /// <summary>Connessione non riuscita.</summary>
    public const string Network = "network";

    /// <summary>Risposta non interpretabile (JSON non valido, forma inattesa, reindirizzamento).</summary>
    public const string InvalidResponse = "invalid-response";
}

/// <summary>
/// Esito di una lettura da <c>analytics</c>: il valore (<see cref="Available"/>) oppure un motivo stabile (<see cref="Unavailable"/>).
/// I chiamanti degradano (carico non calcolabile, aderenza di solo volume) senza errore 5xx.
/// </summary>
internal sealed class AnalyticsResult<T>
{
    private readonly T? _value;

    private AnalyticsResult(T? value, string? reason)
    {
        _value = value;
        Reason = reason;
    }

    /// <summary><c>true</c> se <see cref="Value"/> e' valido.</summary>
    public bool IsAvailable => Reason is null;

    /// <summary>Il dato; solo se <see cref="IsAvailable"/>.</summary>
    public T? Value => _value;

    /// <summary>Il codice del motivo (<see cref="AnalyticsReasons"/>); <c>null</c> se il dato e' disponibile.</summary>
    public string? Reason { get; }

    /// <summary>Dato disponibile.</summary>
    public static AnalyticsResult<T> Available(T value) => new(value, null);

    /// <summary>Dato non disponibile, con il codice del motivo.</summary>
    public static AnalyticsResult<T> Unavailable(string reason) => new(default, reason);
}
