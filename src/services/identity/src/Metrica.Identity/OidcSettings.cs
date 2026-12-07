using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Metrica.Identity;

/// <summary>
/// Impostazioni del server OIDC lette e validate una volta sola (T06): issuer da <c>Auth:Issuer</c> (DEC-006, DEC-017),
/// client del gateway e durate da <c>Identity:*</c>. Gli errori nominano la chiave, mai il valore (c'e' un segreto tra i
/// valori). Fuori da Development l'issuer e gli URI del client devono essere https.
/// </summary>
internal sealed record OidcSettings(
    Uri Issuer,
    string IssuerPath,
    string GatewayClientSecret,
    string? IngestionClientSecret,
    IReadOnlyList<Uri> RedirectUris,
    IReadOnlyList<Uri> PostLogoutRedirectUris,
    TimeSpan AccessTokenLifetime,
    TimeSpan RefreshTokenLifetime,
    TimeSpan ReuseLeeway)
{
    /// <summary>Identificativo del client riservato del gateway (DEC-002).</summary>
    public const string GatewayClientId = "metrica-gateway";

    /// <summary>Identificativo del client riservato di <c>ingestion</c> (<c>client_credentials</c>, strava-sync DEC-001).</summary>
    public const string IngestionClientId = "metrica-ingestion";

    /// <summary>Scope del canale interno: solo il client di ingestion lo ottiene e non e' mai tra gli scope degli utenti.</summary>
    public const string InternalScope = "identity-internal";

    /// <summary>Chiave di configurazione del segreto del client di ingestion.</summary>
    public const string IngestionSecretKey = "Identity:Clients:Ingestion:ClientSecret";

    /// <summary>Chiave di configurazione dell'issuer (condivisa con gli altri servizi, DEC-006).</summary>
    public const string IssuerKey = "Auth:Issuer";

    /// <summary>Lunghezza minima del segreto del client in Development (il valore <c>dev_only_gateway_secret</c> la rispetta).</summary>
    public const int MinClientSecretLength = 16;

    /// <summary>Lunghezza minima del segreto del client fuori da Development; i valori <c>dev_only_*</c> non sono ammessi.</summary>
    public const int MinProductionClientSecretLength = 32;

    public static OidcSettings Create(IdentityServiceOptions options, IConfiguration configuration, bool development)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(configuration);

        var errors = new List<string>();

        var issuer = ParseAbsolute(configuration[IssuerKey], IssuerKey, development, errors);
        if (issuer is not null && (issuer.Query.Length > 0 || issuer.Fragment.Length > 0 || issuer.UserInfo.Length > 0))
        {
            errors.Add($"'{IssuerKey}' non deve avere query, frammento o credenziali.");
        }

        // Il percorso dell'issuer finisce nel returnUrl: un percorso che inizia con "//" sarebbe un URL relativo al protocollo
        // (un altro sito), non un percorso locale.
        if (issuer is not null && issuer.AbsolutePath.StartsWith("//", StringComparison.Ordinal))
        {
            errors.Add($"'{IssuerKey}' non deve avere un percorso che inizia con '//'.");
        }

        var secret = options.Gateway.ClientSecret;
        var minSecret = development ? MinClientSecretLength : MinProductionClientSecretLength;
        if (string.IsNullOrWhiteSpace(secret) || secret.Length < minSecret)
        {
            errors.Add($"'Identity:Gateway:ClientSecret' e' obbligatorio (almeno {minSecret} caratteri).");
        }
        else if (!development && secret.StartsWith("dev_only_", StringComparison.Ordinal))
        {
            errors.Add("'Identity:Gateway:ClientSecret' non puo' essere un valore di sviluppo (dev_only_*) fuori da Development.");
        }

        // Client di ingestion: facoltativo. Senza segreto il client non esiste; se c'e' valgono le regole del gateway e deve
        // essere un valore diverso (un solo segreto compromesso non deve aprire entrambi i client).
        var ingestionSecret = options.Clients.Ingestion.ClientSecret;
        if (string.IsNullOrEmpty(ingestionSecret))
        {
            ingestionSecret = null;
        }
        else if (string.IsNullOrWhiteSpace(ingestionSecret) || ingestionSecret.Length < minSecret)
        {
            errors.Add($"'{IngestionSecretKey}', se configurato, deve avere almeno {minSecret} caratteri.");
        }
        else if (!development && ingestionSecret.StartsWith("dev_only_", StringComparison.Ordinal))
        {
            errors.Add($"'{IngestionSecretKey}' non puo' essere un valore di sviluppo (dev_only_*) fuori da Development.");
        }
        else if (string.Equals(ingestionSecret, secret, StringComparison.Ordinal))
        {
            errors.Add($"'{IngestionSecretKey}' deve essere diverso da 'Identity:Gateway:ClientSecret'.");
        }

        var redirects = ParseList(options.Gateway.RedirectUris, "Identity:Gateway:RedirectUris", development, errors);
        if (redirects.Count == 0)
        {
            errors.Add("'Identity:Gateway:RedirectUris' deve contenere almeno un URI.");
        }

        var postLogout = ParseList(options.Gateway.PostLogoutRedirectUris, "Identity:Gateway:PostLogoutRedirectUris", development, errors);

        if (errors.Count > 0)
        {
            throw new InvalidOperationException("La configurazione del server OIDC non e' valida: " + string.Join(' ', errors));
        }

        return new OidcSettings(
            issuer!,
            issuer!.AbsolutePath.TrimEnd('/'),
            secret!,
            ingestionSecret,
            redirects,
            postLogout,
            TimeSpan.FromSeconds(options.Tokens.AccessTokenSeconds),
            TimeSpan.FromDays(options.Tokens.RefreshTokenDays),
            TimeSpan.FromSeconds(options.Tokens.ReuseLeewaySeconds));
    }

    private static Uri? ParseAbsolute(string? value, string key, bool development, List<string> errors)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && !(development && uri.Scheme == Uri.UriSchemeHttp)))
        {
            errors.Add(development
                ? $"'{key}' deve essere un URI assoluto http o https."
                : $"'{key}' deve essere un URI assoluto https fuori da Development.");
            return null;
        }

        return uri;
    }

    private static List<Uri> ParseList(string[] values, string key, bool development, List<string> errors)
    {
        var uris = new List<Uri>();
        foreach (var value in values.Where(v => !string.IsNullOrWhiteSpace(v)))
        {
            var uri = ParseAbsolute(value, key, development, errors);
            if (uri is null)
            {
                continue;
            }

            if (uri.Fragment.Length > 0 || uri.UserInfo.Length > 0)
            {
                errors.Add($"'{key}' non deve contenere frammenti o credenziali.");
                continue;
            }

            uris.Add(uri);
        }

        return uris;
    }
}

/// <summary>
/// Chiavi RSA di OpenIddict (DEC-009): firma dei token e cifratura di codici e refresh token. Da
/// <c>Identity:SigningKeyPem</c> e <c>Identity:EncryptionKeyPem</c> (PEM privato, obbligatorie fuori da Development) oppure, in
/// Development, da file generati una volta nell'archivio fuori dal repository. Una chiave configurata o salvata ma non
/// valida e' un errore chiaro e non viene mai sostituita in silenzio da una nuova. Nessun messaggio riporta la chiave.
/// </summary>
internal sealed class OidcKeys
{
    /// <summary>Dimensione minima (e di generazione) delle chiavi RSA.</summary>
    public const int RsaKeySize = 2048;

    private OidcKeys(RsaSecurityKey signing, RsaSecurityKey encryption)
    {
        Signing = signing;
        Encryption = encryption;
    }

    /// <summary>Chiave di firma RS256 (con <c>kid</c>).</summary>
    public RsaSecurityKey Signing { get; }

    /// <summary>Chiave di cifratura (RSA-OAEP) di codici e refresh token.</summary>
    public RsaSecurityKey Encryption { get; }

    public static OidcKeys Create(IdentityServiceOptions options, DevelopmentKeyStore? developmentStore)
    {
        ArgumentNullException.ThrowIfNull(options);

        var signing = Load(options.SigningKeyPem, nameof(IdentityServiceOptions.SigningKeyPem), DevelopmentKeyStore.SigningKeyFileName, developmentStore);
        var encryption = Load(options.EncryptionKeyPem, nameof(IdentityServiceOptions.EncryptionKeyPem), DevelopmentKeyStore.EncryptionKeyFileName, developmentStore);

        // La stessa chiave per firmare e per cifrare annullerebbe la separazione dei ruoli (DEC-009).
        if (signing.KeyId == encryption.KeyId)
        {
            throw new InvalidOperationException(
                "'Identity:SigningKeyPem' e 'Identity:EncryptionKeyPem' non possono essere la stessa chiave: servono due chiavi distinte.");
        }

        return new OidcKeys(signing, encryption);
    }

    /// <summary>Un nuovo PEM PKCS#8 di una chiave RSA da 2048 bit (per l'archivio di sviluppo e per i test).</summary>
    public static string GeneratePem()
    {
        using var rsa = RSA.Create(RsaKeySize);
        return rsa.ExportPkcs8PrivateKeyPem();
    }

    private static RsaSecurityKey Load(string? pem, string option, string fileName, DevelopmentKeyStore? store)
    {
        var key = $"{IdentityServiceOptions.SectionName}:{option}";
        if (!string.IsNullOrWhiteSpace(pem))
        {
            return FromPem(pem, $"'{key}' non contiene una chiave RSA privata PEM valida (almeno {RsaKeySize} bit).");
        }

        if (store is null)
        {
            throw new InvalidOperationException(
                $"'{key}' e' obbligatoria fuori da Development: serve una chiave RSA privata in formato PEM "
                + "(variabile d'ambiente o segreto, mai un file del repository).");
        }

        var bytes = store.GetOrCreate(fileName, () => Encoding.UTF8.GetBytes(GeneratePem()));
        return FromPem(
            Encoding.UTF8.GetString(bytes),
            $"Il file '{fileName}' dell'archivio delle chiavi di sviluppo non contiene una chiave RSA valida: "
            + "cancellarlo per rigenerarlo (i token emessi con quella chiave non saranno piu' validi).");
    }

    private static RsaSecurityKey FromPem(string pem, string error)
    {
        var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(pem);
            if (rsa.KeySize < RsaKeySize)
            {
                throw new CryptographicException();
            }

            // Una chiave solo pubblica si importa senza errori ma non puo' firmare ne' decifrare.
            rsa.ExportParameters(includePrivateParameters: true);
        }
        catch (Exception exception) when (exception is ArgumentException or CryptographicException)
        {
            rsa.Dispose();
            throw new InvalidOperationException(error);
        }

        // Identificativo stabile: dipende solo dalla parte pubblica (JWKS e intestazione dei token lo condividono).
        var keyId = Base64UrlEncoder.Encode(SHA256.HashData(rsa.ExportSubjectPublicKeyInfo()));
        return new RsaSecurityKey(rsa) { KeyId = keyId };
    }
}
