using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Metrica.Identity;

/// <summary>
/// Mazzo di chiavi AES-256 dei token (DEC-004): la chiave in uso per cifrare e tutte quelle note per decifrare (rotazione
/// manuale: si aggiunge una chiave e si cambia <c>CurrentKeyId</c>). Costruito e convalidato all'avvio da
/// <see cref="Create"/>; le chiavi non escono mai da qui e nessun messaggio ne riporta il valore.
/// </summary>
public sealed partial class TokenEncryptionKeyRing
{
    /// <summary>Lunghezza della chiave AES-256 in byte.</summary>
    public const int KeySize = 32;

    /// <summary>Identificativo della chiave generata nell'archivio di sviluppo.</summary>
    public const string DevelopmentKeyId = "dev";

    private const string Section = "Identity:TokenEncryption";

    private readonly Dictionary<string, byte[]> _keys;

    private TokenEncryptionKeyRing(string currentKeyId, Dictionary<string, byte[]> keys)
    {
        CurrentKeyId = currentKeyId;
        _keys = keys;
    }

    /// <summary>Identificativo della chiave con cui si cifra.</summary>
    public string CurrentKeyId { get; }

    /// <summary>
    /// Costruisce il mazzo dalle opzioni. Se NON e' configurato nulla (ne' <c>CurrentKeyId</c> ne' chiavi) e c'e' un
    /// <paramref name="developmentStore"/> (solo Development) usa la chiave dell'archivio, generata una volta; altrimenti
    /// serve almeno una chiave da 32 byte in base64 e <c>CurrentKeyId</c> tra le chiavi. Una configurazione incompleta o
    /// errata e' sempre un errore, mai sostituita da una chiave di sviluppo.
    /// </summary>
    /// <exception cref="InvalidOperationException">Configurazione assente o non valida (il messaggio nomina la chiave, non il valore).</exception>
    public static TokenEncryptionKeyRing Create(TokenEncryptionOptions options, DevelopmentKeyStore? developmentStore = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(options.CurrentKeyId) && options.Keys.Count == 0)
        {
            if (developmentStore is null)
            {
                throw new InvalidOperationException(
                    $"'{Section}' non e' configurata: servono '{Section}:CurrentKeyId' e almeno una chiave in "
                    + $"'{Section}:Keys:<id>' (32 byte in base64).");
            }

            var generated = developmentStore.GetOrCreate(DevelopmentKeysFileName, () => RandomNumberGenerator.GetBytes(KeySize));
            if (generated.Length != KeySize)
            {
                throw new InvalidOperationException(
                    $"Il file '{DevelopmentKeysFileName}' dell'archivio delle chiavi di sviluppo non contiene {KeySize} byte: "
                    + "cancellarlo per rigenerarlo (i dati cifrati con quella chiave non saranno piu' leggibili).");
            }

            return new TokenEncryptionKeyRing(DevelopmentKeyId, new Dictionary<string, byte[]>(StringComparer.Ordinal) { [DevelopmentKeyId] = generated });
        }

        if (options.Keys.Count == 0)
        {
            throw new InvalidOperationException($"'{Section}:Keys' deve contenere almeno una chiave ('{Section}:Keys:<id>').");
        }

        if (string.IsNullOrWhiteSpace(options.CurrentKeyId))
        {
            throw new InvalidOperationException($"'{Section}:CurrentKeyId' e' obbligatorio quando ci sono chiavi.");
        }

        var keys = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (id, value) in options.Keys)
        {
            if (!KeyIdPattern().IsMatch(id))
            {
                throw new InvalidOperationException(
                    $"Un identificativo di chiave di '{Section}:Keys' non e' valido: ammessi 1-64 caratteri tra lettere, cifre, '.', '_' e '-'.");
            }

            keys[id] = DecodeKey(id, value);
        }

        if (!keys.ContainsKey(options.CurrentKeyId))
        {
            throw new InvalidOperationException($"'{Section}:CurrentKeyId' deve essere uno degli identificativi di '{Section}:Keys'.");
        }

        return new TokenEncryptionKeyRing(options.CurrentKeyId, keys);
    }

    /// <summary>Nome del file della chiave di sviluppo (vedi <see cref="DevelopmentKeyStore.TokenKeyFileName"/>).</summary>
    private static string DevelopmentKeysFileName => DevelopmentKeyStore.TokenKeyFileName;

    internal bool TryGetKey(string? keyId, out byte[] key)
    {
        if (keyId is not null && _keys.TryGetValue(keyId, out var found))
        {
            key = found;
            return true;
        }

        key = [];
        return false;
    }

    private static byte[] DecodeKey(string id, string? value)
    {
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(value ?? string.Empty);
        }
        catch (FormatException)
        {
            bytes = [];
        }

        // Un solo messaggio per base64 non valido e lunghezza sbagliata: nessun indizio sul valore.
        return bytes.Length == KeySize
            ? bytes
            : throw new InvalidOperationException($"'{Section}:Keys:{id}' deve essere una chiave AES-256: base64 di esattamente {KeySize} byte.");
    }

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$")]
    private static partial Regex KeyIdPattern();
}
