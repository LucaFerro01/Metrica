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
}
