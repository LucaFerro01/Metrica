using System.Security.Cryptography;
using System.Text;

namespace Metrica.Identity;

/// <summary>Errore di cifratura o decifrazione: messaggio fisso, mai testo in chiaro, contesto o chiavi.</summary>
public sealed class TokenProtectionException(string message) : Exception(message);

/// <summary>
/// Cifra i token di terzi (Strava) prima di salvarli (REQ-012, DEC-004): AES-256-GCM con nonce casuale di 12 byte per
/// ogni cifratura e il <i>contesto</i> (per esempio <c>strava:&lt;userId&gt;:access</c>) come dati associati, cosi' un valore
/// copiato in un'altra riga o colonna non si decifra. Formato: <c>nonce(12) || tag(16) || testo cifrato</c>.
/// Registrato come singleton: e' immutabile e sicuro tra thread.
/// </summary>
public sealed class TokenProtector(TokenEncryptionKeyRing keys)
{
    private const int NonceSize = 12;
    private const int TagSize = 16;

    /// <summary>Cifra <paramref name="plaintext"/> con la chiave in uso; restituisce il valore da salvare e l'id della chiave.</summary>
    public (byte[] Ciphertext, string KeyId) Protect(string plaintext, string context)
    {
        ArgumentException.ThrowIfNullOrEmpty(plaintext);
        ArgumentException.ThrowIfNullOrEmpty(context);

        var keyId = keys.CurrentKeyId;
        keys.TryGetKey(keyId, out var key);

        var plain = Encoding.UTF8.GetBytes(plaintext);
        var output = new byte[NonceSize + TagSize + plain.Length];
        var nonce = output.AsSpan(0, NonceSize);
        var tag = output.AsSpan(NonceSize, TagSize);
        var body = output.AsSpan(NonceSize + TagSize);
        try
        {
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plain, body, tag, Encoding.UTF8.GetBytes(context));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }

        return (output, keyId);
    }

    /// <summary>
    /// Decifra un valore prodotto da <see cref="Protect"/> con la chiave <paramref name="keyId"/> e lo stesso contesto.
    /// </summary>
    /// <exception cref="TokenProtectionException">Chiave sconosciuta, valore troncato o manomesso, contesto diverso.</exception>
    public string Unprotect(byte[] ciphertext, string keyId, string context)
    {
        ArgumentException.ThrowIfNullOrEmpty(context);

        if (!keys.TryGetKey(keyId, out var key))
        {
            throw new TokenProtectionException("Chiave di cifratura sconosciuta.");
        }

        if (ciphertext is null || ciphertext.Length < NonceSize + TagSize)
        {
            throw new TokenProtectionException("Dato cifrato non valido.");
        }

        var nonce = ciphertext.AsSpan(0, NonceSize);
        var tag = ciphertext.AsSpan(NonceSize, TagSize);
        var body = ciphertext.AsSpan(NonceSize + TagSize);
        var plain = new byte[body.Length];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, body, tag, plain, Encoding.UTF8.GetBytes(context));
            return Encoding.UTF8.GetString(plain);
        }
        catch (CryptographicException)
        {
            // Verifica del tag GCM fallita (valore manomesso, contesto o chiave diversi): nessun dettaglio nel messaggio.
            throw new TokenProtectionException("Dato cifrato non valido o manomesso.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }
}
