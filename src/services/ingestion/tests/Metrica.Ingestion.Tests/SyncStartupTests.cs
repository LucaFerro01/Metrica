using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Metrica.Ingestion.Jobs;
using Metrica.TestInfrastructure;
using Npgsql;

namespace Metrica.Ingestion.Tests;

/// <summary>
/// Opzioni <c>Sync:*</c> e <c>Strava:*</c> validate all'avvio e interruttore <c>Sync:Enabled</c> sull'host reale (T07, REQ-012):
/// chiavi sconosciute e valori fuori intervallo rifiutati; senza <c>Sync:Enabled=true</c> nulla parte.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Jobs")]
public sealed class SyncStartupTests(TimescaleFixture db, NatsFixture nats)
{
    private static string AllMessages(Exception exception)
    {
        var parts = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException!)
        {
            parts.Add(current.Message);
            if (current is AggregateException aggregate)
            {
                parts.AddRange(aggregate.InnerExceptions.Select(AllMessages));
            }

            if (current.InnerException is null)
            {
                break;
            }
        }

        return string.Join(" | ", parts);
    }

    private IngestionHost HostWith(params (string Key, string Value)[] settings) =>
        IngestionHost.Development(db, nats, settings.ToDictionary(s => s.Key, s => (string?)s.Value));

    [Theory]
    [InlineData("Sync:Typo", "1")]
    [InlineData("Sync:Enabledd", "true")]
    [InlineData("Sync:Enabled:Extra", "1")]
    [InlineData("Strava:Typo", "1")]
    [InlineData("Strava:RateLimit:Typo", "1")]
    [InlineData("Strava:RateLimit:Per15Minutes:Extra", "1")]
    [InlineData("Strava:ApiBaseUrl:Extra", "1")]
    [InlineData("Strava:Webhook:Typo", "1")]
    [InlineData("Identity:Typo", "1")]
    [InlineData("Consumers:Typo", "1")]
    [InlineData("Consumers:ConnectionLinked:Typo", "1")]
    [InlineData("Consumers:ConnectionRevoked:MaxDeliver:Extra", "1")]
    [InlineData("Consumers:ConnectionRevoked:BackoffMilliseconds:11", "1")]
    [InlineData("Consumers:ActivityImported", "1")]
    [InlineData("Identity:ClientSecret:Extra", "1")]
    [InlineData("Identity:InternalAddress:Extra", "1")]
    public void UnknownKeys_AreRejectedAtStartup_NamingTheKey(string key, string value)
    {
        using var host = HostWith((key, value));

        var error = Assert.ThrowsAny<Exception>(() => host.Start());

        Assert.Contains(key, AllMessages(error), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Strava:Webhook:PathSecret:Extra")]
    [InlineData("Strava:Webhook:VerifyToken:Extra")]
    [InlineData("Strava:Webhook:SubscriptionId:Extra")]
    public void AWebhookValueWithNestedKeys_FailsAtStartup_WithoutRevealingTheValue(string key)
    {
        // Il binder rifiuta una sezione al posto di un valore (messaggio sul tipo, non sul valore): l'avvio fallisce comunque.
        using var host = HostWith((key, "valore-segreto-1234567890"));

        var error = Assert.ThrowsAny<Exception>(() => host.Start());

        Assert.DoesNotContain("valore-segreto-1234567890", AllMessages(error), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Sync:HistoryMonths", "0")]
    [InlineData("Sync:HistoryMonths", "13")]
    [InlineData("Sync:PageSize", "0")]
    [InlineData("Sync:PageSize", "201")]
    [InlineData("Sync:MaxAttempts", "0")]
    [InlineData("Sync:MaxAttempts", "21")]
    [InlineData("Sync:BackoffBaseSeconds", "0")]
    [InlineData("Sync:BackoffBaseSeconds", "86401")]
    [InlineData("Sync:BackoffMaxSeconds", "29")]   // meno della base predefinita (30 s)
    [InlineData("Sync:BackoffMaxSeconds", "86401")]
    [InlineData("Sync:LeaseSeconds", "0")]
    [InlineData("Sync:LeaseSeconds", "2")]   // sotto il minimo: il rinnovo (un terzo del lease) non farebbe in tempo
    [InlineData("Sync:LeaseSeconds", "3601")]
    [InlineData("Sync:PollIntervalMs", "9")]
    [InlineData("Sync:PollIntervalMs", "60001")]
    [InlineData("Sync:PageSize", "molte")]
    [InlineData("Sync:Enabled", "forse")]
    [InlineData("Strava:RateLimit:Per15Minutes", "0")]
    [InlineData("Strava:RateLimit:Per15Minutes", "1000001")]
    [InlineData("Strava:RateLimit:PerDay", "0")]
    [InlineData("Strava:RateLimit:PerDay", "1000001")]
    [InlineData("Strava:RateLimit:PerDay", "tanti")]
    [InlineData("Strava:ApiBaseUrl", "http://strava.example/api/v3")]
    [InlineData("Consumers:ConnectionLinked:MaxDeliver", "0")]
    [InlineData("Consumers:ConnectionLinked:AckWaitSeconds", "86401")]
    [InlineData("Consumers:ConnectionRevoked:AckWaitSeconds", "abc")]
    [InlineData("Consumers:ConnectionRevoked:BackoffMilliseconds:0", "0")]
    [InlineData("Strava:Webhook:PathSecret", "corto")]
    [InlineData("Strava:Webhook:SubscriptionId", "non-un-numero")]
    [InlineData("Identity:InternalAddress", "non-un-indirizzo")]
    [InlineData("Identity:ClientId", " ")]
    public void OutOfRangeOrMalformedValues_AreRejectedAtStartup_NamingTheKey(string key, string value)
    {
        using var host = HostWith((key, value));

        var error = Assert.ThrowsAny<Exception>(() => host.Start());

        Assert.Contains(key, AllMessages(error), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BoundaryValues_AreAccepted()
    {
        using var host = HostWith(
            ("Sync:Enabled", "false"), ("Sync:HistoryMonths", "1"), ("Sync:PageSize", "200"), ("Sync:MaxAttempts", "20"),
            ("Sync:BackoffBaseSeconds", "86400"), ("Sync:BackoffMaxSeconds", "86400"), ("Sync:LeaseSeconds", "3600"),
            ("Sync:PollIntervalMs", "60000"), ("Strava:RateLimit:Per15Minutes", "1000000"), ("Strava:RateLimit:PerDay", "1"));

        host.Start();
        var options = host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<SyncOptions>>().Value;

        Assert.Equal((1, 200, 20), (options.HistoryMonths, options.PageSize, options.MaxAttempts));
        Assert.False(options.Enabled);
    }

    [Fact]
    public void ClientKeys_AreAccepted_AndSyncStaysOff()
    {
        using var host = HostWith(
            ("Strava:ApiBaseUrl", "http://127.0.0.1:20001/api/v3"), ("Identity:InternalAddress", "http://127.0.0.1:5083"),
            ("Identity:ClientId", "metrica-ingestion"), ("Identity:ClientSecret", "dev_only_ingestion_client_secret"));

        host.Start();

        Assert.Equal("http://127.0.0.1:20001/api/v3", host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<StravaOptions>>().Value.ApiBaseUrl);
        Assert.Equal("metrica-ingestion", host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Strava.IdentityClientOptions>>().Value.ClientId);
        Assert.False(host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<SyncOptions>>().Value.Enabled);
    }

    [Fact]
    public void Defaults_AreThePlannedOnes_AndSyncIsOffUnlessConfigured()
    {
        using var host = HostWith();
        host.Start();

        var sync = host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<SyncOptions>>().Value;
        var strava = host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<StravaOptions>>().Value;

        Assert.False(sync.Enabled);
        Assert.Equal((12, 100, 5, 30, 3600, 120, 1000), (sync.HistoryMonths, sync.PageSize, sync.MaxAttempts, sync.BackoffBaseSeconds,
            sync.BackoffMaxSeconds, sync.LeaseSeconds, sync.PollIntervalMs));
        Assert.Equal((100, 1000), (strava.RateLimit.Per15Minutes, strava.RateLimit.PerDay));
    }

    [Fact]
    public void ConfigurationFiles_NeverTurnSyncOn()
    {
        foreach (var file in ServicePaths.AppSettingsFiles())
        {
            var settings = AppSettings.Read(Path.GetFileName(file));
            if (settings.TryGet(out var enabled, "Sync", "Enabled"))
            {
                Assert.NotEqual(System.Text.Json.JsonValueKind.True, enabled.ValueKind);
                Assert.NotEqual("true", enabled.ToString().ToLowerInvariant());
            }
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public async Task SyncDisabled_NoJobIsPickedUp_AndTheWorkerDoesNotStart(string? enabled)
    {
        var probe = new WorkerProbe();
        var settings = new Dictionary<string, string?> { ["Sync:PollIntervalMs"] = "20" };
        if (enabled is not null)
        {
            settings["Sync:Enabled"] = enabled;
        }

        await using var root = IngestionHost.Development(db, nats, settings);
        await using var host = WithProbe(root, probe);
        host.Start();
        var id = await EnqueueAsync(host);

        await Task.Delay(TimeSpan.FromSeconds(1.5));   // 75 cicli di polling: se il worker girasse avrebbe gia' preso il lavoro

        Assert.Empty(probe.Handled);
        Assert.Equal(SyncJobStates.Queued, await StateAsync(host, id));
        Assert.Equal(0, await AttemptsAsync(host, id));
    }

    [Fact]
    public async Task SyncEnabled_TheWorkerStartsAndHandlesTheQueuedJobs_AndStopsCleanly()
    {
        var probe = new WorkerProbe();
        var settings = new Dictionary<string, string?> { ["Sync:Enabled"] = "true", ["Sync:PollIntervalMs"] = "20" };
        Guid id;
        await using (var root = IngestionHost.Development(db, nats, settings))
        await using (var host = WithProbe(root, probe))
        {
            host.Start();
            id = await EnqueueAsync(host);

            await Eventually.AssertAsync(async () => await StateAsync(host, id) == SyncJobStates.Succeeded, TimeSpan.FromSeconds(20), "il worker deve gestire il lavoro");
            Assert.Equal(id, Assert.Single(probe.Handled));
        }   // l'arresto dell'host ferma il worker senza eccezioni
    }

    private static WebApplicationFactoryWrapper WithProbe(IngestionHost root, WorkerProbe probe) =>
        new(root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(probe);
            services.AddScoped<ISyncJobHandler, ProbeHandler>();
        })));

    private static async Task<Guid> EnqueueAsync(WebApplicationFactoryWrapper host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IngestionDbContext>().Database.ExecuteSqlRawAsync("DELETE FROM ingestion.sync_jobs");
        var queue = scope.ServiceProvider.GetRequiredService<SyncJobQueue>();
        return (await queue.EnqueueAsync(new NewSyncJob(ProbeHandler.TestKind, "{}", SyncJobPriority.High)))!.Value;
    }

    private static async Task<string> StateAsync(WebApplicationFactoryWrapper host, Guid id)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IngestionDbContext>().SyncJobs
            .AsNoTracking().Where(j => j.Id == id).Select(j => j.State).SingleAsync();
    }

    private static async Task<int> AttemptsAsync(WebApplicationFactoryWrapper host, Guid id)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IngestionDbContext>().SyncJobs
            .AsNoTracking().Where(j => j.Id == id).Select(j => j.Attempts).SingleAsync();
    }
}

/// <summary>Host derivato (<c>WithWebHostBuilder</c>) con i soli membri che servono ai test.</summary>
internal sealed class WebApplicationFactoryWrapper(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> inner) : IAsyncDisposable
{
    public IServiceProvider Services => inner.Services;

    public HttpClient Start()
    {
        _ = inner.Services;
        return inner.CreateClient();
    }

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}
