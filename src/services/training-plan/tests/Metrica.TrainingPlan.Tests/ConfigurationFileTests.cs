using System.Text.Json;
using Metrica.TestInfrastructure;
using Metrica.Messaging;
using Microsoft.Extensions.Configuration;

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

    private static IConfiguration FileWith(params (string Key, string? Value)[] overrides) =>
        new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(ProjectDirectory, "appsettings.json"))
            .AddInMemoryCollection(overrides.ToDictionary(o => o.Key, o => o.Value))
            .Build();

    private static ConsumerOptions ConsumerOptionsOf(string section, IConfiguration configuration) => section switch
    {
        "Consumers:ActivityStored" => ActivityStoredConsumer.CreateOptions(configuration),
        "Consumers:ActivityUpdated" => ActivityUpdatedConsumer.CreateOptions(configuration),
        "Consumers:ActivityRemoved" => ActivityRemovedConsumer.CreateOptions(configuration),
        _ => throw new ArgumentOutOfRangeException(nameof(section)),
    };

    public static IEnumerable<object[]> ConsumerSections =>
    [
        ["Consumers:ActivityStored"],
        ["Consumers:ActivityUpdated"],
        ["Consumers:ActivityRemoved"],
    ];

    /// <summary>I file reali dichiarano le tre sezioni dei consumatori e le opzioni dei piani, e il valore dichiarato e' valido (nessuna chiave sconosciuta).</summary>
    [Fact]
    public void AppSettings_DeclareTheConsumerSectionsAndThePlanOptions_WithValidValues()
    {
        var file = Read("appsettings.json");
        var consumers = file.GetProperty("Consumers");
        Assert.Equal(["ActivityRemoved", "ActivityStored", "ActivityUpdated"], consumers.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["SummariesDeadlineSeconds"], file.GetProperty("Plans").EnumerateObject().Select(p => p.Name));

        var configuration = FileWith();
        foreach (var section in new[] { "Consumers:ActivityStored", "Consumers:ActivityUpdated", "Consumers:ActivityRemoved" })
        {
            Assert.Equal(TimeSpan.FromSeconds(120), ConsumerOptionsOf(section, configuration).AckWait);
        }

        var plans = configuration.GetSection(PlanComparisonOptions.SectionName).Get<PlanComparisonOptions>()!;
        Assert.Equal(20, plans.SummariesDeadlineSeconds);
        Assert.True(new PlanComparisonOptionsValidator().Validate(null, plans).Succeeded);
    }

    [Theory]
    [MemberData(nameof(ConsumerSections))]
    public void TheConsumerSections_RejectUnknownKeysAndInvalidValues_NamingTheKey_OnTheRealFile(string section)
    {
        var typo = Assert.Throws<InvalidOperationException>(() => ConsumerOptionsOf(section, FileWith(($"{section}:AckWaitSecond", "7"))));
        Assert.Contains($"{section}:AckWaitSecond", typo.Message, StringComparison.Ordinal);

        foreach (var (key, value) in new[] { ("MaxDeliver", "0"), ("MaxDeliver", "-3"), ("MaxDeliver", "abc"), ("AckWaitSeconds", "0"), ("AckWaitSeconds", "-1"), ("AckWaitSeconds", "abc") })
        {
            var error = Assert.ThrowsAny<Exception>(() => ConsumerOptionsOf(section, FileWith(($"{section}:{key}", value))));
            Assert.Contains($"{section}:{key}", error.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("301")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public void ThePlanOptions_RejectInvalidDeadlines_NamingTheKey(string value)
    {
        var options = new PlanComparisonOptions { SummariesDeadlineSeconds = double.Parse(value, System.Globalization.CultureInfo.InvariantCulture) };

        var result = new PlanComparisonOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains("Plans:SummariesDeadlineSeconds", result.FailureMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0.5")]
    [InlineData("20")]
    [InlineData("300")]
    public void ThePlanOptions_AcceptDeadlinesUpTo300Seconds(string value) =>
        Assert.True(new PlanComparisonOptionsValidator().Validate(
            null, new PlanComparisonOptions { SummariesDeadlineSeconds = double.Parse(value, System.Globalization.CultureInfo.InvariantCulture) }).Succeeded);

    [Theory]
    [InlineData("Analytics:InternalAddress", "non-un-indirizzo")]
    [InlineData("Analytics:InternalAddress", "ftp://127.0.0.1:5084")]
    [InlineData("Analytics:TimeoutSeconds", "0")]
    [InlineData("Analytics:TimeoutSeconds", "-2")]
    public void TheAnalyticsOptions_RejectInvalidValues_NamingTheKey(string key, string value)
    {
        var options = FileWith().GetSection(AnalyticsOptions.SectionName).Get<AnalyticsOptions>()!;
        if (key.EndsWith("InternalAddress", StringComparison.Ordinal))
        {
            options.InternalAddress = value;
        }
        else
        {
            options.TimeoutSeconds = double.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
        }

        var result = new AnalyticsOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains(key, result.FailureMessage, StringComparison.Ordinal);
    }
}

/// <summary>
/// L'avvio dell'host reale con configurazioni sbagliate (REQ-041): chiavi sconosciute e valori non validi di <c>Plans</c>, <c>Analytics</c> e <c>Consumers</c> fanno FALLIRE
/// l'avvio (<c>ValidateOnStart</c>), con un messaggio che nomina la chiave e mai il valore.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Configuration")]
public sealed class ConfigurationStartupTests(TimescaleFixture db)
{
    public static IEnumerable<object[]> BadSettings =>
    [
        ["Plans:SummariesDeadlineSeconds", "0"],
        ["Plans:SummariesDeadlineSeconds", "-5"],
        ["Plans:SummariesDeadlineSeconds", "301"],
        ["Plans:SummariesDeadlineSeconds", "abc"],
        ["Plans:SummariesDeadlineSecond", "20"],
        ["Plans:Unknown", "1"],
        ["Analytics:TimeoutSeconds", "0"],
        ["Analytics:TimeoutSecond", "5"],
        ["Analytics:InternalAddress", "non-un-indirizzo"],
    ];

    [Theory]
    [MemberData(nameof(BadSettings))]
    public async Task AnInvalidOrUnknownSetting_FailsTheStartup_NamingTheKey(string key, string value)
    {
        var settings = new Dictionary<string, string?> { [key] = value };

        var error = await Record.ExceptionAsync(async () =>
        {
            await using var rig = await TemplateRig.StartAsync(db, extraSettings: settings);
        });

        Assert.NotNull(error);
        var text = Flatten(error);
        // Valore non valido: il messaggio nomina la chiave intera. Chiave sconosciuta: il binder di .NET nomina la chiave senza la sezione.
        var isUnknown = key is "Plans:Unknown" or "Plans:SummariesDeadlineSecond" or "Analytics:TimeoutSecond";
        Assert.Contains(isUnknown ? key[(key.IndexOf(':', StringComparison.Ordinal) + 1)..] : key, text, StringComparison.Ordinal);
        Assert.DoesNotContain($"={value}", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheDefaultSettings_StartTheHost()
    {
        await using var rig = await TemplateRig.StartAsync(db, extraSettings: new Dictionary<string, string?> { ["Plans:SummariesDeadlineSeconds"] = "300" });

        Assert.Equal(200, (await rig.GetAsync(Guid.NewGuid(), "/plans")).Code);
    }

    private static string Flatten(Exception error)
    {
        var parts = new List<string>();
        for (var e = error; e is not null; e = e.InnerException!)
        {
            parts.Add(e.Message);
            if (e.InnerException is null)
            {
                break;
            }
        }

        return string.Join(" | ", parts);
    }
}
