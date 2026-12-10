using System.Text.Json;
using Metrica.TestInfrastructure;

namespace Metrica.Analytics.Tests;

/// <summary>Controlli sui file <c>appsettings*.json</c> reali del servizio (nessun container).</summary>
[Trait("Category", "Host")]
public sealed class ConfigurationFileTests
{
    private static readonly string ProjectDirectory = Path.Combine(
        RepositoryRoot.Path, "src", "services", "analytics", "src", "Metrica.Analytics");

    private static JsonElement Read(string fileName)
    {
        using var document = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(ProjectDirectory, fileName)),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        return document.RootElement.Clone();
    }

    [Fact]
    public void AppSettings_BindKestrelOnlyToLoopbackOnPort5084_AndPointToNats()
    {
        var settings = Read("appsettings.json");

        var endpoint = Assert.Single(settings.GetProperty("Kestrel").GetProperty("Endpoints").EnumerateObject());
        Assert.Equal("http://127.0.0.1:5084", endpoint.Value.GetProperty("Url").GetString());
        Assert.Equal("nats://127.0.0.1:4222", settings.GetProperty("Nats").GetProperty("Url").GetString());
        Assert.False(settings.TryGetProperty("Urls", out _), "La chiave 'Urls' e' vietata, vale Kestrel:Endpoints.");
    }

    [Fact]
    public void NoSecretOutsideDevelopment_AndDevelopmentUsesTheServiceRoleWithADevOnlyPassword()
    {
        Assert.False(Read("appsettings.json").TryGetProperty("ConnectionStrings", out _), "Nessuna stringa di connessione fuori da Development.");

        var development = Read("appsettings.Development.json");
        var connection = development.GetProperty("ConnectionStrings").GetProperty("Analytics").GetString()!;
        Assert.Contains("Username=analytics_svc;", connection);
        Assert.Contains("Password=dev_only_analytics", connection);
        Assert.False(development.TryGetProperty("Dev", out _), "Nessuna identita' fissa (Dev:UserId) nei file.");
        Assert.Equal("http://127.0.0.1:5083", development.GetProperty("Auth").GetProperty("BackchannelAddress").GetString());
    }

    /// <summary>
    /// Analytics T16: le categorie di EF i cui messaggi di errore riportano il testo dell'errore del database sono spente in produzione:
    /// <c>Update</c> (salvataggio fallito) e <c>Query</c> (lettura fallita) a <c>None</c>. <c>Database.Command</c> resta a <c>Warning</c>
    /// (niente testo dei comandi a Information; l'errore del comando non porta i valori, lo prova lo scenario end-to-end
    /// <c>Ac022_ADatabaseErrorThatCarriesTheValuesInItsMessage...</c>).
    /// </summary>
    /// <remarks>
    /// Difesa IN PROFONDITA': Npgsql di default non mette i valori nei messaggi (il DETAIL di PostgreSQL non e' incluso), quindi il leak provato
    /// dallo scenario e' il caso peggiore (un errore che riporta i valori nel testo). Residuo NON coperto, da riportare nell'ADR e da non
    /// modificare qui: <c>Microsoft.EntityFrameworkCore.Database.Transaction</c> e <c>Database.Connection</c> restano a Warning, e le stesse
    /// categorie (<c>Update</c>, <c>Query</c>) non sono filtrate in activities, ingestion e identity.
    /// </remarks>
    [Fact]
    public void AppSettings_SilenceTheEfCategoriesThatCarryDatabaseErrorText()
    {
        var levels = Read("appsettings.json").GetProperty("Logging").GetProperty("LogLevel");

        Assert.Equal("Warning", levels.GetProperty("Microsoft.EntityFrameworkCore.Database.Command").GetString());
        Assert.Equal("None", levels.GetProperty("Microsoft.EntityFrameworkCore.Update").GetString());
        Assert.Equal("None", levels.GetProperty("Microsoft.EntityFrameworkCore.Query").GetString());
    }
}
