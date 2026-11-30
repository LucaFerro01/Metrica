namespace Metrica.Identity;

/// <summary>
/// Archivio delle chiavi di SOLO sviluppo (DEC-004, DEC-009): file creati una sola volta in una cartella fuori dal
/// repository (<c>%LOCALAPPDATA%\Metrica\identity-dev</c> su Windows, <c>~/.local/share/Metrica/identity-dev</c> altrove),
/// cosi' i token e i dati cifrati sopravvivono ai riavvii senza chiavi nel repository ne' in <c>appsettings</c>.
/// Generico: <see cref="GetOrCreate"/> serve la chiave di cifratura dei token (T04) e le chiavi RSA di OpenIddict (T06).
/// Un file esistente ma non valido non viene MAI rigenerato in silenzio: chi lo legge segnala l'errore (le chiavi di
/// sviluppo si cancellano a mano, sapendo che i token emessi con quella chiave smettono di valere).
/// Si registra solo in Development; l'host non lo usa mai negli altri ambienti.
/// </summary>
public sealed class DevelopmentKeyStore
{
    /// <summary>File della chiave AES-256 dei token (32 byte casuali).</summary>
    public const string TokenKeyFileName = "token-key";

    /// <summary>File PEM (PKCS#8) della chiave RSA 2048 di firma dei token di OpenIddict (T06).</summary>
    public const string SigningKeyFileName = "signing-key.pem";

    /// <summary>File PEM (PKCS#8) della chiave RSA 2048 di cifratura di codici e refresh token di OpenIddict (T06).</summary>
    public const string EncryptionKeyFileName = "encryption-key.pem";

    private readonly object _gate = new();
    private readonly string? _forbiddenRoot;

    /// <param name="directory">Cartella dei file; viene creata al primo salvataggio.</param>
    /// <param name="forbiddenRoot">
    /// Radice di un repository nel quale non si deve mai scrivere: se <paramref name="directory"/> ci sta dentro,
    /// <see cref="GetOrCreate"/> rifiuta di creare qualcosa.
    /// </param>
    public DevelopmentKeyStore(string directory, string? forbiddenRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        Directory = Path.GetFullPath(directory);
        _forbiddenRoot = string.IsNullOrWhiteSpace(forbiddenRoot) ? null : Path.GetFullPath(forbiddenRoot);
    }

    /// <summary>Radice di un repository nel quale non si scrive mai (<c>null</c>: nessun controllo).</summary>
    public string? ForbiddenRoot => _forbiddenRoot;

    /// <summary>Cartella dei file di chiave.</summary>
    public string Directory { get; }

    /// <summary>
    /// Archivio nella cartella predefinita dell'utente (dati locali dell'applicazione): <c>Metrica/identity-dev</c>.
    /// Non crea nulla finche' non si salva una chiave.
    /// </summary>
    public static DevelopmentKeyStore CreateDefault(string? forbiddenRoot = null)
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new InvalidOperationException(
                "La cartella dei dati locali dell'utente non e' disponibile: impossibile salvare le chiavi di sviluppo. "
                + "Configurare 'Identity:TokenEncryption' esplicitamente.");
        }

        return new DevelopmentKeyStore(Path.Combine(root, "Metrica", "identity-dev"), forbiddenRoot);
    }

    /// <summary>
    /// Archivio predefinito per un host i cui binari stanno in <paramref name="baseDirectory"/>: se i binari sono in un
    /// checkout git, la cartella delle chiavi non puo' mai finire in quel repository.
    /// </summary>
    public static DevelopmentKeyStore CreateForHost(string baseDirectory) =>
        CreateDefault(FindContainingRepository(baseDirectory));

    /// <summary>Radice del repository git che contiene <paramref name="startDirectory"/> (cartella con <c>.git</c>), o <c>null</c>.</summary>
    public static string? FindContainingRepository(string startDirectory)
    {
        for (var current = new DirectoryInfo(startDirectory); current is not null; current = current.Parent)
        {
            var git = Path.Combine(current.FullName, ".git");
            if (System.IO.Directory.Exists(git) || File.Exists(git))
            {
                return current.FullName;
            }
        }

        return null;
    }

    /// <summary>
    /// Restituisce il contenuto del file <paramref name="fileName"/>; se non esiste lo crea con i byte di
    /// <paramref name="create"/> (chiamata una sola volta, sotto blocco) e lo restituisce. La creazione e' atomica
    /// (file temporaneo e spostamento senza sovrascrittura): due processi che partono insieme usano la stessa chiave.
    /// Un file esistente non viene mai riscritto.
    /// </summary>
    public byte[] GetOrCreate(string fileName, Func<byte[]> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        ValidateFileName(fileName);
        EnsureOutsideRepository();

        lock (_gate)
        {
            var path = Path.Combine(Directory, fileName);
            if (File.Exists(path))
            {
                return File.ReadAllBytes(path);
            }

            var bytes = create();
            if (bytes is not { Length: > 0 })
            {
                throw new InvalidOperationException("La chiave di sviluppo generata e' vuota.");
            }

            CreateDirectory();

            // Scrittura in un file temporaneo nella stessa cartella e spostamento senza sovrascrittura: se un altro
            // processo ha creato il file nel frattempo si usa il suo, cosi' tutti restano con la stessa chiave.
            var temporary = Path.Combine(Directory, $".{fileName}.{Guid.NewGuid():N}.tmp");
            try
            {
                var streamOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                if (!OperatingSystem.IsWindows())
                {
                    streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;   // solo il proprietario
                }

                using (var stream = new FileStream(temporary, streamOptions))
                {
                    stream.Write(bytes);
                }

                try
                {
                    File.Move(temporary, path, overwrite: false);
                    return bytes;
                }
                catch (IOException) when (File.Exists(path))
                {
                    return File.ReadAllBytes(path);
                }
            }
            finally
            {
                File.Delete(temporary);
            }
        }
    }

    private static void ValidateFileName(string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        // Solo un nome semplice: niente separatori ne' due punti (flussi alternativi e unita' su Windows) ne' nomi speciali.
        if (fileName is "." or ".."
            || fileName.IndexOfAny(['/', '\\', ':']) >= 0
            || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException("Il nome del file di chiave non e' un nome semplice.", nameof(fileName));
        }
    }

    private void EnsureOutsideRepository()
    {
        if (_forbiddenRoot is null)
        {
            return;
        }

        var root = _forbiddenRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var directory = Directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (directory.StartsWith(root, comparison))
        {
            throw new InvalidOperationException(
                "La cartella delle chiavi di sviluppo e' dentro il repository: le chiavi non vanno mai nel repository.");
        }
    }

    private void CreateDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            System.IO.Directory.CreateDirectory(Directory);
        }
        else
        {
            System.IO.Directory.CreateDirectory(Directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
