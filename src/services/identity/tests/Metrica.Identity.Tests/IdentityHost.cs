using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// L'host reale di <c>Metrica.Identity</c> (<c>Program</c>) in processo, con stringa di connessione e URL di NATS dei
/// contenitori di prova. La configurazione si sovrascrive con valori in memoria letti alla prima risoluzione dei servizi.
/// Ogni host riceve una chiave di cifratura effimera e un archivio delle chiavi di sviluppo in una cartella temporanea:
/// nessun test scrive nella cartella reale dello sviluppatore.
/// </summary>
internal sealed class IdentityHost(
    string environment,
    string? connectionString,
    string natsUrl,
    IReadOnlyDictionary<string, string?>? extra = null,
    DevelopmentKeyStore? keyStore = null,
    bool withTokenKey = true,
    bool withRemoteInfoEndpoint = false,
    bool realKeyStore = false,
    Action<IServiceCollection>? configureServices = null,
    ILoggerProvider? logProvider = null,
    bool withOidcKeys = true) : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["Nats:Url"] = natsUrl,
                ["Outbox:PollIntervalMs"] = "50",
                ["Outbox:PublishTimeoutSeconds"] = "5",
            };
            if (connectionString is not null)
            {
                settings["ConnectionStrings:Identity"] = connectionString;
            }

            if (withTokenKey)
            {
                settings["Identity:TokenEncryption:CurrentKeyId"] = TestKeys.DefaultKeyId;
                settings[$"Identity:TokenEncryption:Keys:{TestKeys.DefaultKeyId}"] = TestKeys.NewKeyBase64();
            }

            // Server OIDC (T06): issuer, client del gateway e chiavi RSA effimere (diverse a ogni host). Fuori da Development gli
            // URI devono essere https. Un test puo' sovrascrivere ogni valore con `extra`.
            var development = environment == "Development";
            settings[OidcTestValues.IssuerKey] = development ? OidcTestValues.Issuer : OidcTestValues.ProductionIssuer;
            settings["Identity:Gateway:ClientSecret"] = OidcTestValues.ClientSecret;
            settings["Identity:Gateway:RedirectUris:0"] = development ? OidcTestValues.RedirectUri : OidcTestValues.ProductionRedirectUri;
            settings["Identity:Gateway:PostLogoutRedirectUris:0"] = development ? OidcTestValues.PostLogoutUri : OidcTestValues.ProductionPostLogoutUri;
            if (withOidcKeys)
            {
                settings["Identity:SigningKeyPem"] = OidcTestValues.SigningPemValue;
                settings["Identity:EncryptionKeyPem"] = OidcTestValues.EncryptionPemValue;
            }

            foreach (var (key, value) in extra ?? new Dictionary<string, string?>())
            {
                settings[key] = value;
            }

            configuration.AddInMemoryCollection(settings);
        });
        builder.ConfigureLogging(logging =>
        {
            logging.ClearProviders();
            if (logProvider is not null)
            {
                // Cattura a livello Trace: i controlli sulla privacy vedono anche cio' che la configurazione di
                // produzione non emette di norma (le regole del servizio per categoria restano in vigore).
                logging.SetMinimumLevel(LogLevel.Trace);
                logging.AddProvider(logProvider);
            }
        });
        builder.ConfigureTestServices(services =>
        {
            // L'ultima registrazione vince: sostituisce l'archivio reale (cartella dell'utente) con uno di prova.
            if (!realKeyStore)
            {
                services.AddSingleton(keyStore ?? new DevelopmentKeyStore(TempDirectory.NewPath()));
            }

            if (withRemoteInfoEndpoint)
            {
                services.AddTransient<IStartupFilter, RemoteInfoStartupFilter>();
            }

            configureServices?.Invoke(services);
        });
    }

    /// <summary>Host in <c>Development</c> sul database condiviso come ruolo <c>identity_svc</c> (le migrazioni si applicano all'avvio).</summary>
    public static IdentityHost Development(
        TimescaleFixture db,
        NatsFixture nats,
        IReadOnlyDictionary<string, string?>? extra = null,
        DevelopmentKeyStore? keyStore = null,
        bool withTokenKey = true,
        bool withRemoteInfoEndpoint = false,
        bool realKeyStore = false,
        Action<IServiceCollection>? configureServices = null,
        ILoggerProvider? logProvider = null,
        bool withOidcKeys = true) =>
        new("Development", db.ConnectionStringFor("identity"), nats.Url, extra, keyStore, withTokenKey, withRemoteInfoEndpoint, realKeyStore, configureServices, logProvider, withOidcKeys);

    /// <summary>Avvia l'host (i servizi si risolvono alla prima richiesta o a <c>Services</c>) e restituisce un client.</summary>
    public HttpClient Start()
    {
        StartWithRetry();
        return CreateClient();
    }

    /// <summary>
    /// Avvia il server. Quando l'avvio fallisce (configurazione errata) <c>DeferredHostBuilder.DeferredHost.StartAsync</c> di
    /// Mvc.Testing e' in corsa con la chiusura dell'host: se il fallimento arriva prima che legga i servizi, al posto
    /// dell'errore dell'applicazione lancia <see cref="ObjectDisposedException"/> su <c>IServiceProvider</c> (osservato in CI su Linux
    /// con piu' suite in parallelo, mai in locale). Quel caso non dice nulla sull'applicazione: si riprova con un host nuovo,
    /// cosi' il test vede l'errore vero. Un avvio che riesce, o che fallisce con un altro errore, non e' toccato.
    /// </summary>
    private void StartWithRetry()
    {
        const int attempts = 10;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                _ = Services;
                return;
            }
            catch (ObjectDisposedException ex) when (attempt < attempts && ex.ObjectName == "IServiceProvider")
            {
                Thread.Sleep(20 * attempt);
            }
        }
    }
}

/// <summary>
/// Endpoint di prova che riporta quello che l'host vede dopo <c>UseForwardedHeaders</c>: indirizzo del chiamante e schema.
/// Si aggiunge dopo la pipeline del servizio (come gli endpoint di prova degli altri servizi).
/// </summary>
internal sealed class RemoteInfoStartupFilter : IStartupFilter
{
    public const string Path = "/__t04/remote";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        next(app);
        app.UseRouting();
        app.UseEndpoints(endpoints => endpoints.MapGet(Path, (HttpContext context) =>
            $"{context.Connection.RemoteIpAddress}|{context.Request.Scheme}|{context.Request.Host}"));
    };
}

/// <summary>
/// Database vuoto dedicato al test, con il solo schema <c>identity</c> posseduto da <c>identity_svc</c> (come lo script
/// di init): permette di verificare avvii su uno schema pulito senza toccare il database condiviso.
/// </summary>
internal sealed class TemporaryDatabase : IAsyncDisposable
{
    private readonly TimescaleFixture _fixture;

    private TemporaryDatabase(TimescaleFixture fixture, string name)
    {
        _fixture = fixture;
        Name = name;
    }

    public string Name { get; }

    /// <summary>Connessione del superutente al database temporaneo.</summary>
    public string AdminConnectionString => WithDatabase(_fixture.AdminConnectionString);

    /// <summary>Connessione come <c>identity_svc</c> al database temporaneo.</summary>
    public string ServiceConnectionString => WithDatabase(_fixture.ConnectionStringFor("identity"));

    public static async Task<TemporaryDatabase> CreateAsync(TimescaleFixture fixture)
    {
        var database = new TemporaryDatabase(fixture, $"t04_{Guid.NewGuid():N}");
        await RunAsync(fixture.AdminConnectionString, $"CREATE DATABASE {database.Name}");
        await RunAsync(database.AdminConnectionString, "CREATE SCHEMA identity AUTHORIZATION identity_svc");
        return database;
    }

    public Task ExecuteOnMaintenanceAsync(string sql) => RunAsync(_fixture.AdminConnectionString, sql);

    public async Task<long> CountTablesAsync(string schema)
    {
        await using var connection = new NpgsqlConnection(AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM information_schema.tables WHERE table_schema = @schema", connection);
        command.Parameters.AddWithValue("schema", schema);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public async Task<long> CountMigrationsAsync()
    {
        await using var connection = new NpgsqlConnection(AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM identity.\"__EFMigrationsHistory\"", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public async ValueTask DisposeAsync() =>
        await RunAsync(_fixture.AdminConnectionString, $"DROP DATABASE IF EXISTS {Name} WITH (FORCE)");

    private string WithDatabase(string connectionString) =>
        new NpgsqlConnectionStringBuilder(connectionString) { Database = Name }.ConnectionString;

    private static async Task RunAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}

/// <summary>Attese con polling e timeout (mai attese fisse lunghe).</summary>
internal static class Eventually
{
    public static async Task AssertAsync(Func<Task<bool>> condition, TimeSpan timeout, string description)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.True(await condition(), $"Condizione non raggiunta entro {timeout.TotalSeconds:0.#} s: {description}");
    }
}

/// <summary>Posizione dei file del servizio nel repository (i test leggono i file di configurazione reali).</summary>
internal static class ServicePaths
{
    public static string ProjectDirectory { get; } = Path.Combine(
        RepositoryRoot.Path, "src", "services", "identity", "src", "Metrica.Identity");

    public static IReadOnlyList<string> AppSettingsFiles() =>
        Directory.GetFiles(ProjectDirectory, "appsettings*.json", SearchOption.TopDirectoryOnly);
}
