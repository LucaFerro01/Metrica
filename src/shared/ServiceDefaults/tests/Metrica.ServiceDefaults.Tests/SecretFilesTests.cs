using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.KeyPerFile;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Metrica.ServiceDefaults.Tests;

/// <summary>Segreti da file (REQ-013, REQ-016, REQ-022, DEC-013). Tutti i valori sono sintetici.</summary>
public sealed class SecretFilesTests : IDisposable
{
    private const string Marker = "zzsegreto-sintetico";

    private readonly string _directory = Directory.CreateTempSubdirectory("metrica-secrets-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private void Write(string name, string content) => File.WriteAllText(Path.Combine(_directory, name), content);

    private WebApplicationBuilder CreateBuilder(IDictionary<string, string?>? configuration = null, string? directory = null)
    {
        var values = new Dictionary<string, string?>(configuration ?? new Dictionary<string, string?>())
        {
            ["METRICA_SECRETS_DIR"] = directory ?? _directory,
        };
        return TestApp.CreateBuilder("Production", values);
    }

    [Fact]
    public void AddServiceDefaults_ReadsAKeyFromAFile()
    {
        Write("Strava__ClientSecret", Marker);
        var builder = CreateBuilder();

        builder.AddServiceDefaults();

        Assert.Equal(Marker, builder.Configuration["Strava:ClientSecret"]);
    }

    [Fact]
    public void DoubleUnderscore_SeparatesSections()
    {
        Write("Identity__TokenEncryption__Keys__k1", Marker);
        var configuration = new ConfigurationManager { ["METRICA_SECRETS_DIR"] = _directory };

        configuration.AddSecretFiles();

        Assert.Equal(Marker, configuration.GetSection("Identity:TokenEncryption:Keys")["k1"]);
    }

    [Fact]
    public void SecretFiles_PrevailOverPreviousSources()
    {
        Write("ConnectionStrings__Activities", Marker);
        var builder = CreateBuilder(new Dictionary<string, string?> { ["ConnectionStrings:Activities"] = "da-appsettings" });

        builder.AddServiceDefaults();

        Assert.Equal(Marker, builder.Configuration.GetConnectionString("Activities"));
    }

    [Fact]
    public void EmptyFile_IsIgnored_AndDoesNotHidePreviousValues()
    {
        Write("Strava__ClientId", string.Empty);
        Write("Strava__ClientSecret", string.Empty);
        Write("Strava__Other", Marker);
        var builder = CreateBuilder(new Dictionary<string, string?> { ["Strava:ClientId"] = "predefinito" });

        builder.AddServiceDefaults();

        Assert.Equal("predefinito", builder.Configuration["Strava:ClientId"]);
        Assert.Null(builder.Configuration["Strava:ClientSecret"]);
        Assert.Equal(Marker, builder.Configuration["Strava:Other"]);
    }

    [Fact]
    public void SingleTrailingNewLineOfThePlatform_IsTrimmed_InnerOnesAreKept()
    {
        // Comportamento del provider: toglie un solo Environment.NewLine finale ("\n" nei contenitori Linux).
        var pem = $"riga-uno{Environment.NewLine}riga-due";
        Write("Identity__SigningKeyPem", pem + Environment.NewLine);
        var configuration = new ConfigurationManager { ["METRICA_SECRETS_DIR"] = _directory };

        configuration.AddSecretFiles();

        Assert.Equal(pem, configuration["Identity:SigningKeyPem"]);
    }

    [Fact]
    public void SymbolicLinkToAFileWithContent_IsRead()
    {
        // Su Windows creare un collegamento richiede privilegi: il caso dei secret montati come collegamento riguarda Linux.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var target = Directory.CreateTempSubdirectory("metrica-secrets-target-");
        try
        {
            var file = Path.Combine(target.FullName, "valore");
            File.WriteAllText(file, Marker);
            File.CreateSymbolicLink(Path.Combine(_directory, "Strava__ClientId"), file);
            var empty = Path.Combine(target.FullName, "vuoto");
            File.WriteAllText(empty, string.Empty);
            File.CreateSymbolicLink(Path.Combine(_directory, "Strava__ClientSecret"), empty);
            var configuration = new ConfigurationManager
            {
                ["METRICA_SECRETS_DIR"] = _directory,
                ["Strava:ClientSecret"] = "precedente",
            };

            configuration.AddSecretFiles();

            Assert.Equal(Marker, configuration["Strava:ClientId"]);
            // Il collegamento ha una sua lunghezza, il contenuto no: conta il contenuto.
            Assert.Equal("precedente", configuration["Strava:ClientSecret"]);
        }
        finally
        {
            target.Delete(recursive: true);
        }
    }

    [Fact]
    public void RelativeDirectory_IsResolvedFromTheCurrentDirectory()
    {
        Write("Strava__ClientId", Marker);
        var configuration = new ConfigurationManager
        {
            ["METRICA_SECRETS_DIR"] = Path.GetRelativePath(Environment.CurrentDirectory, _directory),
        };

        configuration.AddSecretFiles();

        Assert.Equal(Marker, configuration["Strava:ClientId"]);
    }

    [Fact]
    public void MissingDirectory_AddsNoSource()
    {
        var configuration = new ConfigurationManager
        {
            ["METRICA_SECRETS_DIR"] = Path.Combine(_directory, "non-esiste"),
        };
        var before = ((IConfigurationBuilder)configuration).Sources.Count;

        configuration.AddSecretFiles();

        Assert.Equal(before, ((IConfigurationBuilder)configuration).Sources.Count);
    }

    [Fact]
    public void WithoutSetting_TheDefaultDirectoryIsUsedOnlyIfItExists()
    {
        var configuration = new ConfigurationManager();

        configuration.AddSecretFiles();

        Assert.Equal(
            Directory.Exists("/run/secrets"),
            ((IConfigurationBuilder)configuration).Sources.OfType<KeyPerFileConfigurationSource>().Any());
    }

    [Fact]
    public async Task SecretValues_NeverAppearInLogs()
    {
        Write("Strava__ClientSecret", Marker);
        var logs = new InMemoryLoggerProvider();
        var builder = CreateBuilder();
        builder.AddServiceDefaults();
        builder.Logging.AddProvider(logs);
        builder.Logging.SetMinimumLevel(LogLevel.Trace);

        await using var app = builder.Build();
        app.MapServiceDefaults();
        await app.StartAsync();

        Assert.Equal(Marker, app.Configuration["Strava:ClientSecret"]);
        Assert.NotEmpty(logs.Entries);
        Assert.All(logs.Entries, e => Assert.DoesNotContain(Marker, e.AllText));
    }

    [Fact]
    public void RequireConfiguration_ReturnsTheValue()
    {
        var configuration = new ConfigurationManager { ["ConnectionStrings:Activities"] = Marker };

        Assert.Equal(Marker, configuration.RequireConfiguration("ConnectionStrings:Activities"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \n")]
    public void RequireConfiguration_MissingOrEmpty_FailsNamingTheKey(string? value)
    {
        var configuration = new ConfigurationManager { ["ConnectionStrings:Activities"] = value };

        var error = Assert.Throws<InvalidOperationException>(
            () => configuration.RequireConfiguration("ConnectionStrings:Activities"));

        Assert.Contains("'ConnectionStrings:Activities'", error.Message);
    }
}
