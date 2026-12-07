using System.Text.Json;

namespace Metrica.Ingestion.Strava;

/// <summary>Una voce dell'elenco delle attivita': solo cio' che serve a paginare e a filtrare per data. <c>StartDate</c> e' <c>start_date</c> (UTC), <c>null</c> se assente o illeggibile.</summary>
public sealed record StravaActivitySummary(long Id, DateTimeOffset? StartDate);

/// <summary>Perche' una chiamata all'API di Strava non ha dato una risposta utilizzabile.</summary>
public enum StravaApiError
{
    /// <summary><c>identity</c>: l'utente non ha collegato Strava.</summary>
    NotLinked,

    /// <summary><c>identity</c>: il collegamento va rifatto dall'utente.</summary>
    ReauthRequired,

    /// <summary>401 anche con un token nuovo (o il token non e' cambiato).</summary>
    Unauthorized,

    /// <summary>403: permesso mancante o risorsa non accessibile.</summary>
    Forbidden,

    /// <summary>Rete, tempo scaduto, 5xx: si riprova.</summary>
    Unavailable,

    /// <summary>Altra risposta inattesa (4xx diversi da 401/403/404/429, reindirizzamenti): non si riprova con gli stessi dati.</summary>
    Rejected,

    /// <summary>Corpo che non e' il JSON atteso.</summary>
    Malformed,

    /// <summary>Corpo oltre il tetto di dimensione.</summary>
    TooLarge,
}

/// <summary>Errore di una chiamata a Strava. Il messaggio e' fisso: mai URL, token, intestazioni o corpi.</summary>
public sealed class StravaApiException(StravaApiError error, int? statusCode = null)
    : Exception("Chiamata a Strava non riuscita: " + error + ".")
{
    public StravaApiError Error { get; } = error;

    /// <summary>Stato HTTP della risposta, se ce n'e' stata una.</summary>
    public int? StatusCode { get; } = statusCode;
}

/// <summary>
/// Client dell'API di Strava per l'utente indicato (DEC-011, DEC-013). Il token lo chiede a <c>identity</c> a ogni chiamata (non lo conserva,
/// DEC-002); 401 → un nuovo token una volta sola; ogni richiesta passa dal limitatore (<c>StravaRateLimiter</c>): in pausa o su 429 lancia
/// <c>StravaRateLimitedException</c>. Errori: <see cref="StravaApiException"/>; i 404 di dettaglio e stream sono <c>null</c>. Un guasto di <c>identity</c> (token non ottenibile) esce NON mappato come <c>IdentityClientException</c>: chi chiama gestisce entrambi i tipi.
/// </summary>
public interface IStravaApiClient
{
    /// <summary><c>GET /athlete/activities</c> con <c>before</c> (secondi Unix), <c>page</c> e <c>per_page</c>.</summary>
    Task<IReadOnlyList<StravaActivitySummary>> ListActivitiesAsync(Guid userId, DateTimeOffset before, int page, int perPage, CancellationToken cancellationToken = default);

    /// <summary><c>GET /activities/{id}?include_all_efforts=true</c>: il documento (chi chiama lo smaltisce); <c>null</c> se l'attivita' non esiste piu' (404).</summary>
    Task<JsonDocument?> GetActivityAsync(Guid userId, long activityId, CancellationToken cancellationToken = default);

    /// <summary><c>GET /activities/{id}/streams</c> (<c>key_by_type=true</c>): il documento; <c>null</c> se l'attivita' non ha stream (404).</summary>
    Task<JsonDocument?> GetStreamsAsync(Guid userId, long activityId, CancellationToken cancellationToken = default);
}
