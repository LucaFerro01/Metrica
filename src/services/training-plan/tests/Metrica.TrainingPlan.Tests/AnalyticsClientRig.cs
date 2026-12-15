using System.Net;
using System.Net.Sockets;
using Metrica.TrainingPlan;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Metrica.TrainingPlan.Tests;

/// <summary>Una richiesta arrivata all'analytics finto: percorso, query grezza (come ricevuta) e intestazioni.</summary>
internal sealed record SeenRequest(string Path, string RawQuery, IReadOnlyDictionary<string, string> Headers)
{
    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
}

/// <summary>Analytics finto su Kestrel vero (127.0.0.1, porta effimera): registra le richieste e risponde con il gestore dato (dati sintetici).</summary>
internal sealed class FakeAnalytics : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly List<SeenRequest> _requests = [];

    public FakeAnalytics(Func<HttpContext, Task> handler)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();   // niente appsettings del servizio copiati nella cartella dei test (Kestrel:Endpoints)
        builder.Configuration.AddInMemoryCollection();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.Run(async context =>
        {
            lock (_requests)
            {
                _requests.Add(new SeenRequest(
                    context.Request.Path.Value ?? string.Empty,
                    context.Request.QueryString.Value ?? string.Empty,
                    context.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase)));
            }

            await handler(context);
        });
        _app.Start();
        BaseAddress = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    public string BaseAddress { get; }

    public IReadOnlyList<SeenRequest> Requests
    {
        get
        {
            lock (_requests)
            {
                return [.. _requests];
            }
        }
    }

    public static FakeAnalytics Json(string body, int status = 200) => new(async context =>
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(body);
    });

    public static FakeAnalytics Status(int status) => new(context =>
    {
        context.Response.StatusCode = status;
        return Task.CompletedTask;
    });

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}

/// <summary>Un indirizzo di loopback su cui nessuno ascolta (connessione rifiutata).</summary>
internal static class ClosedPort
{
    public static string Address()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return $"http://127.0.0.1:{port}";
    }
}

/// <summary>Orologio fisso.</summary>
internal sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

/// <summary>Raccoglie ogni messaggio di log di ogni categoria (livello Trace), con gli argomenti strutturati.</summary>
internal sealed class CapturingLogs : ILoggerProvider
{
    private readonly List<string> _entries = [];

    public IReadOnlyList<string> Entries
    {
        get
        {
            lock (_entries)
            {
                return [.. _entries];
            }
        }
    }

    public ILogger CreateLogger(string categoryName) => new Capture(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Capture(CapturingLogs owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = category + "|" + formatter(state, exception);
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                text += "|" + string.Join(";", pairs.Select(p => p.Key + "=" + p.Value));
            }

            if (exception is not null)
            {
                text += "|" + exception;
            }

            lock (owner._entries)
            {
                owner._entries.Add(text);
            }
        }
    }
}

/// <summary>Il client reale costruito con la registrazione di produzione, su un indirizzo dato e una richiesta in corso simulata.</summary>
internal sealed class ClientRig : IDisposable
{
    private readonly ServiceProvider _provider;

    public ClientRig(string address, string? authorization = "Bearer synthetic-token-abc", double? timeoutSeconds = null, DateTimeOffset? now = null, Action<HttpContext>? configureRequest = null)
    {
        var settings = new Dictionary<string, string?> { ["Analytics:InternalAddress"] = address };
        if (timeoutSeconds is { } seconds)
        {
            settings["Analytics:TimeoutSeconds"] = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        Logs = new CapturingLogs();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(Logs));
        services.AddSingleton<TimeProvider>(new FixedTimeProvider(now ?? new DateTimeOffset(2026, 6, 10, 12, 0, 0, TimeSpan.Zero)));
        services.AddAnalyticsClient(configuration);
        _provider = services.BuildServiceProvider();

        var context = new DefaultHttpContext();
        if (authorization is not null)
        {
            context.Request.Headers.Authorization = authorization;
        }

        context.Request.Headers.Cookie = "session=synthetic-cookie";
        context.Request.Headers["X-User-Id"] = "00000000-0000-0000-0000-00000000beef";
        configureRequest?.Invoke(context);
        _provider.GetRequiredService<IHttpContextAccessor>().HttpContext = context;
    }

    public CapturingLogs Logs { get; }

    /// <summary>Simula codice fuori da una richiesta (nessun HttpContext).</summary>
    public void ClearRequest() => _provider.GetRequiredService<IHttpContextAccessor>().HttpContext = null;

    /// <summary>Sostituisce la richiesta in corso con un'altra, con il solo <c>Authorization</c> dato (o nessuno).</summary>
    public void UseRequest(string? authorization)
    {
        var context = new DefaultHttpContext();
        if (authorization is not null)
        {
            context.Request.Headers.Authorization = authorization;
        }

        _provider.GetRequiredService<IHttpContextAccessor>().HttpContext = context;
    }

    public IAnalyticsGateway Gateway => _provider.GetRequiredService<IAnalyticsGateway>();

    public void Dispose() => _provider.Dispose();
}
