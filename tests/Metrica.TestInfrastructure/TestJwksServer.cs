using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Metrica.TestInfrastructure;

/// <summary>Come risponde <see cref="TestJwksServer"/> a <c>GET /.well-known/jwks</c>.</summary>
public enum JwksBehavior
{
    /// <summary>Documento JWKS con le chiavi correnti.</summary>
    Normal,

    /// <summary>500.</summary>
    ServerError,

    /// <summary>200 con un corpo che non e' JSON.</summary>
    InvalidJson,

    /// <summary>200 con <c>{"keys":[]}</c>.</summary>
    EmptyKeySet,

    /// <summary>Non risponde mai (la richiesta resta appesa fino all'interruzione del client).</summary>
    Hang,

    /// <summary>302 verso <c>/redirected</c>, che serve un documento valido: un client che segue i redirect lo leggerebbe.</summary>
    Redirect,

    /// <summary>200 con un documento valido seguito da piu' di 1 MiB di spazi (oltre il tetto di lettura).</summary>
    Oversized,
}

/// <summary>
/// Piccolo server HTTP in processo (Kestrel su una porta fissa per tutta la vita dell'istanza) che serve
/// <c>/.well-known/jwks</c> come <c>identity</c>, con contatore delle richieste, cambio delle chiavi (rotazione),
/// risposte difettose e arresto/riavvio sulla stessa porta (JWKS non raggiungibile).
/// </summary>
public sealed class TestJwksServer : IAsyncDisposable
{
    public const string Path = "/.well-known/jwks";

    private readonly int _port;
    private readonly object _gate = new();
    private string _json;
    private WebApplication? _app;
    private int _requestCount;
    private int _redirectedCount;
    private int _behavior = (int)JwksBehavior.Normal;

    private TestJwksServer(int port, string json)
    {
        _port = port;
        _json = json;
    }

    /// <summary>Indirizzo di base (senza barra finale), da usare come <c>Auth:BackchannelAddress</c>.</summary>
    public string BaseAddress => $"http://127.0.0.1:{_port}";

    /// <summary>Richieste ricevute su <see cref="Path"/> da quando il server e' stato creato (anche quelle senza risposta utile).</summary>
    public int RequestCount => Volatile.Read(ref _requestCount);

    /// <summary>Richieste ricevute su <c>/redirected</c> (il bersaglio del comportamento <see cref="JwksBehavior.Redirect"/>).</summary>
    public int RedirectedRequestCount => Volatile.Read(ref _redirectedCount);

    public JwksBehavior Behavior
    {
        get => (JwksBehavior)Volatile.Read(ref _behavior);
        set => Volatile.Write(ref _behavior, (int)value);
    }

    public static async Task<TestJwksServer> StartAsync(params TestTokenIssuer[] keys)
    {
        var server = new TestJwksServer(FreePortAllocator.Allocate(1)[0], TestTokenIssuer.JwksJsonFor(keys));
        await server.RestartAsync();
        return server;
    }

    /// <summary>Da ora il documento contiene le chiavi pubbliche indicate (cambio di chiave).</summary>
    public void UseKeys(params TestTokenIssuer[] keys) => UseRawJson(TestTokenIssuer.JwksJsonFor(keys));

    /// <summary>Da ora il documento e' esattamente questo testo (per chiavi di tipo diverso o strutture insolite).</summary>
    public void UseRawJson(string json)
    {
        lock (_gate)
        {
            _json = json;
        }
    }

    /// <summary>Spegne il server: le connessioni successive sono rifiutate. Il contatore non si azzera.</summary>
    public async Task StopAsync()
    {
        var app = Interlocked.Exchange(ref _app, null);
        if (app is not null)
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    /// <summary>Riaccende il server sulla stessa porta.</summary>
    public async Task RestartAsync()
    {
        if (_app is not null)
        {
            return;
        }

        var builder = WebApplication.CreateSlimBuilder();
        // Nessuna configurazione ambientale: il progetto di test puo' avere accanto un appsettings.json di un servizio
        // (copiato dai riferimenti di progetto) con `Kestrel:Endpoints`, che vincerebbe su UseUrls e metterebbe il server di
        // prova sulla porta di quel servizio invece che su quella scelta.
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["urls"] = BaseAddress });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls(BaseAddress);
        var app = builder.Build();
        app.MapGet(Path, async (HttpContext context) =>
        {
            Interlocked.Increment(ref _requestCount);
            switch (Behavior)
            {
                case JwksBehavior.ServerError:
                    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                    return;
                case JwksBehavior.InvalidJson:
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync("<html>non json</html>");
                    return;
                case JwksBehavior.EmptyKeySet:
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync("{\"keys\":[]}");
                    return;
                case JwksBehavior.Redirect:
                    context.Response.StatusCode = StatusCodes.Status302Found;
                    context.Response.Headers.Location = "/redirected";
                    return;
                case JwksBehavior.Oversized:
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(CurrentJson());
                    await context.Response.WriteAsync(new string(' ', 1024 * 1024 + 1024));
                    return;
                case JwksBehavior.Hang:
                    await Task.Delay(Timeout.Infinite, context.RequestAborted).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    return;
            }

            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(CurrentJson());
        });
        app.MapGet("/redirected", async (HttpContext context) =>
        {
            Interlocked.Increment(ref _redirectedCount);
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(CurrentJson());
        });
        await app.StartAsync();
        _app = app;
    }

    private string CurrentJson()
    {
        lock (_gate)
        {
            return _json;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        FreePortAllocator.Release([_port]);
    }
}
