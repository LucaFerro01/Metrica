using System.Security.Cryptography;

namespace Metrica.Identity.Tests;

/// <summary>Chiavi di cifratura effimere per i test: mai chiavi fisse, mai chiavi del repository.</summary>
internal static class TestKeys
{
    public const string DefaultKeyId = "test";

    public static string NewKeyBase64() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    /// <summary>Opzioni con una chiave nuova per ogni chiamata; <c>CurrentKeyId</c> e' la prima.</summary>
    public static TokenEncryptionOptions Options(params string[] keyIds)
    {
        var ids = keyIds.Length == 0 ? [DefaultKeyId] : keyIds;
        return new TokenEncryptionOptions
        {
            CurrentKeyId = ids[0],
            Keys = ids.ToDictionary(id => id, _ => NewKeyBase64()),
        };
    }

    public static TokenProtector Protector(TokenEncryptionOptions? options = null) =>
        new(TokenEncryptionKeyRing.Create(options ?? Options()));
}

/// <summary>Cartelle temporanee dei test del <see cref="DevelopmentKeyStore"/>, sempre fuori dal repository.</summary>
internal static class TempDirectory
{
    public static string NewPath() =>
        Path.Combine(Path.GetTempPath(), "metrica-identity-test-" + Guid.NewGuid().ToString("N"), "keys");

    public static void Delete(string directory)
    {
        var root = Path.GetDirectoryName(directory)!;
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
