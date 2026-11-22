using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// Archivio delle chiavi di sviluppo (DEC-004, DEC-009): una cartella FUORI dal repository, file creati una sola volta.
/// Pensato per essere riusato da T06 per le chiavi RSA (<c>GetOrCreate(nome, creazione)</c>).
/// </summary>
[Trait("Category", "TokenProtector")]
public sealed class DevelopmentKeyStoreTests
{
    [Fact]
    public void GetOrCreate_CreatesTheFolderAndTheFileOnce_AndReusesItAfterwards()
    {
        var directory = TempDirectory.NewPath();   // due livelli: la cartella non esiste ancora
        try
        {
            var store = new DevelopmentKeyStore(directory);
            var calls = 0;
            byte[] Create()
            {
                calls++;
                return [1, 2, 3, 4];
            }

            var first = store.GetOrCreate("chiave", Create);
            var second = store.GetOrCreate("chiave", Create);
            var third = new DevelopmentKeyStore(directory).GetOrCreate("chiave", Create);   // altro processo, stessa cartella

            Assert.Equal(1, calls);
            Assert.Equal([1, 2, 3, 4], first);
            Assert.Equal(first, second);
            Assert.Equal(first, third);
            Assert.Equal(["chiave"], Directory.GetFiles(directory).Select(Path.GetFileName));   // nessun file temporaneo residuo
        }
        finally
        {
            TempDirectory.Delete(directory);
        }
    }

    [Fact]
    public void GetOrCreate_KeepsDifferentFilesApart()
    {
        var directory = TempDirectory.NewPath();
        try
        {
            var store = new DevelopmentKeyStore(directory);

            var a = store.GetOrCreate("a", () => [1]);
            var b = store.GetOrCreate("b", () => [2]);

            Assert.Equal([1], a);
            Assert.Equal([2], b);
        }
        finally
        {
            TempDirectory.Delete(directory);
        }
    }

    [Fact]
    public void GetOrCreate_CallersWithoutASharedLock_AllGetTheSameBytes()
    {
        var directory = TempDirectory.NewPath();
        try
        {
            const int callers = 4;
            using var gate = new Barrier(callers);

            // Un archivio per chiamante: niente blocco condiviso, come processi diversi sulla stessa cartella.
            var results = new string[callers];
            var errors = new Exception?[callers];
            // Thread dedicati (non il pool): la barriera non dipende da quanti thread il pool crea subito sui computer con pochi core.
            var threads = Enumerable.Range(0, callers).Select(i => new Thread(() =>
            {
                try
                {
                    gate.SignalAndWait(TimeSpan.FromSeconds(30));
                    results[i] = Convert.ToHexString(
                        new DevelopmentKeyStore(directory).GetOrCreate("chiave", () => [(byte)i, (byte)i, (byte)i, (byte)i]));
                }
                catch (Exception ex)
                {
                    errors[i] = ex;   // un'eccezione non gestita in un thread abbatterebbe il processo di test
                }
            })).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => Assert.True(t.Join(TimeSpan.FromSeconds(60))));

            Assert.All(errors, e => Assert.Null(e));
            Assert.Single(results.Distinct());
            Assert.Single(Directory.GetFiles(directory));   // nessun file temporaneo residuo
        }
        finally
        {
            TempDirectory.Delete(directory);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("../fuori")]
    [InlineData("..\\fuori")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("..")]
    [InlineData("c:evil")]
    public void GetOrCreate_RejectsNamesThatAreNotASimpleFileName(string name)
    {
        var directory = TempDirectory.NewPath();
        var store = new DevelopmentKeyStore(directory);

        Assert.ThrowsAny<ArgumentException>(() => store.GetOrCreate(name, () => [1]));

        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void GetOrCreate_RejectsAnEmptyKeyFromTheFactory()
    {
        var directory = TempDirectory.NewPath();
        try
        {
            var store = new DevelopmentKeyStore(directory);

            Assert.Throws<InvalidOperationException>(() => store.GetOrCreate("vuota", () => []));
            Assert.False(File.Exists(Path.Combine(directory, "vuota")));
        }
        finally
        {
            TempDirectory.Delete(directory);
        }
    }

    [Fact]
    public void TokenKey_OfAnotherLength_IsRefusedByTheKeyRing_NotUsedSilently()
    {
        var directory = TempDirectory.NewPath();
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(Path.Combine(directory, DevelopmentKeyStore.TokenKeyFileName), [1, 2, 3]);

            var error = Assert.Throws<InvalidOperationException>(
                () => TokenEncryptionKeyRing.Create(new TokenEncryptionOptions(), new DevelopmentKeyStore(directory)));

            Assert.Contains("32 byte", error.Message);
        }
        finally
        {
            TempDirectory.Delete(directory);
        }
    }

    [Fact]
    public void DefaultFolder_IsOutsideTheRepository_AndNamedAsDocumented()
    {
        var store = DevelopmentKeyStore.CreateDefault();
        var full = Path.GetFullPath(store.Directory);
        var repository = Path.GetFullPath(RepositoryRoot.Path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        Assert.False(
            (full + Path.DirectorySeparatorChar).StartsWith(repository, StringComparison.OrdinalIgnoreCase),
            "La cartella delle chiavi di sviluppo non deve stare nel repository.");
        Assert.Equal("identity-dev", Path.GetFileName(full));
        Assert.Equal("Metrica", Path.GetFileName(Path.GetDirectoryName(full)));
        Assert.Equal("token-key", DevelopmentKeyStore.TokenKeyFileName);
        // Windows: %LOCALAPPDATA%\Metrica\identity-dev; altrove ~/.local/share/Metrica/identity-dev (LocalApplicationData).
        Assert.StartsWith(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            full,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ARepositoryFolder_IsRefused_AndNothingIsCreated()
    {
        var inside = Path.Combine(RepositoryRoot.Path, "src", "chiavi-non-ammesse");

        var error = Assert.Throws<InvalidOperationException>(() => new DevelopmentKeyStore(inside, RepositoryRoot.Path).GetOrCreate("k", () => [1]));

        Assert.Contains("repository", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(inside));
    }

    // ------------------------------------------------------------------------------------------ individuazione del repository

    private static bool SamePath(string? expected, string? actual) =>
        expected is not null && actual is not null
        && string.Equals(
            Path.GetFullPath(expected).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(actual).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    [Theory]
    [InlineData(false)]   // checkout normale: .git e' una cartella
    [InlineData(true)]    // worktree o sottomodulo: .git e' un file
    public void FindContainingRepository_ReturnsTheNearestFolderWithDotGit_FromANestedFolder(bool dotGitIsAFile)
    {
        var directory = TempDirectory.NewPath();   // <temp>/metrica-identity-test-x/keys
        var root = Path.GetDirectoryName(directory)!;
        try
        {
            var nested = Path.Combine(root, "bin", "Debug", "net10.0");
            Directory.CreateDirectory(nested);
            if (dotGitIsAFile)
            {
                File.WriteAllText(Path.Combine(root, ".git"), "gitdir: altrove");
            }
            else
            {
                Directory.CreateDirectory(Path.Combine(root, ".git"));
            }

            Assert.True(SamePath(root, DevelopmentKeyStore.FindContainingRepository(nested)));
            Assert.True(SamePath(root, DevelopmentKeyStore.FindContainingRepository(root)));
        }
        finally
        {
            TempDirectory.Delete(directory);
        }
    }

    [Fact]
    public void FindContainingRepository_WithoutDotGitInTheTree_DoesNotReturnAFolderOfThatTree()
    {
        var directory = TempDirectory.NewPath();
        var root = Path.GetDirectoryName(directory)!;
        try
        {
            var nested = Path.Combine(root, "bin");
            Directory.CreateDirectory(nested);

            // Il risultato puo' essere null o un repository piu' in alto (se la cartella temporanea e' in un checkout),
            // mai una cartella dell'albero di prova.
            var found = DevelopmentKeyStore.FindContainingRepository(nested);

            Assert.False(SamePath(root, found) || SamePath(nested, found));
        }
        finally
        {
            TempDirectory.Delete(directory);
        }
    }

    [Fact]
    public void FindContainingRepository_FromTheTestBinaries_FindsTheRepositoryRoot()
    {
        Assert.True(SamePath(RepositoryRoot.Path, DevelopmentKeyStore.FindContainingRepository(AppContext.BaseDirectory)));
    }

    [Fact]
    public void CreateForHost_ForbidsTheRepositoryOfTheBinaries_AndRefusesAFolderInsideIt()
    {
        var store = DevelopmentKeyStore.CreateForHost(AppContext.BaseDirectory);

        Assert.True(SamePath(RepositoryRoot.Path, store.ForbiddenRoot));
        var inside = new DevelopmentKeyStore(Path.Combine(RepositoryRoot.Path, "src", "chiavi-non-ammesse"), store.ForbiddenRoot);
        Assert.Throws<InvalidOperationException>(() => inside.GetOrCreate("k", () => [1]));
    }

    [Fact]
    public void CreateForHost_WithoutARepository_HasNoForbiddenRoot()
    {
        var directory = TempDirectory.NewPath();
        var root = Path.GetDirectoryName(directory)!;
        try
        {
            Directory.CreateDirectory(root);
            var found = DevelopmentKeyStore.FindContainingRepository(root);
            if (found is not null)
            {
                return;   // la cartella temporanea e' dentro un checkout: niente da verificare su questa macchina
            }

            Assert.Null(DevelopmentKeyStore.CreateForHost(root).ForbiddenRoot);
        }
        finally
        {
            TempDirectory.Delete(directory);
        }
    }
}
