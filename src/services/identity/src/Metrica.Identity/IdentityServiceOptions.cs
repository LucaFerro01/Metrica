using System.Net;
using Microsoft.Extensions.Configuration;

namespace Metrica.Identity;

/// <summary>
/// Classe unica delle opzioni del servizio (sezione <c>Identity</c>, DEC-019), con i sotto-oggetti per le soglie di DEC-010.
/// Le chiavi sconosciute (un refuso) sono rifiutate. Si usano
/// tutte le sezioni (T04-T06); gli intervalli numerici sono validati all'avvio.
/// </summary>
public sealed class IdentityServiceOptions
{
    public const string SectionName = "Identity";

    /// <summary>Proxy di cui ci si fida per <c>X-Forwarded-*</c> quando <see cref="TrustedProxies"/> non e' configurato: solo loopback.</summary>
    public static readonly IReadOnlyList<IPAddress> DefaultTrustedProxies = [IPAddress.Loopback, IPAddress.IPv6Loopback];

    /// <summary>Chiavi di cifratura dei token di terzi (DEC-004).</summary>
    public TokenEncryptionOptions TokenEncryption { get; set; } = new();

    /// <summary>
    /// Indirizzi IP (non reti) dei proxy fidati per <c>X-Forwarded-For</c> e <c>X-Forwarded-Proto</c> (DEC-015). Assente o
    /// vuoto: <c>127.0.0.1</c> e <c>::1</c>. Un array, non una lista, perche' l'associazione di una lista aggiungerebbe i valori
    /// letti a quelli predefiniti invece di sostituirli.
    /// </summary>
    public string[]? TrustedProxies { get; set; }

    /// <summary>Chiave PEM privata RSA (almeno 2048 bit) di firma dei token (T06): obbligatoria fuori da Development, in Development ripiega sull'archivio di sviluppo.</summary>
    public string? SigningKeyPem { get; set; }

    /// <summary>Chiave PEM privata RSA di cifratura di codici e refresh token (T06): come <see cref="SigningKeyPem"/>.</summary>
    public string? EncryptionKeyPem { get; set; }

    /// <summary>Client riservato del gateway (T06).</summary>
    public GatewayClientOptions Gateway { get; set; } = new();

    /// <summary>Client di servizio (strava-sync T03): oggi solo <c>metrica-ingestion</c>, facoltativo.</summary>
    public ClientsOptions Clients { get; set; } = new();

    /// <summary>Durate dei token e tolleranza di riuso (T06).</summary>
    public TokenLifetimeOptions Tokens { get; set; } = new();

    /// <summary>Limitazione delle richieste per indirizzo (T05).</summary>
    public RateLimitOptions RateLimit { get; set; } = new();

    /// <summary>Blocco dopo tentativi falliti (T05).</summary>
    public LockoutOptions Lockout { get; set; } = new();

    /// <summary>Associa la sezione <c>Identity</c> a <paramref name="options"/>, rifiutando le chiavi sconosciute.</summary>
    public static void Bind(IConfiguration configuration, IdentityServiceOptions options)
    {
        try
        {
            configuration.GetSection(SectionName).Bind(options, binder => binder.ErrorOnUnknownConfiguration = true);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"La configurazione '{SectionName}' non e' valida: {ex.Message}", ex);
        }
    }

    /// <summary>Proxy fidati effettivi: quelli configurati oppure il loopback.</summary>
    public IReadOnlyList<IPAddress> ResolveTrustedProxies()
    {
        if (TrustedProxies is not { Length: > 0 })
        {
            return DefaultTrustedProxies;
        }

        var addresses = new List<IPAddress>(TrustedProxies.Length);
        foreach (var entry in TrustedProxies)
        {
            // Solo indirizzi: "10.0.0.0/8" non e' un IPAddress valido e non allarga mai la fiducia a una rete.
            if (!IPAddress.TryParse(entry, out var address))
            {
                throw new InvalidOperationException(
                    $"'{SectionName}:{nameof(TrustedProxies)}' deve contenere solo indirizzi IP (per esempio 127.0.0.1).");
            }

            addresses.Add(address);
        }

        return addresses;
    }

    /// <summary>
    /// Errori di validazione (vuoto se valide): proxy fidati e intervalli numerici di <c>Tokens</c>, <c>RateLimit</c> e
    /// <c>Lockout</c>. I messaggi nominano la chiave, mai il valore. La cifratura si valida creando il mazzo di chiavi.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        try
        {
            ResolveTrustedProxies();
        }
        catch (InvalidOperationException ex)
        {
            errors.Add(ex.Message);
        }

        CheckRange(errors, $"{nameof(Tokens)}:{nameof(Tokens.AccessTokenSeconds)}", Tokens.AccessTokenSeconds, 1, TokenLifetimeOptions.MaxAccessTokenSeconds);
        CheckRange(errors, $"{nameof(Tokens)}:{nameof(Tokens.RefreshTokenDays)}", Tokens.RefreshTokenDays, 1, TokenLifetimeOptions.MaxRefreshTokenDays);
        CheckRange(errors, $"{nameof(Tokens)}:{nameof(Tokens.ReuseLeewaySeconds)}", Tokens.ReuseLeewaySeconds, 0, TokenLifetimeOptions.MaxReuseLeewaySeconds);
        CheckRange(errors, $"{nameof(RateLimit)}:{nameof(RateLimit.PermitPerMinute)}", RateLimit.PermitPerMinute, 1, RateLimitOptions.MaxPermitPerMinute);
        CheckRange(errors, $"{nameof(RateLimit)}:{nameof(RateLimit.TokenPermitPerMinute)}", RateLimit.TokenPermitPerMinute, 1, RateLimitOptions.MaxPermitPerMinute);
        CheckRange(errors, $"{nameof(RateLimit)}:{nameof(RateLimit.InternalPermitPerMinute)}", RateLimit.InternalPermitPerMinute, 1, RateLimitOptions.MaxPermitPerMinute);
        CheckRange(errors, $"{nameof(Lockout)}:{nameof(Lockout.MaxFailedAttempts)}", Lockout.MaxFailedAttempts, 1, LockoutOptions.MaxFailedAttemptsCeiling);
        CheckRange(errors, $"{nameof(Lockout)}:{nameof(Lockout.Minutes)}", Lockout.Minutes, 1, LockoutOptions.MinutesCeiling);

        return errors;
    }

    private static void CheckRange(List<string> errors, string key, int value, int min, int max)
    {
        if (value < min || value > max)
        {
            errors.Add($"'{SectionName}:{key}' deve essere un intero tra {min} e {max}.");
        }
    }
}

/// <summary><c>Identity:TokenEncryption</c>: chiavi AES-256 in base64 per identificativo e quella in uso (DEC-004).</summary>
public sealed class TokenEncryptionOptions
{
    /// <summary>Identificativo della chiave con cui si cifra; deve essere tra le chiavi di <see cref="Keys"/>.</summary>
    public string? CurrentKeyId { get; set; }

    /// <summary>Chiavi per identificativo (<c>Keys:&lt;keyId&gt;</c>): 32 byte in base64. Le vecchie restano per decifrare.</summary>
    public Dictionary<string, string> Keys { get; set; } = new(StringComparer.Ordinal);
}

/// <summary><c>Identity:Gateway</c>: segreto e URI del client OIDC del gateway (T06).</summary>
public sealed class GatewayClientOptions
{
    public string? ClientSecret { get; set; }

    public string[] RedirectUris { get; set; } = [];

    public string[] PostLogoutRedirectUris { get; set; } = [];
}

/// <summary><c>Identity:Clients</c>: client riservati di servizio (strava-sync T03).</summary>
public sealed class ClientsOptions
{
    /// <summary>Client <c>metrica-ingestion</c> (<c>client_credentials</c>): esiste solo se ha un segreto configurato.</summary>
    public ServiceClientOptions Ingestion { get; set; } = new();
}

/// <summary>Segreto di un client di servizio (<c>Identity:Clients:&lt;nome&gt;:ClientSecret</c>); assente = il client non esiste.</summary>
public sealed class ServiceClientOptions
{
    public string? ClientSecret { get; set; }
}

/// <summary><c>Identity:Tokens</c>: durate e tolleranza di riuso (DEC-010, T06).</summary>
public sealed class TokenLifetimeOptions
{
    public const int DefaultAccessTokenSeconds = 600;
    public const int DefaultRefreshTokenDays = 14;
    public const int DefaultReuseLeewaySeconds = 30;

    /// <summary>Massimo di 15 minuti per l'access token (REQ-014).</summary>
    public const int MaxAccessTokenSeconds = 900;
    public const int MaxRefreshTokenDays = 90;
    public const int MaxReuseLeewaySeconds = 300;

    /// <summary>Durata dell'access token in secondi (minimo 1).</summary>
    public int AccessTokenSeconds { get; set; } = DefaultAccessTokenSeconds;

    public int RefreshTokenDays { get; set; } = DefaultRefreshTokenDays;

    public int ReuseLeewaySeconds { get; set; } = DefaultReuseLeewaySeconds;
}

/// <summary><c>Identity:RateLimit</c>: richieste al minuto per indirizzo e per endpoint (DEC-015, T05) e per i canali di servizio (strava-sync T03).</summary>
public sealed class RateLimitOptions
{
    public const int DefaultPermitPerMinute = 10;
    public const int MaxPermitPerMinute = 10_000;

    /// <summary>Richieste di <c>client_credentials</c> a <c>/connect/token</c> al minuto per client e indirizzo (strava-sync T03).</summary>
    public const int DefaultTokenPermitPerMinute = 30;

    /// <summary>Chiamate agli endpoint interni <c>/internal/*</c> al minuto per chiamante autenticato (strava-sync T03).</summary>
    public const int DefaultInternalPermitPerMinute = 600;

    public int PermitPerMinute { get; set; } = DefaultPermitPerMinute;

    public int TokenPermitPerMinute { get; set; } = DefaultTokenPermitPerMinute;

    public int InternalPermitPerMinute { get; set; } = DefaultInternalPermitPerMinute;
}

/// <summary><c>Identity:Lockout</c>: blocco dell'account dopo tentativi falliti (DEC-010, T05).</summary>
public sealed class LockoutOptions
{
    public const int DefaultMaxFailedAttempts = 5;
    public const int DefaultMinutes = 15;
    public const int MaxFailedAttemptsCeiling = 100;
    public const int MinutesCeiling = 1440;

    public int MaxFailedAttempts { get; set; } = DefaultMaxFailedAttempts;

    public int Minutes { get; set; } = DefaultMinutes;
}
