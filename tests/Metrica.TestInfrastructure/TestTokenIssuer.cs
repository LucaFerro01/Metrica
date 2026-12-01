using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Metrica.TestInfrastructure;

/// <summary>Difetti che <see cref="TestTokenIssuer.Create"/> sa introdurre in un token altrimenti valido.</summary>
public enum TokenDefect
{
    /// <summary>Token valido.</summary>
    None,

    /// <summary>Scaduto da 5 minuti (oltre ogni tolleranza di orologio).</summary>
    Expired,

    /// <summary><c>nbf</c> tra 10 minuti.</summary>
    NotYetValid,

    /// <summary>Nessun claim <c>exp</c>.</summary>
    MissingExpiration,

    /// <summary>Issuer diverso da quello atteso.</summary>
    WrongIssuer,

    /// <summary>Audience diversa da quella richiesta al token.</summary>
    WrongAudience,

    /// <summary>Firmato con un'altra chiave RSA (altro <c>kid</c>).</summary>
    SignedByOtherKey,

    /// <summary>Firmato con un'altra chiave RSA ma con il <c>kid</c> della chiave vera.</summary>
    ForgedKeyId,

    /// <summary>Firma valida con la chiave vera ma algoritmo RS512 invece di RS256.</summary>
    WrongAlgorithm,

    /// <summary><c>alg: none</c>, senza firma.</summary>
    AlgNone,

    /// <summary>HS256 con segreto ricavato dalla chiave pubblica (confusione di algoritmo).</summary>
    HmacWithPublicKey,

    /// <summary>Intestazione e firma validi, payload sostituito con quello di un altro utente.</summary>
    TamperedPayload,

    /// <summary><c>sub</c> che non e' un UUID.</summary>
    NonUuidSubject,

    /// <summary><c>sub</c> con due valori (due claim <c>sub</c> dopo la lettura).</summary>
    DuplicateSubject,

    /// <summary>Nessun claim <c>sub</c>.</summary>
    MissingSubject,

    /// <summary><c>sub</c> uguale all'UUID vuoto.</summary>
    EmptyGuidSubject,

    /// <summary>Intestazione <c>typ</c> uguale a <c>JWT</c> invece di <c>at+jwt</c> (non e' un access token, RFC 9068).</summary>
    WrongType,

    /// <summary>Nessuna intestazione <c>typ</c> (firma valida: il token e' firmato di nuovo con la chiave vera).</summary>
    MissingType,
}

/// <summary>
/// Emette token di accesso di prova firmati RS256 con una chiave RSA effimera (oppure fornita come PEM dal test, per
/// usare la stessa chiave in un altro componente) e ne espone le chiavi pubbliche come JWKS. I token validi portano
/// <c>typ: at+jwt</c> come gli access token di OpenIddict (RFC 9068). Codice di test: non e'
/// codice di produzione e non contiene alcuna chiave reale.
/// </summary>
public sealed class TestTokenIssuer : IDisposable
{
    public const string DefaultIssuer = "http://localhost:5173/api/identity";

    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(10);

    private readonly RSA _rsa;
    // Senza questo il gestore aggiunge exp/nbf/iat di default ai token che ne sono privi (per i difetti voluti).
    private readonly JsonWebTokenHandler _handler = new() { SetDefaultTimesOnTokenCreation = false };

    /// <param name="privateKeyPem">Chiave privata RSA in PEM (PKCS#8 o PKCS#1); se assente ne genera una nuova da 2048 bit.</param>
    /// <param name="issuer">Valore del claim <c>iss</c> dei token validi.</param>
    public TestTokenIssuer(string? privateKeyPem = null, string issuer = DefaultIssuer)
    {
        Issuer = issuer;
        _rsa = RSA.Create(2048);
        if (privateKeyPem is not null)
        {
            _rsa.ImportFromPem(privateKeyPem);
        }

        KeyId = ComputeKeyId(_rsa);
    }

    public string Issuer { get; }

    /// <summary>Identificativo della chiave (<c>kid</c>), derivato dalla chiave pubblica: stessa chiave, stesso <c>kid</c>.</summary>
    public string KeyId { get; }

    /// <summary>Chiave privata in PEM (PKCS#8), per passarla a un altro componente (per esempio <c>identity</c>).</summary>
    public string PrivateKeyPem => _rsa.ExportPkcs8PrivateKeyPem();

    /// <summary>Documento JWKS con la sola chiave pubblica di questo emittente.</summary>
    public string JwksJson => JwksJsonFor(this);

    /// <summary>Documento JWKS con le chiavi pubbliche di tutti gli emittenti indicati (per simulare la rotazione).</summary>
    public static string JwksJsonFor(params TestTokenIssuer[] issuers) =>
        JsonSerializer.Serialize(new
        {
            keys = issuers.Select(issuer =>
            {
                var parameters = issuer._rsa.ExportParameters(false);
                return new
                {
                    kty = "RSA",
                    use = "sig",
                    alg = "RS256",
                    kid = issuer.KeyId,
                    n = Base64UrlEncoder.Encode(parameters.Modulus),
                    e = Base64UrlEncoder.Encode(parameters.Exponent),
                };
            }).ToArray(),
        });

    /// <summary>
    /// Crea un access token per <paramref name="userId"/> destinato a <paramref name="audience"/>. Senza
    /// <paramref name="defect"/> e' valido per <paramref name="lifetime"/> (10 minuti se assente) a partire da
    /// <paramref name="now"/> (adesso se assente); un <paramref name="lifetime"/> negativo da' un token scaduto. Con
    /// <paramref name="audienceAsArray"/> il claim <c>aud</c> e' un array con un'altra audience e quella richiesta (token
    /// valido: un array che contiene l'audience giusta e' ammesso). Con <paramref name="omitKeyId"/> l'intestazione non porta
    /// <c>kid</c> (la firma e' quella della chiave vera, salvo con <see cref="TokenDefect.SignedByOtherKey"/>).
    /// </summary>
    public string Create(
        Guid userId,
        string audience,
        TimeSpan? lifetime = null,
        TokenDefect defect = TokenDefect.None,
        string? name = null,
        DateTimeOffset? now = null,
        bool audienceAsArray = false,
        bool omitKeyId = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(audience);

        var claims = new Dictionary<string, object>();
        switch (defect)
        {
            case TokenDefect.NonUuidSubject:
                claims["sub"] = "non-un-uuid";
                break;
            case TokenDefect.DuplicateSubject:
                claims["sub"] = new[] { userId.ToString(), Guid.NewGuid().ToString() };
                break;
            case TokenDefect.EmptyGuidSubject:
                claims["sub"] = Guid.Empty.ToString();
                break;
            case TokenDefect.MissingSubject:
                break;
            default:
                claims["sub"] = userId.ToString();
                break;
        }

        if (name is not null)
        {
            claims["name"] = name;
        }

        return Build(
            claims,
            () => Create(Guid.NewGuid(), audience, lifetime, TokenDefect.None, name, now, omitKeyId: omitKeyId),
            audience,
            lifetime,
            defect,
            now,
            audienceAsArray,
            omitKeyId);
    }

    /// <summary>
    /// Crea un access token di SERVIZIO (grant <c>client_credentials</c>) per il client <paramref name="clientId"/> destinato a
    /// <paramref name="audience"/>: <c>sub</c> e <c>client_id</c> sono l'identificativo del client (come i token di OpenIddict), nessun
    /// <c>name</c>. Con <paramref name="subject"/> il <c>sub</c> e' un altro valore (per esempio l'id di un utente). I difetti
    /// sono quelli di <see cref="Create"/> tranne quelli del <c>sub</c> utente (qui ignorati: usare <paramref name="subject"/>).
    /// </summary>
    public string CreateService(
        string clientId,
        string audience,
        TimeSpan? lifetime = null,
        TokenDefect defect = TokenDefect.None,
        DateTimeOffset? now = null,
        string? subject = null,
        bool audienceAsArray = false,
        bool omitKeyId = false,
        string scope = "identity-internal")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(audience);

        var claims = new Dictionary<string, object>
        {
            ["sub"] = subject ?? clientId,
            ["client_id"] = clientId,
            ["scope"] = scope,
        };
        if (defect is TokenDefect.NonUuidSubject or TokenDefect.DuplicateSubject or TokenDefect.EmptyGuidSubject or TokenDefect.MissingSubject)
        {
            defect = TokenDefect.None;
        }

        return Build(
            claims,
            () => CreateService(clientId + "-altro", audience, lifetime, TokenDefect.None, now, omitKeyId: omitKeyId),
            audience,
            lifetime,
            defect,
            now,
            audienceAsArray,
            omitKeyId);
    }

    private string Build(
        Dictionary<string, object> identityClaims,
        Func<string> tamperSource,
        string audience,
        TimeSpan? lifetime,
        TokenDefect defect,
        DateTimeOffset? now,
        bool audienceAsArray,
        bool omitKeyId)
    {
        var issuedAt = now ?? DateTimeOffset.UtcNow;
        var expires = issuedAt + (lifetime ?? DefaultLifetime);
        var notBefore = issuedAt;
        DateTime? expiresUtc = expires.UtcDateTime;

        switch (defect)
        {
            case TokenDefect.Expired:
                expires = issuedAt - TimeSpan.FromMinutes(5);
                expiresUtc = expires.UtcDateTime;
                break;
            case TokenDefect.NotYetValid:
                notBefore = issuedAt + TimeSpan.FromMinutes(10);
                expires = issuedAt + TimeSpan.FromMinutes(20);
                expiresUtc = expires.UtcDateTime;
                break;
            case TokenDefect.MissingExpiration:
                expiresUtc = null;
                break;
        }

        if (expiresUtc is not null && expires <= notBefore)
        {
            notBefore = expires - TimeSpan.FromMinutes(1); // il gestore rifiuta nbf >= exp
        }

        var claims = new Dictionary<string, object>
        {
            ["jti"] = Guid.NewGuid().ToString("N"),
        };
        foreach (var (key, value) in identityClaims)
        {
            claims[key] = value;
        }

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = defect == TokenDefect.WrongIssuer ? "http://attacker.invalid/issuer" : Issuer,
            Audience = audienceAsArray ? null : defect == TokenDefect.WrongAudience ? "metrica-altra-audience" : audience,
            IssuedAt = issuedAt.UtcDateTime,
            NotBefore = notBefore.UtcDateTime,
            Expires = expiresUtc,
            TokenType = defect == TokenDefect.WrongType ? "JWT" : "at+jwt",
            Claims = claims,
        };
        if (audienceAsArray)
        {
            claims["aud"] = new[] { "metrica-altra-audience", audience };
        }

        switch (defect)
        {
            case TokenDefect.SignedByOtherKey:
            {
                using var other = RSA.Create(2048);
                descriptor.SigningCredentials = Credentials(other, omitKeyId ? null : ComputeKeyId(other), SecurityAlgorithms.RsaSha256);
                return _handler.CreateToken(descriptor);
            }

            case TokenDefect.ForgedKeyId:
            {
                using var other = RSA.Create(2048);
                descriptor.SigningCredentials = Credentials(other, KeyId, SecurityAlgorithms.RsaSha256);
                return _handler.CreateToken(descriptor);
            }

            case TokenDefect.WrongAlgorithm:
                descriptor.SigningCredentials = Credentials(_rsa, KeyId, SecurityAlgorithms.RsaSha512);
                return _handler.CreateToken(descriptor);

            case TokenDefect.HmacWithPublicKey:
            {
                var secret = SHA256.HashData(_rsa.ExportParameters(false).Modulus!);
                descriptor.SigningCredentials = new SigningCredentials(
                    new SymmetricSecurityKey(secret) { KeyId = KeyId }, SecurityAlgorithms.HmacSha256);
                return _handler.CreateToken(descriptor);
            }

            case TokenDefect.AlgNone:
            {
                var signed = CreateSigned(descriptor);
                var payload = signed.Split('.')[1];
                var header = Base64UrlEncoder.Encode(
                    Encoding.UTF8.GetBytes($"{{\"alg\":\"none\",\"typ\":\"at+jwt\",\"kid\":\"{KeyId}\"}}"));
                return $"{header}.{payload}.";
            }

            case TokenDefect.MissingType:
            {
                var payload = CreateSigned(descriptor).Split('.')[1];
                var header = Base64UrlEncoder.Encode(
                    Encoding.UTF8.GetBytes($"{{\"alg\":\"RS256\",\"kid\":\"{KeyId}\"}}"));
                var signature = _rsa.SignData(
                    Encoding.ASCII.GetBytes($"{header}.{payload}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                return $"{header}.{payload}.{Base64UrlEncoder.Encode(signature)}";
            }

            case TokenDefect.TamperedPayload:
            {
                var parts = CreateSigned(descriptor).Split('.');
                var other = tamperSource().Split('.');
                return $"{parts[0]}.{other[1]}.{parts[2]}";
            }

            default:
                return CreateSigned(descriptor, omitKeyId);
        }
    }

    public void Dispose() => _rsa.Dispose();

    private string CreateSigned(SecurityTokenDescriptor descriptor, bool omitKeyId = false)
    {
        descriptor.SigningCredentials = Credentials(_rsa, omitKeyId ? null : KeyId, SecurityAlgorithms.RsaSha256);
        return _handler.CreateToken(descriptor);
    }

    private static SigningCredentials Credentials(RSA rsa, string? keyId, string algorithm) =>
        new(new RsaSecurityKey(rsa) { KeyId = keyId }, algorithm);

    private static string ComputeKeyId(RSA rsa) =>
        Base64UrlEncoder.Encode(SHA256.HashData(rsa.ExportParameters(false).Modulus!)[..16]);
}
