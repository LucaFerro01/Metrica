using Metrica.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Metrica.Gateway.Tests;

/// <summary>
/// Gateway reale davanti a cinque server di prova (ingestion, activities, identity, analytics e training-plan) su porte effimere e a un finto provider OIDC.
/// <see cref="Client"/> si comporta come il web: per le rotte protette (<c>/api/*</c> tranne <c>/api/identity</c> e
/// <c>/api/bff</c>) invia il cookie di una sessione ottenuta con un login vero (<see cref="SignInAsync"/>) e, sui metodi non
/// sicuri, l'intestazione anti-CSRF. <see cref="Raw"/> invece non aggiunge nulla.
/// </summary>
internal sealed class Scenario : IAsyncDisposable
{
    public const string CsrfHeader = TestHeaders.CsrfHeader;

    private readonly SemaphoreSlim _signInGate = new(1, 1);
    private string? _sessionCookie;

    private Scenario(
        StubBackend ingestion, StubBackend activities, StubBackend identity, StubBackend analytics, StubBackend trainingPlan, FakeOidcProvider provider, ManualTimeProvider? clock, GatewayHost host)
    {
        Ingestion = ingestion;
        Activities = activities;
        Identity = identity;
        Analytics = analytics;
        TrainingPlan = trainingPlan;
        Provider = provider;
        Clock = clock;
        Host = host;
        var address = host.StartAndGetAddresses()[0];
        Client = new HttpClient(new SessionHandler(this)) { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(60) };
        Raw = new HttpClient(new SocketsHttpHandler { UseProxy = false, UseCookies = false })
        {
            BaseAddress = new Uri(address),
            Timeout = TimeSpan.FromSeconds(60),
        };
    }

    public StubBackend Ingestion { get; }

    public StubBackend Activities { get; }

    public StubBackend Identity { get; }

    public StubBackend Analytics { get; }

    public StubBackend TrainingPlan { get; }

    public FakeOidcProvider Provider { get; }

    /// <summary>L'orologio manuale del gateway e del provider, se richiesto; altrimenti l'orologio di sistema.</summary>
    public ManualTimeProvider? Clock { get; }

    public GatewayHost Host { get; }

    /// <summary>Client che si comporta come il web (sessione e intestazione anti-CSRF aggiunte alle rotte protette).</summary>
    public HttpClient Client { get; }

    /// <summary>Client che non aggiunge cookie né intestazioni: per provare cosa succede senza sessione o senza CSRF.</summary>
    public HttpClient Raw { get; }

    public static async Task<Scenario> StartAsync(
        IReadOnlyDictionary<string, string?>? settings = null,
        ILoggerProvider? logs = null,
        Func<HttpContext, RecordedRequest, Task>? ingestionRespond = null,
        Func<HttpContext, RecordedRequest, Task>? activitiesRespond = null,
        Func<HttpContext, RecordedRequest, Task>? identityRespond = null,
        Func<HttpContext, RecordedRequest, Task>? analyticsRespond = null,
        Func<HttpContext, RecordedRequest, Task>? trainingPlanRespond = null,
        string? ingestionAddress = null,
        string? activitiesAddress = null,
        ManualTimeProvider? clock = null,
        Action<Microsoft.Extensions.DependencyInjection.IServiceCollection>? configureServices = null)
    {
        var ingestion = await StubBackend.StartAsync(ingestionRespond);
        var activities = await StubBackend.StartAsync(activitiesRespond);
        var identity = await StubBackend.StartAsync(identityRespond);
        var analytics = await StubBackend.StartAsync(analyticsRespond);
        var trainingPlan = await StubBackend.StartAsync(trainingPlanRespond);
        var provider = await FakeOidcProvider.StartAsync(clock);
        var all = BffHarness.AuthSettings(provider);
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            all[key] = value;
        }

        var host = new GatewayHost(
            ingestionAddress ?? ingestion.Address,
            activitiesAddress ?? activities.Address,
            all,
            logs,
            time: clock,
            configureServices: configureServices,
            identityAddress: identity.Address,
            analyticsAddress: analytics.Address,
            trainingPlanAddress: trainingPlan.Address);
        return new Scenario(ingestion, activities, identity, analytics, trainingPlan, provider, clock, host);
    }

    /// <summary>
    /// Login vero contro il finto provider (una sola volta per scenario): restituisce la coppia <c>metrica.session=&lt;id&gt;</c>
    /// da usare come intestazione <c>Cookie</c>.
    /// </summary>
    public async Task<string> SignInAsync()
    {
        await _signInGate.WaitAsync();
        try
        {
            return _sessionCookie ??= await LoginAsync();
        }
        finally
        {
            _signInGate.Release();
        }
    }

    /// <summary>Un login in più (un'altra sessione dello stesso utente).</summary>
    public async Task<string> LoginAsync()
    {
        using var browser = new TestBrowser(Host.Address);
        var login = await browser.LoginAsync();
        Assert.Equal(302, login.Callback.StatusCode);
        return $"metrica.session={browser.CookieValue("metrica.session") ?? throw new InvalidOperationException("login senza cookie di sessione")}";
    }

    /// <summary>Righe di intestazione (con CRLF finale) per le richieste su socket grezzo: sessione e CSRF.</summary>
    public async Task<string> RawAuthHeadersAsync() =>
        $"Cookie: {await SignInAsync()}\r\n{CsrfHeader}: 1\r\n";

    /// <summary>Il backend atteso ha ricevuto una sola richiesta e l'altro nessuna (identity esclusa: non fa parte delle rotte protette).</summary>
    public RecordedRequest AssertReachedOnly(StubBackend expected)
    {
        var others = new[] { Ingestion, Activities, Identity, Analytics, TrainingPlan }.Where(b => !ReferenceEquals(b, expected));
        foreach (var other in others)
        {
            Assert.Empty(other.Requests);
        }

        return Assert.Single(expected.Requests);
    }

    public void AssertNoBackendReached()
    {
        Assert.Empty(Ingestion.Requests);
        Assert.Empty(Activities.Requests);
        Assert.Empty(Identity.Requests);
        Assert.Empty(Analytics.Requests);
        Assert.Empty(TrainingPlan.Requests);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        Raw.Dispose();
        await Host.DisposeAsync();
        await Ingestion.DisposeAsync();
        await Activities.DisposeAsync();
        await Identity.DisposeAsync();
        await Analytics.DisposeAsync();
        await TrainingPlan.DisposeAsync();
        await Provider.DisposeAsync();
        _signInGate.Dispose();
    }

    private static bool IsSessionRoute(string path) =>
        path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
        && !path.StartsWith("/api/identity", StringComparison.OrdinalIgnoreCase)
        && !path.StartsWith("/api/bff", StringComparison.OrdinalIgnoreCase);

    private sealed class SessionHandler(Scenario owner) : DelegatingHandler(new SocketsHttpHandler { UseProxy = false, UseCookies = false })
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (IsSessionRoute(request.RequestUri!.AbsolutePath))
            {
                // Un Cookie scelto dal test non si tocca (serve a provare cosa il gateway scarta).
                if (!request.Headers.Contains("Cookie"))
                {
                    request.Headers.TryAddWithoutValidation("Cookie", await owner.SignInAsync());
                }

                if (request.Method != HttpMethod.Get && request.Method != HttpMethod.Head && request.Method != HttpMethod.Options
                    && !request.Headers.Contains(CsrfHeader))
                {
                    request.Headers.TryAddWithoutValidation(CsrfHeader, "1");
                }
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }
}
