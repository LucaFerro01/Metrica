using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Metrica.Ingestion.Strava;
using Metrica.TestInfrastructure;

namespace Metrica.Ingestion.Tests;

/// <summary>Ambiente di host finto: serve ai validatori delle opzioni, che cambiano regola fuori da Development.</summary>
internal sealed class TestHostEnvironment(string name) : IHostEnvironment
{
    public string EnvironmentName { get; set; } = name;

    public string ApplicationName { get; set; } = "Metrica.Ingestion.Tests";

    public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}

/// <summary>
/// Client di <c>identity</c> su un <c>ServiceProvider</c> di prova (senza host web e senza database), con orologio manuale e log catturati a
/// livello Trace. Le impostazioni predefinite puntano al finto <c>identity</c> e usano il suo segreto.
/// </summary>
internal sealed class IdentityRig : IAsyncDisposable, IDisposable
{
    private readonly ServiceProvider _provider;

    private IdentityRig(ServiceProvider provider, ManualTimeProvider clock, LogCapture logs)
    {
        _provider = provider;
        Clock = clock;
        Logs = logs;
    }

    public ManualTimeProvider Clock { get; }

    public LogCapture Logs { get; }

    public IServiceProvider Services => _provider;

    public IIdentityTokenClient Client => _provider.GetRequiredService<IIdentityTokenClient>();

    public static IReadOnlyDictionary<string, string?> SettingsFor(TestIdentityServer identity) => new Dictionary<string, string?>
    {
        ["Identity:InternalAddress"] = identity.BaseAddress,
        ["Identity:ClientId"] = TestIdentityServer.ClientId,
        ["Identity:ClientSecret"] = identity.ClientSecret,
    };

    public static IdentityRig Create(
        IReadOnlyDictionary<string, string?>? settings = null,
        string environment = "Development",
        DateTimeOffset? start = null)
    {
        var clock = new ManualTimeProvider(start ?? new DateTimeOffset(2026, 3, 10, 10, 7, 30, TimeSpan.Zero));
        var logs = new LogCapture();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings ?? new Dictionary<string, string?>()).Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new TestHostEnvironment(environment));
        services.AddSingleton<TimeProvider>(clock);
        services.AddLogging(logging =>
        {
            logging.ClearProviders();
            logging.SetMinimumLevel(LogLevel.Trace);
            logging.AddProvider(logs);
        });
        services.AddStravaClients();
        return new IdentityRig(services.BuildServiceProvider(validateScopes: true), clock, logs);
    }

    public void Dispose() => _provider.Dispose();

    public ValueTask DisposeAsync() => _provider.DisposeAsync();
}

/// <summary>Cio' che i test di privacy cercano nei log e nelle eccezioni: valori sensibili noti, mai ammessi.</summary>
internal static class LeakCheck
{
    /// <summary>Elementi che non devono comparire in alcun log dei client (indirizzi, query, intestazioni, corpi di errore).</summary>
    public static readonly string[] Forbidden =
    [
        "http://", "https://", "127.0.0.1", "localhost", "?", "before=", "per_page", "page=", "key_by_type", "include_all_efforts", "keys=",
        "Bearer", "Authorization", "authorization", "access_token", "client_secret", "grant_type",
        "Rate Limit Exceeded", "Record Not Found", "SEGRETO-DEL-REDIRECT", "non json",
        "urn:metrica:problem", "Testo fisso",
    ];

    /// <summary>Nessun valore sensibile in alcun log (di qualunque categoria) ne' in alcuna eccezione.</summary>
    public static void AssertNoSecrets(IEnumerable<string> texts, IEnumerable<string> secrets, string where)
    {
        var known = secrets.Where(s => !string.IsNullOrEmpty(s)).ToList();
        foreach (var text in texts)
        {
            foreach (var secret in known)
            {
                Assert.False(text.Contains(secret, StringComparison.OrdinalIgnoreCase), $"{where}: un valore sensibile compare in un log o in un'eccezione.");
            }
        }
    }

    /// <summary>Nessun indirizzo, query, intestazione o corpo di errore nei log del CLIENT (categoria <c>Metrica.Ingestion.Strava.*</c>) ne' nelle sue eccezioni.</summary>
    public static void AssertNoRequestDetails(LogCapture logs, IEnumerable<Exception> errors, string where)
    {
        var texts = logs.Entries.Where(e => e.Category.StartsWith("Metrica.Ingestion.Strava.", StringComparison.Ordinal)).Select(e => e.Text)
            .Concat(errors.Select(e => e.Message))
            .ToList();
        Assert.NotEmpty(texts);
        foreach (var text in texts)
        {
            foreach (var forbidden in Forbidden)
            {
                Assert.False(text.Contains(forbidden, StringComparison.Ordinal), $"{where}: '{forbidden}' compare in un log o in un'eccezione: {text}");
            }
        }
    }
}
