namespace Metrica.Ingestion.Strava;

/// <summary>
/// Esito di <see cref="IIdentityTokenClient.GetStravaTokenAsync"/>: un tipo chiuso, cosi' chi lo usa gestisce ogni caso. Nessun caso porta
/// testo di <c>identity</c> o indirizzi.
/// </summary>
public abstract record IdentityTokenResult
{
    private IdentityTokenResult()
    {
    }

    /// <summary>Token valido. E' IN CHIARO: mai in un log, un evento o un errore (nemmeno da <c>ToString</c>).</summary>
    public sealed record Success(string AccessToken, long AthleteId, string Scope, DateTimeOffset ExpiresAt) : IdentityTokenResult
    {
        public override string ToString() => nameof(Success);
    }

    /// <summary>L'utente non ha un collegamento Strava (404).</summary>
    public sealed record NotLinked : IdentityTokenResult;

    /// <summary>Il collegamento va rifatto dall'utente (409).</summary>
    public sealed record ReauthRequired : IdentityTokenResult;
}

/// <summary>Perche' una chiamata a <c>identity</c> non ha dato una risposta utilizzabile.</summary>
public enum IdentityFailure
{
    /// <summary>Rete, tempo scaduto, 429, 5xx, risposta troppo grande o non nel formato atteso: si riprova.</summary>
    Unavailable,

    /// <summary><c>identity</c> rifiuta il client di servizio (token non concesso, o rifiutato anche dopo averne chiesto uno nuovo).</summary>
    Unauthorized,

    /// <summary>Richiesta rifiutata come non valida o reindirizzata: non si riprova con gli stessi dati.</summary>
    Rejected,

    /// <summary><c>Identity:InternalAddress</c> o <c>Identity:ClientSecret</c> mancano.</summary>
    NotConfigured,
}

/// <summary>Errore di una chiamata a <c>identity</c>. Il messaggio e' fisso: mai indirizzi, token, corpi o identificativi.</summary>
public sealed class IdentityClientException(IdentityFailure failure)
    : Exception("Chiamata a identity non riuscita: " + failure + ".")
{
    public IdentityFailure Failure { get; } = failure;
}

/// <summary>
/// Client degli endpoint interni di <c>identity</c> (<c>/internal/strava/*</c>, DEC-001, DEC-002, DEC-004, DEC-019): chiede e mette in cache il
/// token di servizio (<c>client_credentials</c>) e lo presenta; se <c>identity</c> lo rifiuta ne chiede uno nuovo UNA volta.
/// </summary>
public interface IIdentityTokenClient
{
    /// <summary><c>POST /internal/strava/tokens</c>: l'access token Strava dell'utente (rinnovato da <c>identity</c> se serve).</summary>
    /// <exception cref="IdentityClientException">Qualunque risposta diversa da 200, 404 (non collegato) e 409 (da ricollegare).</exception>
    Task<IdentityTokenResult> GetStravaTokenAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary><c>GET /internal/strava/athletes/{id}</c>: l'utente collegato all'atleta, <c>null</c> se nessuno (404).</summary>
    Task<Guid?> FindUserByAthleteAsync(long athleteId, CancellationToken cancellationToken = default);

    /// <summary><c>POST /internal/strava/deauthorized</c>: <c>true</c> se <c>identity</c> ha segnato la connessione (204), <c>false</c> se l'atleta non e' collegato (404).</summary>
    Task<bool> MarkDeauthorizedAsync(long athleteId, CancellationToken cancellationToken = default);
}
