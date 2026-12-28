using System.Net;
using Metrica.TestInfrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Metrica.Gateway.Tests;

/// <summary>Un Set-Cookie ricevuto, con gli attributi in chiaro.</summary>
internal sealed record SetCookie(string Raw)
{
    public string Name => Raw.Split(';')[0].Split('=', 2)[0].Trim();

    public string Value => Raw.Split(';')[0].Split('=', 2) is { Length: 2 } parts ? parts[1].Trim() : string.Empty;

    public bool HasFlag(string flag) => Raw.Split(';').Skip(1).Any(p => p.Trim().Equals(flag, StringComparison.OrdinalIgnoreCase));

    public string? Attribute(string name) => Raw.Split(';').Skip(1)
        .Select(p => p.Split('=', 2))
        .Where(p => p.Length == 2 && p[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
        .Select(p => p[1].Trim())
        .FirstOrDefault();

    /// <summary>Cookie cancellato dal server (valore vuoto o scadenza nel passato).</summary>
    public bool IsDeletion => Value.Length == 0 || Attribute("expires")?.Contains("1970", StringComparison.Ordinal) == true;
}

/// <summary>Una risposta con corpo letto e Set-Cookie interpretati (per le verifiche «nessun token in nessuna risposta»).</summary>
internal sealed record Reply(HttpStatusCode Status, string? Location, string Body, IReadOnlyList<SetCookie> SetCookies, string AllText)
{
    public int StatusCode => (int)Status;
}

/// <summary>
/// Browser simulato: segue a mano i redirect (login → provider → ritorno al gateway) e tiene i cookie in un barattolo proprio.
/// Il browser vero andrebbe su <c>http://localhost:5173</c>: qui il ritorno si invia all'indirizzo vero del gateway.
/// </summary>
internal sealed class TestBrowser : IDisposable
{
    private readonly HttpClient _client = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false });
    private readonly Dictionary<string, string> _jar = new(StringComparer.Ordinal);
    private readonly string _gateway;

    public TestBrowser(string gatewayAddress) => _gateway = gatewayAddress.TrimEnd('/');

    /// <summary>Ogni Set-Cookie ricevuto dal gateway, in ordine.</summary>
    public List<SetCookie> AllSetCookies { get; } = [];

    /// <summary>Testo di tutte le risposte del gateway (intestazioni e corpo): non deve mai contenere un token.</summary>
    public List<string> GatewayTexts { get; } = [];

    public void Dispose() => _client.Dispose();

    public string? CookieValue(string name) => _jar.GetValueOrDefault(name);

    public void SetCookie(string name, string value) => _jar[name] = value;

    public void ClearCookies() => _jar.Clear();

    public Task<Reply> GatewayAsync(
        HttpMethod method,
        string pathAndQuery,
        string? host = null,
        string? forwardedProto = null,
        bool sendCookies = true,
        IReadOnlyDictionary<string, string>? cookies = null,
        bool csrf = true)
    {
        var request = new HttpRequestMessage(method, _gateway + pathAndQuery);
        if (host is not null)
        {
            request.Headers.Host = host;
        }

        if (forwardedProto is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", forwardedProto);
        }

        if (csrf && method != HttpMethod.Get && method != HttpMethod.Head && method != HttpMethod.Options)
        {
            request.Headers.TryAddWithoutValidation(TestHeaders.CsrfHeader, "1");
        }

        var jar = cookies ?? (sendCookies ? _jar : new Dictionary<string, string>());
        if (jar.Count > 0)
        {
            request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", jar.Select(c => $"{c.Key}={c.Value}")));
        }

        return SendAsync(request, fromGateway: true);
    }

    public Task<Reply> ProviderAsync(string absoluteUrl) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Get, absoluteUrl), fromGateway: false);

    private async Task<Reply> SendAsync(HttpRequestMessage request, bool fromGateway)
    {
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        var cookies = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.Select(v => new SetCookie(v)).ToList() : [];
        var allText = string.Join('\n', response.Headers.Select(h => $"{h.Key}: {string.Join(',', h.Value)}")) + "\n" + body;
        var reply = new Reply(response.StatusCode, response.Headers.Location?.OriginalString, body, cookies, allText);

        if (fromGateway)
        {
            GatewayTexts.Add(allText);
            foreach (var cookie in cookies)
            {
                AllSetCookies.Add(cookie);
                if (cookie.IsDeletion)
                {
                    _jar.Remove(cookie.Name);
                }
                else
                {
                    _jar[cookie.Name] = cookie.Value;
                }
            }
        }

        return reply;
    }

    /// <summary>
    /// Login completo: <c>GET /api/bff/login</c> → authorize del provider → ritorno <c>/api/bff/signin-oidc</c>. Restituisce le
    /// tre risposte (la prima e l'ultima del gateway).
    /// </summary>
    public async Task<LoginResult> LoginAsync(string? next = null, string? host = null, string? forwardedProto = null)
    {
        var query = next is null ? string.Empty : "?next=" + Uri.EscapeDataString(next);
        var start = await GatewayAsync(HttpMethod.Get, "/api/bff/login" + query, host, forwardedProto);
        Assert.Equal(302, start.StatusCode);

        var authorize = await ProviderAsync(start.Location!);
        Assert.Equal(302, authorize.StatusCode);

        var callbackUri = new Uri(authorize.Location!);
        var callback = await GatewayAsync(HttpMethod.Get, callbackUri.PathAndQuery, host, forwardedProto);
        return new LoginResult(start, authorize, callback, callbackUri.PathAndQuery);
    }
}

/// <summary>Intestazione anti-CSRF (DEC-011), ripetuta qui di proposito: i test non leggono le costanti del codice di produzione.</summary>
internal static class TestHeaders
{
    public const string CsrfHeader = "X-Metrica-Csrf";
}

internal sealed record LoginResult(Reply Start, Reply Authorize, Reply Callback, string CallbackPathAndQuery);

/// <summary>Prova di test: espone <see cref="ISessionTokenProvider"/> su <c>/__test/token</c> (T09 lo usera' dalle rotte protette).</summary>
internal sealed class TokenProbe : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, nextMiddleware) =>
        {
            if (context.Request.Path != "/__test/token")
            {
                await nextMiddleware(context);
                return;
            }

            var token = await context.RequestServices.GetRequiredService<ISessionTokenProvider>()
                .GetAccessTokenAsync(context, context.RequestAborted);
            if (token is null)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            await context.Response.WriteAsync(token);
        });
        next(app);
    };
}

/// <summary>Gateway reale + finto provider OIDC + orologio manuale, configurati come in Development ma sull'origine del finto provider.</summary>
internal sealed class BffHarness : IAsyncDisposable
{
    public const string PublicOrigin = "http://localhost:5173";

    private BffHarness(FakeOidcProvider provider, GatewayHost host, ManualTimeProvider clock, InMemoryLoggerProvider logs)
    {
        Provider = provider;
        Host = host;
        Clock = clock;
        Logs = logs;
        Address = host.StartAndGetAddresses()[0];
    }

    public FakeOidcProvider Provider { get; }

    public GatewayHost Host { get; }

    public ManualTimeProvider Clock { get; }

    public InMemoryLoggerProvider Logs { get; }

    public string Address { get; }

    public TestBrowser NewBrowser() => new(Address);

    /// <summary>Sezioni Auth e Bff del gateway di prova, puntate al finto provider.</summary>
    public static Dictionary<string, string?> AuthSettings(FakeOidcProvider provider) => new()
    {
        ["Auth:Issuer"] = provider.Issuer,
        ["Auth:BackchannelAddress"] = provider.Origin,
        ["Bff:PublicOrigin"] = PublicOrigin,
        ["Bff:ClientId"] = FakeOidcProvider.ClientId,
        ["Bff:ClientSecret"] = FakeOidcProvider.ClientSecret,
    };

    public static async Task<BffHarness> StartAsync(IReadOnlyDictionary<string, string?>? settings = null, string environment = "Development")
    {
        var clock = new ManualTimeProvider();
        var provider = await FakeOidcProvider.StartAsync(clock);
        var logs = new InMemoryLoggerProvider();
        var all = AuthSettings(provider);
        all["Logging:LogLevel:Default"] = "Trace";
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            all[key] = value;
        }

        var host = new GatewayHost(
            settings: all,
            logs: logs,
            time: clock,
            environment: environment,
            configureServices: services => services.AddTransient<IStartupFilter, TokenProbe>());
        return new BffHarness(provider, host, clock, logs);
    }

    public async ValueTask DisposeAsync()
    {
        await Host.DisposeAsync();
        await Provider.DisposeAsync();
    }
}
