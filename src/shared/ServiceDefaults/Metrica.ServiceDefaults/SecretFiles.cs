using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.KeyPerFile;
using Microsoft.Extensions.FileProviders;

namespace Metrica.ServiceDefaults;

/// <summary>Segreti letti da file, uno per chiave di configurazione (REQ-013, REQ-016, DEC-013).</summary>
public static class SecretFiles
{
    /// <summary>Chiave (di solito variabile d'ambiente) con la cartella dei segreti.</summary>
    private const string DirectoryKey = "METRICA_SECRETS_DIR";

    private const string DefaultDirectory = "/run/secrets";

    /// <summary>
    /// Aggiunge in coda (quindi con precedenza sulle sorgenti già presenti) i file della cartella
    /// <c>METRICA_SECRETS_DIR</c>, predefinita <c>/run/secrets</c>: il nome del file è la chiave (<c>__</c> vale <c>:</c>), il
    /// contenuto è il valore, meno un solo a capo finale (<see cref="Environment.NewLine"/>). I file vuoti si ignorano
    /// (segreti facoltativi, REQ-022). Se la cartella non esiste non succede nulla.
    /// </summary>
    public static IConfigurationManager AddSecretFiles(this IConfigurationManager configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var configured = configuration[DirectoryKey];
        var directory = Path.GetFullPath(string.IsNullOrWhiteSpace(configured) ? DefaultDirectory : configured);
        if (!Directory.Exists(directory))
        {
            return configuration;
        }

        ((IConfigurationBuilder)configuration).Add(new KeyPerFileConfigurationSource
        {
            FileProvider = new PhysicalFileProvider(directory),
            Optional = true,
            IgnoreCondition = name => IsEmpty(Path.Combine(directory, name)),
        });

        return configuration;
    }

    /// <summary>
    /// Valore di <paramref name="key"/>; se manca o è vuoto (anche solo spazi) l'avvio fallisce con un messaggio che nomina
    /// la chiave e mai il valore (REQ-016).
    /// </summary>
    public static string RequireConfiguration(this IConfiguration configuration, string key)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var value = configuration[key];
        return string.IsNullOrWhiteSpace(value)
            ? throw new InvalidOperationException($"Manca la configurazione '{key}' (assente o vuota).")
            : value;
    }

    // Lunghezza letta dal file aperto: per un collegamento simbolico (secret montati) FileInfo.Length darebbe quella del
    // collegamento e non del contenuto.
    private static bool IsEmpty(string path)
    {
        using var stream = File.OpenRead(path);
        return stream.Length == 0;
    }
}
