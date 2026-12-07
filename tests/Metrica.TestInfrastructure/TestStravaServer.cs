using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Metrica.TestInfrastructure;

/// <summary>Come risponde <see cref="TestStravaServer"/> a <c>GET /oauth/authorize</c>.</summary>
public enum StravaAuthorizeBehavior
{
    /// <summary>Reindirizza subito al <c>redirect_uri</c> con <c>code</c> e <c>state</c> (quello ricevuto).</summary>
    Approve,

    /// <summary>Reindirizza con <c>error=access_denied</c> e lo <c>state</c> ricevuto (l'utente nega il consenso).</summary>
    Deny,

    /// <summary>Reindirizza con <c>code</c> e uno <c>state</c> diverso da quello ricevuto (manomissione).</summary>
    WrongState,

    /// <summary>Reindirizza con <c>code</c> e senza <c>state</c>.</summary>
    MissingState,
}

/// <summary>Come risponde <see cref="TestStravaServer"/> a <c>POST /oauth/token</c>.</summary>
public enum StravaTokenBehavior
{
    /// <summary>200 con <c>athlete</c>, token e <c>expires_at</c> dell'atleta del codice.</summary>
    Normal,

    /// <summary>429.</summary>
    TooManyRequests,

    /// <summary>500.</summary>
    ServerError,

    /// <summary>Chiude la connessione senza rispondere (provider irraggiungibile).</summary>
    AbortConnection,

    /// <summary>200 con un corpo che non e' JSON.</summary>
    InvalidBody,

    /// <summary>200 con token validi ma senza l'oggetto <c>athlete</c>.</summary>
    MissingAthlete,
}

/// <summary>Come risponde <see cref="TestStravaServer"/> a <c>POST /oauth/token</c> con <c>grant_type=refresh_token</c> (rinnovo).</summary>
public enum StravaRefreshBehavior
{
    /// <summary>200 con un nuovo access token, un NUOVO refresh token (Strava ruota: il vecchio non vale piu') e <c>expires_at</c>.</summary>
    Normal,

    /// <summary>400 (refresh token non valido o revocato): rifiuto definitivo.</summary>
    BadRequest,

    /// <summary>401: rifiuto definitivo.</summary>
    Unauthorized,

    /// <summary>429.</summary>
    TooManyRequests,

    /// <summary>500.</summary>
    ServerError,

    /// <summary>Chiude la connessione senza rispondere.</summary>
    AbortConnection,

    /// <summary>200 con un corpo che non e' JSON.</summary>
    InvalidBody,

    /// <summary>200 con un JSON senza <c>refresh_token</c>.</summary>
    MissingRefreshToken,

    /// <summary>200 con un corpo JSON di oltre 1 MiB.</summary>
    OversizedBody,
}

/// <summary>Un rinnovo riuscito: il refresh token consumato e la coppia di token emessa al suo posto.</summary>
public sealed record StravaRefreshGrant(string OldRefreshToken, string AccessToken, string RefreshToken, long ExpiresAt);

/// <summary>L'atleta (e i token) che il finto Strava restituisce per i codici emessi mentre e' impostato.</summary>
/// <param name="ExpiresAt">Scadenza dell'access token, secondi dall'epoca Unix (come <c>expires_at</c> di Strava).</param>
/// <param name="Scope">Valore del campo <c>scope</c> nella risposta del token; <c>null</c> = il campo manca.</param>
public sealed record StravaAthleteScript(
    long AthleteId,
    string? FirstName,
    string? LastName,
    string AccessToken,
    string RefreshToken,
    long ExpiresAt,
    string? Scope = "read,activity:read_all");

/// <summary>Una richiesta ricevuta da <c>POST /oauth/token</c>: i campi del modulo, per intero.</summary>
public sealed record StravaTokenRequest(IReadOnlyDictionary<string, string> Form, string? ContentType);

/// <summary>
/// Finto Strava in processo (Kestrel su una porta fissa per tutta la vita dell'istanza, scelta con
/// <see cref="FreePortAllocator"/>): <c>/oauth/authorize</c> reindirizza subito al <c>redirect_uri</c> con <c>code</c> e
/// <c>state</c> (o con un errore, o con uno <c>state</c> sbagliato) e <c>/oauth/token</c> scambia il codice con un JSON nel
/// formato di Strava (<c>athlete</c>, token, <c>expires_at</c>). Registra i parametri ricevuti (compresi <c>redirect_uri</c>,
/// <c>scope</c> e <c>client_secret</c>) e permette risposte difettose e arresto/riavvio. Un codice vale una volta sola.
/// </summary>
public sealed partial class TestStravaServer : IAsyncDisposable
{
    public const string AuthorizePath = "/oauth/authorize";
    public const string TokenPath = "/oauth/token";

    private readonly int _port;
    private readonly ConcurrentDictionary<string, StravaAthleteScript> _codes = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<IReadOnlyDictionary<string, string>> _authorizeRequests = new();
    private readonly ConcurrentQueue<StravaTokenRequest> _tokenRequests = new();
    private readonly ConcurrentQueue<string> _issuedCodes = new();
    private readonly ConcurrentDictionary<string, StravaAthleteScript> _refreshTokens = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<StravaTokenRequest> _refreshRequests = new();
    private readonly ConcurrentQueue<StravaRefreshGrant> _refreshGrants = new();
    private WebApplication? _app;
    private int _authorizeBehavior = (int)StravaAuthorizeBehavior.Approve;
    private int _tokenBehavior = (int)StravaTokenBehavior.Normal;
    private long _tokenDelayMs;
    private int _refreshBehavior = (int)StravaRefreshBehavior.Normal;
    private long _refreshDelayMs;
    private long _refreshLifetimeSeconds = 21600;
    private string? _refreshScope;
    private StravaAthleteScript _next;

    private TestStravaServer(int port, StravaAthleteScript first)
    {
        _port = port;
        _next = first;
        AcceptAccessToken(first.AccessToken);
    }

    /// <summary>Indirizzo di base (senza barra finale).</summary>
    public string BaseAddress => $"http://127.0.0.1:{_port}";

    /// <summary>Da usare come <c>Strava:AuthorizationEndpoint</c>.</summary>
    public string AuthorizeEndpoint => BaseAddress + AuthorizePath;

    /// <summary>Da usare come <c>Strava:TokenEndpoint</c>.</summary>
    public string TokenEndpoint => BaseAddress + TokenPath;

    public StravaAuthorizeBehavior AuthorizeBehavior
    {
        get => (StravaAuthorizeBehavior)Volatile.Read(ref _authorizeBehavior);
        set => Volatile.Write(ref _authorizeBehavior, (int)value);
    }

    public StravaTokenBehavior TokenBehavior
    {
        get => (StravaTokenBehavior)Volatile.Read(ref _tokenBehavior);
        set => Volatile.Write(ref _tokenBehavior, (int)value);
    }

    /// <summary>Attesa prima di rispondere a <c>/oauth/token</c> (per sovrapporre due richieste).</summary>
    public TimeSpan TokenDelay
    {
        get => TimeSpan.FromMilliseconds(Interlocked.Read(ref _tokenDelayMs));
        set => Interlocked.Exchange(ref _tokenDelayMs, (long)value.TotalMilliseconds);
    }

    /// <summary>Come risponde ai rinnovi (<c>grant_type=refresh_token</c>); non riguarda lo scambio del codice (<see cref="TokenBehavior"/>).</summary>
    public StravaRefreshBehavior RefreshBehavior
    {
        get => (StravaRefreshBehavior)Volatile.Read(ref _refreshBehavior);
        set => Volatile.Write(ref _refreshBehavior, (int)value);
    }

    /// <summary>Attesa prima di rispondere a un rinnovo (per sovrapporre due richieste).</summary>
    public TimeSpan RefreshDelay
    {
        get => TimeSpan.FromMilliseconds(Interlocked.Read(ref _refreshDelayMs));
        set => Interlocked.Exchange(ref _refreshDelayMs, (long)value.TotalMilliseconds);
    }

    /// <summary>Durata dell'access token emesso da un rinnovo (predefinita 6 ore, come Strava).</summary>
    public TimeSpan RefreshedTokenLifetime
    {
        get => TimeSpan.FromSeconds(Interlocked.Read(ref _refreshLifetimeSeconds));
        set => Interlocked.Exchange(ref _refreshLifetimeSeconds, (long)value.TotalSeconds);
    }

    /// <summary>Valore di <c>scope</c> nella risposta di un rinnovo; <c>null</c> (predefinito) = il campo manca, come fa Strava.</summary>
    public string? RefreshScope
    {
        get => Volatile.Read(ref _refreshScope);
        set => Volatile.Write(ref _refreshScope, value);
    }

    /// <summary>
    /// Ogni richiesta di rinnovo ricevuta (anche quelle a cui si e' risposto con un errore): i campi del modulo per intero.
    /// <see cref="TokenRequests"/> elenca invece solo gli scambi del codice.
    /// </summary>
    public IReadOnlyList<StravaTokenRequest> RefreshRequests => [.. _refreshRequests];

    /// <summary>Quante richieste di rinnovo sono arrivate (anche quelle rifiutate o con un errore impostato).</summary>
    public int RefreshRequestCount => _refreshRequests.Count;

    /// <summary>I rinnovi riusciti, in ordine: il refresh token consumato e i token emessi (la rotazione).</summary>
    public IReadOnlyList<StravaRefreshGrant> RefreshGrants => [.. _refreshGrants];

    /// <summary>
    /// Fa valere il refresh token di <paramref name="athlete"/> per i rinnovi (come se fosse stato emesso da uno scambio del codice):
    /// serve quando il collegamento di prova e' scritto direttamente nel database.
    /// </summary>
    public void AcceptRefreshToken(StravaAthleteScript athlete) => _refreshTokens[athlete.RefreshToken] = athlete;

    /// <summary>L'atleta dei codici emessi da ora in poi (ogni codice resta legato all'atleta che era impostato quando e' nato).</summary>
    public StravaAthleteScript NextAthlete
    {
        get => Volatile.Read(ref _next);
        set => Volatile.Write(ref _next, value);
    }

    /// <summary>Parametri di query di ogni richiesta a <c>/oauth/authorize</c> (<c>redirect_uri</c>, <c>scope</c>, <c>state</c>...).</summary>
    public IReadOnlyList<IReadOnlyDictionary<string, string>> AuthorizeRequests => [.. _authorizeRequests];

    /// <summary>Ogni codice di autorizzazione emesso (anche quelli gia' scambiati): i test di privacy li cercano nei log.</summary>
    public IReadOnlyList<string> IssuedCodes => [.. _issuedCodes];

    /// <summary>Ogni richiesta a <c>/oauth/token</c>, anche quelle a cui si e' risposto con un errore.</summary>
    public IReadOnlyList<StravaTokenRequest> TokenRequests => [.. _tokenRequests];

    /// <summary>Un atleta con identificativo e token unici (nessun test riusa dati di un altro).</summary>
    public static StravaAthleteScript NewAthlete(string? firstName = "Mario", string? lastName = "Rossi", string? scope = "read,activity:read_all") =>
        new(
            Random.Shared.NextInt64(1_000_000_000, 9_000_000_000_000),
            firstName,
            lastName,
            "acc-" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
            "ref-" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
            DateTimeOffset.UtcNow.AddHours(6).ToUnixTimeSeconds(),
            scope);

    public static async Task<TestStravaServer> StartAsync(StravaAthleteScript? athlete = null)
    {
        var server = new TestStravaServer(FreePortAllocator.Allocate(1)[0], athlete ?? NewAthlete());
        await server.RestartAsync();
        return server;
    }

    /// <summary>Spegne il server: le connessioni successive sono rifiutate.</summary>
    public async Task StopAsync()
    {
        var app = Interlocked.Exchange(ref _app, null);
        if (app is not null)
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    /// <summary>Riaccende il server sulla stessa porta (i codici emessi prima restano validi).</summary>
    public async Task RestartAsync()
    {
        if (_app is not null)
        {
            return;
        }

        var builder = WebApplication.CreateSlimBuilder();
        // Nessuna configurazione ambientale: vedi TestJwksServer (un appsettings.json di un servizio copiato accanto al progetto
        // di test metterebbe il server su una porta diversa da quella scelta).
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["urls"] = BaseAddress });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls(BaseAddress);
        var app = builder.Build();

        app.MapGet(AuthorizePath, (HttpContext context) =>
        {
            var query = context.Request.Query.ToDictionary(p => p.Key, p => p.Value.ToString(), StringComparer.Ordinal);
            _authorizeRequests.Enqueue(query);

            var redirectUri = query.GetValueOrDefault("redirect_uri");
            if (string.IsNullOrEmpty(redirectUri))
            {
                return Results.BadRequest();
            }

            var state = query.GetValueOrDefault("state");
            var parameters = new Dictionary<string, string?>();
            switch (AuthorizeBehavior)
            {
                case StravaAuthorizeBehavior.Deny:
                    parameters["error"] = "access_denied";
                    parameters["state"] = state;
                    break;
                case StravaAuthorizeBehavior.WrongState:
                    parameters["code"] = IssueCode();
                    parameters["state"] = "tampered-" + Guid.NewGuid().ToString("N");
                    break;
                case StravaAuthorizeBehavior.MissingState:
                    parameters["code"] = IssueCode();
                    break;
                default:
                    parameters["code"] = IssueCode();
                    parameters["state"] = state;
                    break;
            }

            return Results.Redirect(QueryHelpers.AddQueryString(redirectUri, parameters));
        });

        app.MapPost(TokenPath, async (HttpContext context) =>
        {
            var form = context.Request.HasFormContentType
                ? (await context.Request.ReadFormAsync()).ToDictionary(p => p.Key, p => p.Value.ToString(), StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            if (form.GetValueOrDefault("grant_type") == "refresh_token")
            {
                _refreshRequests.Enqueue(new StravaTokenRequest(form, context.Request.ContentType));
                await RespondToRefreshAsync(context, form);
                return;
            }

            _tokenRequests.Enqueue(new StravaTokenRequest(form, context.Request.ContentType));

            var delay = TokenDelay;
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, context.RequestAborted);
            }

            switch (TokenBehavior)
            {
                case StravaTokenBehavior.TooManyRequests:
                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    await context.Response.WriteAsync("{\"message\":\"Rate Limit Exceeded\"}");
                    return;
                case StravaTokenBehavior.ServerError:
                    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                    return;
                case StravaTokenBehavior.AbortConnection:
                    context.Abort();
                    return;
                case StravaTokenBehavior.InvalidBody:
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync("<html>non json</html>");
                    return;
            }

            if (!form.TryGetValue("code", out var code) || !_codes.TryRemove(code, out var athlete))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("{\"message\":\"Bad Request\",\"errors\":[{\"resource\":\"RequestToken\",\"field\":\"code\",\"code\":\"invalid\"}]}");
                return;
            }

            _refreshTokens[athlete.RefreshToken] = athlete;   // da ora vale per i rinnovi
            AcceptAccessToken(athlete.AccessToken);   // e il suo access token vale per l'API (come per l'atleta iniziale)
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(BuildTokenJson(athlete, includeAthlete: TokenBehavior != StravaTokenBehavior.MissingAthlete));
        });

        MapApi(app);
        await app.StartAsync();
        _app = app;
    }

    private async Task RespondToRefreshAsync(HttpContext context, Dictionary<string, string> form)
    {
        var delay = RefreshDelay;
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, context.RequestAborted);
        }

        switch (RefreshBehavior)
        {
            case StravaRefreshBehavior.BadRequest:
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("{\"message\":\"Bad Request\"}");
                return;
            case StravaRefreshBehavior.Unauthorized:
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsync("{\"message\":\"Authorization Error\"}");
                return;
            case StravaRefreshBehavior.TooManyRequests:
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                await context.Response.WriteAsync("{\"message\":\"Rate Limit Exceeded\"}");
                return;
            case StravaRefreshBehavior.ServerError:
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                return;
            case StravaRefreshBehavior.AbortConnection:
                context.Abort();
                return;
            case StravaRefreshBehavior.InvalidBody:
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("<html>non json</html>");
                return;
            case StravaRefreshBehavior.MissingRefreshToken:
                // Risposta anomala: nessuna rotazione (il refresh token presentato resta valido per il tentativo successivo).
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("{\"token_type\":\"Bearer\",\"access_token\":\"acc-senza-refresh\",\"expires_at\":" + DateTimeOffset.UtcNow.AddHours(6).ToUnixTimeSeconds() + "}");
                return;
            case StravaRefreshBehavior.OversizedBody:
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("{\"padding\":\"" + new string('x', (1024 * 1024) + 1024) + "\"}");
                return;
        }

        // Rotazione: il refresh token si consuma (TryRemove e' atomico: due rinnovi con lo stesso token non riescono entrambi).
        if (!form.TryGetValue("refresh_token", out var presented) || !_refreshTokens.TryRemove(presented, out var athlete))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("{\"message\":\"Bad Request\",\"errors\":[{\"resource\":\"RefreshToken\",\"field\":\"refresh_token\",\"code\":\"invalid\"}]}");
            return;
        }

        var access = "acc-" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var refresh = "ref-" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var expiresAt = DateTimeOffset.UtcNow.Add(RefreshedTokenLifetime).ToUnixTimeSeconds();
        _refreshTokens[refresh] = athlete with { AccessToken = access, RefreshToken = refresh, ExpiresAt = expiresAt };
        AcceptAccessToken(access);   // il token emesso da un rinnovo vale per l'API
        _refreshGrants.Enqueue(new StravaRefreshGrant(presented, access, refresh, expiresAt));

        // Come Strava: nessun `athlete` e, di norma, nessun `scope` nella risposta di un rinnovo.
        context.Response.ContentType = "application/json";
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("token_type", "Bearer");
            writer.WriteString("access_token", access);
            writer.WriteNumber("expires_at", expiresAt);
            writer.WriteNumber("expires_in", (long)RefreshedTokenLifetime.TotalSeconds);
            writer.WriteString("refresh_token", refresh);
            if (RefreshScope is { } scope)
            {
                writer.WriteString("scope", scope);
            }

            writer.WriteEndObject();
        }

        await context.Response.WriteAsync(System.Text.Encoding.UTF8.GetString(stream.ToArray()));
    }

    private string IssueCode()
    {
        var code = "code-" + Guid.NewGuid().ToString("N");
        _codes[code] = NextAthlete;
        _issuedCodes.Enqueue(code);
        return code;
    }

    private static string BuildTokenJson(StravaAthleteScript athlete, bool includeAthlete)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("token_type", "Bearer");
            writer.WriteNumber("expires_at", athlete.ExpiresAt);
            writer.WriteNumber("expires_in", 21600);
            writer.WriteString("refresh_token", athlete.RefreshToken);
            writer.WriteString("access_token", athlete.AccessToken);
            if (athlete.Scope is not null)
            {
                writer.WriteString("scope", athlete.Scope);
            }

            if (includeAthlete)
            {
                writer.WriteStartObject("athlete");
                writer.WriteNumber("id", athlete.AthleteId);
                writer.WriteString("username", "atleta");
                writer.WriteString("firstname", athlete.FirstName);
                writer.WriteString("lastname", athlete.LastName);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        FreePortAllocator.Release([_port]);
    }
}
