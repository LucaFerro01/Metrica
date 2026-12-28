using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Metrica.ServiceDefaults.Tests;

/// <summary>Sottocomandi <c>healthcheck</c> e <c>migrate</c> (DEC-015).</summary>
public sealed class ServiceCommandsTests
{
    private const string Marker = "zzsegreto-sintetico";
    private const string UrlKey = "Kestrel:Endpoints:Http:Url";

    [Theory]
    [InlineData]
    [InlineData("--environment=Production")]
    [InlineData("--urls", "http://127.0.0.1:0")]
    [InlineData("altro")]
    [InlineData("MIGRATE-ALTRO")]
    public async Task UnrecognizedArguments_MeanNormalStartup(params string[] args)
    {
        var migrated = false;
        await using var app = CreateCommandApp();

        var result = await ServiceCommands.TryRunAsync(args, app, _ => migrated = true);

        Assert.Null(result);
        Assert.False(migrated);
        Assert.NotNull(app.Services.GetService<ILoggerFactory>()); // l'app resta utilizzabile
    }

    [Fact]
    public async Task Migrate_RunsTheDelegateInAScope_AndReturnsZero_WithoutStartingTheHost()
    {
        var started = new StartProbe();
        Scoped? resolved = null;
        var app = CreateCommandApp(configure: b =>
        {
            b.Services.AddSingleton<IHostedService>(started);
            b.Services.AddScoped<Scoped>();
            b.Host.UseDefaultServiceProvider(options => options.ValidateScopes = true);
        });

        var result = await ServiceCommands.TryRunAsync(["migrate"], app, services => resolved = services.GetRequiredService<Scoped>());

        Assert.Equal(0, result);
        Assert.NotNull(resolved);
        Assert.False(started.Started);
    }

    [Fact]
    public async Task Migrate_OnFailure_ReturnsOne_AndLogsOnlyTheTypeOfTheError()
    {
        var logs = new InMemoryLoggerProvider();
        var app = CreateCommandApp(configure: b => b.Logging.AddProvider(logs));

        var result = await ServiceCommands.TryRunAsync(["migrate"], app,
            _ => throw new InvalidOperationException(Marker, new TimeoutException(Marker + "-interno")));

        Assert.Equal(1, result);
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains(nameof(InvalidOperationException)));
        Assert.All(logs.Entries, e => Assert.DoesNotContain(Marker, e.AllText));
    }

    [Fact]
    public async Task Migrate_WithoutDelegate_ReturnsOne()
    {
        var app = CreateCommandApp();

        Assert.Equal(1, await ServiceCommands.TryRunAsync(["migrate"], app, migrate: null));
    }

    [Theory]
    [InlineData("127.0.0.1", "127.0.0.1")]
    [InlineData("127.0.0.1", "0.0.0.0")]
    [InlineData("127.0.0.1", "*")]
    [InlineData("127.0.0.1", "+")]
    [InlineData("[::1]", "[::]")]
    public async Task Healthcheck_HealthyService_ReturnsZero(string listenHost, string configuredHost)
    {
        await using var server = await StartServerAsync(listenHost, StatusCodes.Status200OK);
        var app = CreateCommandApp($"http://{configuredHost}:{Port(server)}");

        Assert.Equal(0, await ServiceCommands.TryRunAsync(["healthcheck"], app, migrate: null));
    }

    [Fact]
    public async Task Healthcheck_UnhealthyService_ReturnsOne()
    {
        await using var server = await StartServerAsync("127.0.0.1", StatusCodes.Status503ServiceUnavailable);
        var app = CreateCommandApp($"http://0.0.0.0:{Port(server)}");

        Assert.Equal(1, await ServiceCommands.TryRunAsync(["healthcheck"], app, migrate: null));
    }

    [Fact]
    public async Task Healthcheck_NobodyListening_ReturnsOne()
    {
        var server = await StartServerAsync("127.0.0.1", StatusCodes.Status200OK);
        var port = Port(server);
        await server.DisposeAsync();
        var app = CreateCommandApp($"http://127.0.0.1:{port}");

        Assert.Equal(1, await ServiceCommands.TryRunAsync(["healthcheck"], app, migrate: null));
    }

    [Fact]
    public async Task Healthcheck_SlowService_ReturnsOneWithinTheTimeout()
    {
        await using var server = await StartServerAsync("127.0.0.1", StatusCodes.Status200OK, TimeSpan.FromSeconds(30));
        var app = CreateCommandApp($"http://127.0.0.1:{Port(server)}");

        var result = await ServiceCommands.TryRunAsync(["healthcheck"], app, migrate: null).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("non-un-indirizzo")]
    public async Task Healthcheck_MissingOrInvalidUrl_ReturnsOne(string? url)
    {
        var app = CreateCommandApp(url);

        Assert.Equal(1, await ServiceCommands.TryRunAsync(["healthcheck"], app, migrate: null));
    }

    [Fact]
    public async Task Healthcheck_DoesNotStartTheHost()
    {
        await using var server = await StartServerAsync("127.0.0.1", StatusCodes.Status200OK);
        var started = new StartProbe();
        var app = CreateCommandApp($"http://127.0.0.1:{Port(server)}", b => b.Services.AddSingleton<IHostedService>(started));

        await ServiceCommands.TryRunAsync(["healthcheck"], app, migrate: null);

        Assert.False(started.Started);
    }

    private static WebApplication CreateCommandApp(string? url = null, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [UrlKey] = url });
        builder.Logging.ClearProviders();
        configure?.Invoke(builder);
        return builder.Build();
    }

    // Server vero (Kestrel) che risponde solo su /health/ready con lo stato richiesto.
    private static async Task<WebApplication> StartServerAsync(string host, int status, TimeSpan delay = default)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [UrlKey] = $"http://{host}:0" });
        var server = builder.Build();
        server.MapGet("/health/ready", async (CancellationToken cancellationToken) =>
        {
            await Task.Delay(delay, cancellationToken);
            return Results.StatusCode(status);
        });
        await server.StartAsync();
        return server;
    }

    private static int Port(WebApplication server) =>
        BindingAddress.Parse(server.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single()).Port;

    private sealed class Scoped;

    private sealed class StartProbe : IHostedService
    {
        public bool Started { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Started = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
