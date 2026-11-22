using System.Text.Json;
using System.Text.RegularExpressions;

namespace Metrica.Identity.Tests;

/// <summary>Lettore dei file <c>appsettings*.json</c> reali del servizio.</summary>
internal sealed class AppSettings(JsonElement root)
{
    public JsonElement Root { get; } = root;

    public static AppSettings Read(string fileName)
    {
        var path = Path.Combine(ServicePaths.ProjectDirectory, fileName);
        using var document = JsonDocument.Parse(
            File.ReadAllText(path),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        return new AppSettings(document.RootElement.Clone());
    }

    public bool TryGet(out JsonElement element, params string[] path)
    {
        element = Root;
        foreach (var segment in path)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(segment, out element))
            {
                return false;
            }
        }

        return true;
    }

    public string String(params string[] path) =>
        TryGet(out var element, path) && element.ValueKind == JsonValueKind.String
            ? element.GetString()!
            : throw new InvalidOperationException($"Chiave stringa assente: {string.Join(':', path)}");

    /// <summary>Tutti i valori stringa sotto un elemento, a qualunque profondita'.</summary>
    public static IEnumerable<string> Strings(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => [element.GetString()!],
        JsonValueKind.Object => element.EnumerateObject().SelectMany(p => Strings(p.Value)),
        JsonValueKind.Array => element.EnumerateArray().SelectMany(Strings),
        _ => [],
    };

    /// <summary>Coppie (percorso, valore stringa) di tutto il documento.</summary>
    public IEnumerable<(string Path, string Value)> Leaves() => Leaves(Root, string.Empty);

    private static IEnumerable<(string Path, string Value)> Leaves(JsonElement element, string path) => element.ValueKind switch
    {
        JsonValueKind.String => [(path, element.GetString()!)],
        JsonValueKind.Object => element.EnumerateObject().SelectMany(p => Leaves(p.Value, path.Length == 0 ? p.Name : $"{path}:{p.Name}")),
        JsonValueKind.Array => element.EnumerateArray().SelectMany((e, i) => Leaves(e, $"{path}:{i}")),
        _ => [],
    };
}

/// <summary>
/// Controlli sui file di configurazione del servizio: solo loopback (porta 5083), nessun segreto che non sia un valore
/// <c>dev_only_*</c> (REQ-026), nessuna chiave di cifratura o di firma nel repository (REQ-012, REQ-017) e nessuna regola
/// di log che riattivi il log della query string. Non avviano container.
/// </summary>
[Trait("Category", "Host")]
public sealed partial class ConfigurationFileTests
{
    [Fact]
    public void AppSettings_BindKestrelOnlyToLoopbackOnPort5083()
    {
        var settings = AppSettings.Read("appsettings.json");

        Assert.True(settings.TryGet(out var endpoints, "Kestrel", "Endpoints"));
        var endpoint = Assert.Single(endpoints.EnumerateObject());
        Assert.Equal("http://127.0.0.1:5083", settings.String("Kestrel", "Endpoints", endpoint.Name, "Url"));
    }

    [Fact]
    public void NoAppSettingsFile_ListensOnAnotherInterface()
    {
        var files = ServicePaths.AppSettingsFiles();
        Assert.NotEmpty(files);

        foreach (var file in files)
        {
            var settings = AppSettings.Read(Path.GetFileName(file));
            Assert.False(settings.TryGet(out _, "Urls"), $"{Path.GetFileName(file)}: la chiave 'Urls' e' vietata, vale Kestrel:Endpoints.");

            if (!settings.TryGet(out var kestrel, "Kestrel"))
            {
                continue;
            }

            foreach (var value in AppSettings.Strings(kestrel))
            {
                Assert.DoesNotContain("0.0.0.0", value);
                Assert.DoesNotContain("*", value);
                Assert.DoesNotContain("+", value);
                Assert.DoesNotContain("[::]", value);
                Assert.DoesNotContain("localhost", value, StringComparison.OrdinalIgnoreCase);
                Assert.StartsWith("http://127.0.0.1:", value);
            }
        }
    }

    [Fact]
    public void LaunchSettings_DefineNoUrlAndNoWildcardBinding()
    {
        var path = Path.Combine(ServicePaths.ProjectDirectory, "Properties", "launchSettings.json");
        Assert.True(File.Exists(path));

        // L'indirizzo viene solo da Kestrel:Endpoints: un applicationUrl (ASPNETCORE_URLS) potrebbe aprire altre interfacce.
        var text = File.ReadAllText(path);
        Assert.DoesNotContain("applicationUrl", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ASPNETCORE_URLS", text, StringComparison.OrdinalIgnoreCase);
        foreach (var forbidden in new[] { "http://+:", "https://+:", "[::]", "0.0.0.0", "*", "localhost" })
        {
            Assert.DoesNotContain(forbidden, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void ConnectionStrings_ExistOnlyInTheDevelopmentFile_AndUseTheDevelopmentPassword()
    {
        foreach (var file in ServicePaths.AppSettingsFiles())
        {
            var name = Path.GetFileName(file);
            var settings = AppSettings.Read(name);

            if (name == "appsettings.Development.json")
            {
                Assert.Contains("Username=identity_svc;", settings.String("ConnectionStrings", "Identity"));
            }
            else
            {
                Assert.False(settings.TryGet(out _, "ConnectionStrings"), $"{name}: nessuna stringa di connessione fuori da Development.");
            }
        }
    }

    [Fact]
    public void NoSecretOtherThanDevOnlyValues_IsInTheConfigurationFiles()
    {
        foreach (var file in ServicePaths.AppSettingsFiles())
        {
            var name = Path.GetFileName(file);
            var leaves = AppSettings.Read(name).Leaves().ToList();

            foreach (var (path, value) in leaves.Where(l => SecretLikeName().IsMatch(l.Path)))
            {
                Assert.True(value.StartsWith("dev_only_", StringComparison.Ordinal), $"{name}: '{path}' sembra un segreto e non e' un valore dev_only_*.");
            }

            // Le password dentro le stringhe di connessione.
            foreach (var (path, value) in leaves.Where(l => l.Path.StartsWith("ConnectionStrings:", StringComparison.Ordinal)))
            {
                var password = PasswordInConnectionString().Match(value);
                Assert.True(password.Success && password.Groups[1].Value.StartsWith("dev_only_", StringComparison.Ordinal), $"{name}: '{path}' non ha una password dev_only_*.");
            }

            // Nessuna chiave PEM in chiaro.
            Assert.DoesNotContain(leaves, l => l.Value.Contains("-----BEGIN", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void NoConfigurationFile_CarriesEncryptionOrSigningKeys_OrAFixedUserId()
    {
        foreach (var file in ServicePaths.AppSettingsFiles())
        {
            var name = Path.GetFileName(file);
            var settings = AppSettings.Read(name);

            // Chiavi dei token e chiavi di firma: da segreti, variabili d'ambiente o archivio di sviluppo, mai da file nel repository.
            Assert.False(settings.TryGet(out _, "Identity", "TokenEncryption"), $"{name}: Identity:TokenEncryption non va nei file.");
            Assert.False(settings.TryGet(out _, "Identity", "SigningKeyPem"), $"{name}: Identity:SigningKeyPem non va nei file.");
            Assert.False(settings.TryGet(out _, "Identity", "EncryptionKeyPem"), $"{name}: Identity:EncryptionKeyPem non va nei file.");
            // identity non usa l'identita' fissa di sviluppo: e' lei che emette le identita'.
            Assert.False(settings.TryGet(out _, "Dev"), $"{name}: Dev:UserId non ha senso in identity.");
        }
    }

    [Fact]
    public void AppSettings_HaveNoProviderSpecificLogLevelRules_AndNoLowerHostingDiagnosticsLevel()
    {
        // AddServiceDefaults filtra Microsoft.AspNetCore.Hosting.Diagnostics a Warning (log di path e query string).
        // Una regola Logging:<provider>:LogLevel (es. Console) vincerebbe sul filtro e lo riattiverebbe.
        foreach (var file in ServicePaths.AppSettingsFiles())
        {
            var name = Path.GetFileName(file);
            var settings = AppSettings.Read(name);
            if (!settings.TryGet(out var logging, "Logging"))
            {
                continue;
            }

            foreach (var provider in logging.EnumerateObject().Where(p => p.Name != "LogLevel"))
            {
                Assert.False(
                    provider.Value.ValueKind == JsonValueKind.Object && provider.Value.TryGetProperty("LogLevel", out _),
                    $"{name}: Logging:{provider.Name}:LogLevel e' vietato.");
            }

            if (logging.TryGetProperty("LogLevel", out var common) && common.ValueKind == JsonValueKind.Object)
            {
                foreach (var rule in common.EnumerateObject().Where(r =>
                             r.Name.StartsWith("Microsoft.AspNetCore.Hosting.Diagnostics", StringComparison.Ordinal)
                             || r.Name.StartsWith("OpenIddict", StringComparison.Ordinal)
                             || r.Name.StartsWith("Microsoft.AspNetCore.Authentication", StringComparison.Ordinal)))
                {
                    Assert.True(
                        rule.Value.ValueKind == JsonValueKind.String
                        && Enum.TryParse<Microsoft.Extensions.Logging.LogLevel>(rule.Value.GetString(), out var parsed)
                        && parsed >= Microsoft.Extensions.Logging.LogLevel.Warning,
                        $"{name}: {rule.Name} deve restare almeno Warning (nessun dato di richiesta o di token nei log).");
                }
            }
        }
    }

    [Fact]
    public void AppSettings_SilenceTheEfCommandLogCategory_WithACategoryRuleNotAProviderRule()
    {
        // Il relay interroga il database ogni ~500 ms: senza regola produrrebbe ~2 log Information al secondo.
        Assert.Equal("Warning", AppSettings.Read("appsettings.json")
            .String("Logging", "LogLevel", "Microsoft.EntityFrameworkCore.Database.Command"));
    }

    [Fact]
    public void AppSettings_AreValidJsonAndKeepTheNatsDefault()
    {
        Assert.Equal("nats://127.0.0.1:4222", AppSettings.Read("appsettings.json").String("Nats", "Url"));
    }

    [Fact]
    public void ProjectSources_NeverEnableSensitiveLoggingOfData()
    {
        // Composta a runtime: il file del test non contiene la stringa vietata.
        var forbidden = "EnableSensitive" + "DataLogging";
        var sources = Directory.EnumerateFiles(ServicePaths.ProjectDirectory, "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .ToList();

        Assert.NotEmpty(sources);
        Assert.DoesNotContain(sources, p => File.ReadAllText(p).Contains(forbidden, StringComparison.Ordinal));
    }

    [GeneratedRegex("(secret|password|pwd|token|pem|apikey|api_key|privatekey|keys?)(:|$)", RegexOptions.IgnoreCase)]
    private static partial Regex SecretLikeName();

    [GeneratedRegex("(?:^|;)\\s*Password=([^;]*)", RegexOptions.IgnoreCase)]
    private static partial Regex PasswordInConnectionString();
}
