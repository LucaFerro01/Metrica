using System.Text.Json;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>Controlli sui file <c>appsettings*.json</c> reali del servizio (nessun container).</summary>
[Trait("Area", "Configuration")]
public sealed class ConfigurationFileTests
{
    private static readonly string ProjectDirectory = Path.Combine(
        RepositoryRoot.Path, "src", "services", "training-plan", "src", "Metrica.TrainingPlan");

    private static JsonElement Read(string fileName)
    {
        using var document = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(ProjectDirectory, fileName)),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        return document.RootElement.Clone();
    }

    [Fact]
    public void AppSettings_BindKestrelOnlyToLoopbackOnPort5085_AndPointToNats()
    {
        var settings = Read("appsettings.json");

        var endpoint = Assert.Single(settings.GetProperty("Kestrel").GetProperty("Endpoints").EnumerateObject());
        Assert.Equal("http://127.0.0.1:5085", endpoint.Value.GetProperty("Url").GetString());
        Assert.Equal("nats://127.0.0.1:4222", settings.GetProperty("Nats").GetProperty("Url").GetString());
        Assert.False(settings.TryGetProperty("Urls", out _), "La chiave 'Urls' e' vietata, vale Kestrel:Endpoints.");
    }

    [Fact]
    public void NoSecretOutsideDevelopment_AndDevelopmentOnlyTrustsLocalIdentity()
    {
        Assert.False(Read("appsettings.json").TryGetProperty("ConnectionStrings", out _), "Nessuna stringa di connessione fuori da Development.");

        var development = Read("appsettings.Development.json");
        Assert.False(development.TryGetProperty("Dev", out _), "Nessuna identita' fissa (Dev:UserId) nei file.");
        Assert.Equal("http://localhost:5173/api/identity", development.GetProperty("Auth").GetProperty("Issuer").GetString());
        Assert.Equal("http://127.0.0.1:5083", development.GetProperty("Auth").GetProperty("BackchannelAddress").GetString());
    }

    /// <summary>
    /// Le categorie di EF i cui messaggi di errore riportano il testo dell'errore del database sono spente: <c>Update</c> e <c>Query</c> a
    /// <c>None</c>; <c>Database.Command</c> resta a <c>Warning</c> (niente testo dei comandi a Information). Come in analytics.
    /// </summary>
    [Fact]
    public void AppSettings_SilenceTheEfCategoriesThatCarryDatabaseErrorText()
    {
        var levels = Read("appsettings.json").GetProperty("Logging").GetProperty("LogLevel");

        Assert.Equal("Warning", levels.GetProperty("Microsoft.EntityFrameworkCore.Database.Command").GetString());
        Assert.Equal("None", levels.GetProperty("Microsoft.EntityFrameworkCore.Update").GetString());
        Assert.Equal("None", levels.GetProperty("Microsoft.EntityFrameworkCore.Query").GetString());
    }
}
