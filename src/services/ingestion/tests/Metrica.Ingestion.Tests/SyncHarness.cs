using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Metrica.Ingestion.Jobs;
using Metrica.TestInfrastructure;

namespace Metrica.Ingestion.Tests;

/// <summary>
/// Servizi della coda dei lavori e del limitatore su un <c>ServiceProvider</c> di prova (senza host web) sul database condiviso,
/// con orologio manuale. Ogni ambito ha il proprio <c>IngestionDbContext</c> e quindi la propria connessione: due ambiti si
/// comportano come due worker distinti.
/// </summary>
internal sealed class SyncHarness : IAsyncDisposable
{
    private readonly ServiceProvider _provider;

    private SyncHarness(ServiceProvider provider, ManualTimeProvider clock)
    {
        _provider = provider;
        Clock = clock;
    }

    public ManualTimeProvider Clock { get; }

    public IServiceProvider Services => _provider;

    /// <summary>Crea i servizi, applica le migrazioni e (salvo <paramref name="reset"/> falso) svuota coda e limitatore.</summary>
    public static async Task<SyncHarness> CreateAsync(
        TimescaleFixture db,
        IReadOnlyDictionary<string, string?>? settings = null,
        Action<IServiceCollection>? configure = null,
        ILoggerProvider? logs = null,
        bool reset = true,
        DateTimeOffset? start = null)
    {
        var clock = new ManualTimeProvider(start ?? new DateTimeOffset(2026, 3, 10, 10, 7, 30, TimeSpan.Zero));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings ?? new Dictionary<string, string?>())
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<TimeProvider>(clock);
        services.AddLogging(logging =>
        {
            logging.ClearProviders();
            logging.SetMinimumLevel(LogLevel.Trace);
            if (logs is not null)
            {
                logging.AddProvider(logs);
            }
        });
        services.AddDbContext<IngestionDbContext>(options => IngestionDbContext.Configure(options, db.ConnectionStringFor("ingestion")));
        services.AddSyncJobs();
        configure?.Invoke(services);

        var provider = services.BuildServiceProvider(validateScopes: true);
        var harness = new SyncHarness(provider, clock);

        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IngestionDbContext>();
        context.MigrateUnderLock();
        if (reset)
        {
            await context.Database.ExecuteSqlRawAsync("TRUNCATE ingestion.sync_jobs, ingestion.strava_rate_usage");
        }

        return harness;
    }

    public static IReadOnlyDictionary<string, string?> Settings(params (string Key, string Value)[] values) =>
        values.ToDictionary(v => v.Key, v => (string?)v.Value);

    public AsyncServiceScope NewScope() => _provider.CreateAsyncScope();

    public ValueTask DisposeAsync() => _provider.DisposeAsync();
}

internal static class SyncHarnessExtensions
{
    public static SyncJobQueue Queue(this AsyncServiceScope scope) => scope.ServiceProvider.GetRequiredService<SyncJobQueue>();

    public static StravaRateLimiter Limiter(this AsyncServiceScope scope) => scope.ServiceProvider.GetRequiredService<StravaRateLimiter>();

    /// <summary>Riga del lavoro letta con una connessione nuova (non tracciata): lo stato vero del database.</summary>
    public static async Task<SyncJob> JobAsync(this SyncHarness harness, Guid id)
    {
        await using var scope = harness.NewScope();
        var context = scope.ServiceProvider.GetRequiredService<IngestionDbContext>();
        return await context.SyncJobs.AsNoTracking().SingleAsync(j => j.Id == id);
    }

    public static async Task<List<SyncJob>> AllJobsAsync(this SyncHarness harness)
    {
        await using var scope = harness.NewScope();
        var context = scope.ServiceProvider.GetRequiredService<IngestionDbContext>();
        return await context.SyncJobs.AsNoTracking().ToListAsync();
    }
}
