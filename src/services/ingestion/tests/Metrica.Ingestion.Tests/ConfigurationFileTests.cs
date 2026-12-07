using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Metrica.Ingestion.Jobs;
using Metrica.Ingestion.Strava;

namespace Metrica.Ingestion.Tests;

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
}

/// <summary>
/// Controlli sui file di configurazione del servizio: solo loopback (DEC-009), nessun segreto fuori da Development
/// (REQ-021) e nessuna regola di log che riattivi il log della query string (REQ-034). Non avviano container.
/// </summary>
[Trait("Category", "Persistence")]
public sealed class ConfigurationFileTests
{
    [Fact]
    public void AppSettings_BindKestrelOnlyToLoopbackOnPort5081()
    {
        var settings = AppSettings.Read("appsettings.json");

        Assert.True(settings.TryGet(out var endpoints, "Kestrel", "Endpoints"));
        var endpoint = Assert.Single(endpoints.EnumerateObject());
        Assert.Equal("http://127.0.0.1:5081", settings.String("Kestrel", "Endpoints", endpoint.Name, "Url"));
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
    public void LaunchSettings_IfPresent_DefineNoUrlAndNoWildcardBinding()
    {
        var path = Path.Combine(ServicePaths.ProjectDirectory, "Properties", "launchSettings.json");
        if (!File.Exists(path))
        {
            return;
        }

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
    public void ConnectionStrings_ExistOnlyInTheDevelopmentFile()
    {
        foreach (var file in ServicePaths.AppSettingsFiles())
        {
            var name = Path.GetFileName(file);
            var settings = AppSettings.Read(name);

            if (name == "appsettings.Development.json")
            {
                Assert.True(settings.TryGet(out _, "ConnectionStrings", "Ingestion"));
            }
            else
            {
                Assert.False(settings.TryGet(out _, "ConnectionStrings"), $"{name}: nessuna stringa di connessione fuori da Development.");
            }
        }
    }

    [Fact]
    public void DevelopmentFile_HasNoFixedUserId_AndHasTheAuthSectionOfTheTokenIssuer()
    {
        // DEC-008: l'identita' fissa non e' piu' nei file (si accende solo con Dev:UserId esplicito, per esempio da
        // scripts/dev.ps1 o dai test con UseSetting); i file portano la sezione Auth per validare i token di identity.
        foreach (var file in ServicePaths.AppSettingsFiles())
        {
            var name = Path.GetFileName(file);
            Assert.False(AppSettings.Read(name).TryGet(out _, "Dev"), $"{name}: Dev:UserId non va in nessun file di configurazione.");
        }

        var development = AppSettings.Read("appsettings.Development.json");
        Assert.Equal("http://localhost:5173/api/identity", development.String("Auth", "Issuer"));
        Assert.Equal("http://127.0.0.1:5083", development.String("Auth", "BackchannelAddress"));
        Assert.False(AppSettings.Read("appsettings.json").TryGet(out _, "Auth"), "Auth ha indirizzi di sviluppo: sta solo nel file di Development.");

        // La sezione deve essere accettata dalla validazione vera del servizio (chiavi note, URI validi).
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(ServicePaths.ProjectDirectory, "appsettings.Development.json"))
            .Build();
        var auth = Metrica.ServiceDefaults.AuthOptions.Load(configuration, development: true);
        Assert.NotNull(auth);
        Assert.Equal(development.String("Auth", "Issuer"), auth.Issuer);
        Assert.Equal(development.String("Auth", "BackchannelAddress"), auth.BackchannelAddress);
    }

    [Fact]
    public void IdentityClientSettings_AreInternalAndDevOnly_TheSecretMatchesIdentitysDevelopmentValue()
    {
        // T08, REQ-027: il segreto del client di servizio non e' in nessun file tranne il valore `dev_only_*` di Development, che e' quello
        // con cui `identity` registra `metrica-ingestion`; l'indirizzo e' quello INTERNO di identity (5083), non il gateway.
        foreach (var file in ServicePaths.AppSettingsFiles())
        {
            var name = Path.GetFileName(file);
            var settings = AppSettings.Read(name);
            if (name == "appsettings.Development.json")
            {
                continue;
            }

            Assert.False(settings.TryGet(out _, "Identity", "ClientSecret"), $"{name}: Identity:ClientSecret sta solo in user-secrets, nell'ambiente o nel valore dev_only_* di Development.");
            Assert.False(settings.TryGet(out _, "Identity"), $"{name}: la sezione Identity e' solo di Development.");
        }

        var development = AppSettings.Read("appsettings.Development.json");
        Assert.Equal("http://127.0.0.1:5083", development.String("Identity", "InternalAddress"));
        var secret = development.String("Identity", "ClientSecret");
        Assert.StartsWith("dev_only_", secret, StringComparison.Ordinal);

        using var identity = JsonDocument.Parse(File.ReadAllText(Path.Combine(
            Metrica.TestInfrastructure.RepositoryRoot.Path, "src", "services", "identity", "src", "Metrica.Identity", "appsettings.Development.json")));
        Assert.Equal(secret, identity.RootElement.GetProperty("Identity").GetProperty("Clients").GetProperty("Ingestion").GetProperty("ClientSecret").GetString());
    }

    [Fact]
    public void TheProjectHasAUserSecretsId_SoTheSecretCanLiveInUserSecrets()
    {
        var csproj = File.ReadAllText(Path.Combine(ServicePaths.ProjectDirectory, "Metrica.Ingestion.csproj"));

        Assert.Matches("<UserSecretsId>[^<]+</UserSecretsId>", csproj);
    }

    [Fact]
    public void DevelopmentFile_IdentityAndStravaSections_AreAcceptedByTheRealValidation()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(ServicePaths.ProjectDirectory, "appsettings.Development.json"))
            .Build();
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<Microsoft.Extensions.Hosting.IHostEnvironment>(new TestHostEnvironment("Development"));
        services.AddSyncJobs();
        services.AddStravaClients();
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<IdentityClientOptions>>().Value;

        Assert.Equal("http://127.0.0.1:5083", options.InternalAddress);
        Assert.Equal("metrica-ingestion", options.ClientId);
    }

    [Fact]
    public void AppSettings_HaveNoProviderSpecificLogLevelRules_AndNoLowerHostingDiagnosticsLevel()
    {
        // REQ-034: AddServiceDefaults filtra Microsoft.AspNetCore.Hosting.Diagnostics a Warning (log di path e query string).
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
                    $"{name}: Logging:{provider.Name}:LogLevel e' vietato (REQ-034).");
            }

            foreach (var level in AllLogLevelSections(logging))
            {
                foreach (var rule in level.EnumerateObject().Where(r => r.Name.StartsWith("Microsoft.AspNetCore.Hosting.Diagnostics", StringComparison.Ordinal)))
                {
                    Assert.True(
                        rule.Value.ValueKind == JsonValueKind.String
                        && Enum.TryParse<Microsoft.Extensions.Logging.LogLevel>(rule.Value.GetString(), out var parsed)
                        && parsed >= Microsoft.Extensions.Logging.LogLevel.Warning,
                        $"{name}: Microsoft.AspNetCore.Hosting.Diagnostics deve restare almeno Warning (REQ-034).");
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
        var settings = AppSettings.Read("appsettings.json");

        Assert.Equal("nats://127.0.0.1:4222", settings.String("Nats", "Url"));
    }

    [Fact]
    public void ProjectSources_NeverEnableSensitiveLoggingOfData()
    {
        // Composta a runtime: il file del test non contiene la stringa vietata (REQ-034).
        var forbidden = "EnableSensitive" + "DataLogging";
        var sources = Directory.EnumerateFiles(ServicePaths.ProjectDirectory, "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .ToList();

        Assert.NotEmpty(sources);
        Assert.DoesNotContain(sources, p => File.ReadAllText(p).Contains(forbidden, StringComparison.Ordinal));
    }

    private static IEnumerable<JsonElement> AllLogLevelSections(JsonElement logging)
    {
        if (logging.TryGetProperty("LogLevel", out var common) && common.ValueKind == JsonValueKind.Object)
        {
            yield return common;
        }

        foreach (var provider in logging.EnumerateObject().Where(p => p.Name != "LogLevel" && p.Value.ValueKind == JsonValueKind.Object))
        {
            if (provider.Value.TryGetProperty("LogLevel", out var level) && level.ValueKind == JsonValueKind.Object)
            {
                yield return level;
            }
        }
    }
}
