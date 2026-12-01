namespace Metrica.Identity;

/// <summary>
/// Collegamento di un utente a Strava (tabella <c>strava_connections</c>, DEC-013). I token sono cifrati con
/// <see cref="TokenProtector"/> (AES-256-GCM) e <see cref="KeyId"/> dice con quale chiave: in chiaro non si salvano mai.
/// </summary>
public sealed class StravaConnection
{
    /// <summary>Utente proprietario: chiave primaria e chiave estera verso <c>users</c> (eliminazione a cascata).</summary>
    public Guid UserId { get; set; }

    /// <summary>Identificativo dell'atleta su Strava; univoco: un atleta non puo' essere collegato a due utenti.</summary>
    public long AthleteId { get; set; }

    /// <summary>Access token di Strava cifrato (<c>nonce || tag || testo cifrato</c>).</summary>
    public byte[] AccessTokenEnc { get; set; } = [];

    /// <summary>Refresh token di Strava cifrato (stesso formato).</summary>
    public byte[] RefreshTokenEnc { get; set; } = [];

    /// <summary>Identificativo della chiave di cifratura usata (<c>Identity:TokenEncryption:Keys:&lt;keyId&gt;</c>).</summary>
    public string KeyId { get; set; } = string.Empty;

    /// <summary>Scadenza dell'access token di Strava.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>Scope concessi (<c>read,activity:read_all</c>).</summary>
    public string Scope { get; set; } = string.Empty;

    public DateTimeOffset LinkedAt { get; set; }

    /// <summary>
    /// Stato del collegamento (<see cref="StravaConnectionStatus"/>): <c>active</c>, oppure <c>reauth_required</c> quando Strava ha
    /// rifiutato in modo definitivo il rinnovo dei token (DEC-007): non si tenta altro finche' l'utente non ricollega.
    /// </summary>
    public string Status { get; set; } = StravaConnectionStatus.Active;
}

/// <summary>Valori di <see cref="StravaConnection.Status"/> (colonna <c>status</c>, testo).</summary>
public static class StravaConnectionStatus
{
    /// <summary>Collegamento funzionante.</summary>
    public const string Active = "active";

    /// <summary>I token non sono piu' rinnovabili: l'utente deve ricollegare Strava.</summary>
    public const string ReauthRequired = "reauth_required";

    /// <summary>Valore di <c>stravaStatus</c> in <c>GET /account/me</c> quando non c'e' alcun collegamento (non e' mai salvato).</summary>
    public const string None = "none";
}
