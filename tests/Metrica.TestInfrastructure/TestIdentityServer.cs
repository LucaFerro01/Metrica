using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Metrica.TestInfrastructure;

/// <summary>Come risponde <see cref="TestIdentityServer"/> a <c>POST /connect/token</c> (token di servizio).</summary>
public enum IdentityTokenBehavior
{
    /// <summary>200 con un token di servizio nuovo.</summary>
    Normal,

    /// <summary>401 <c>invalid_client</c>.</summary>
    InvalidClient,

    /// <summary>500.</summary>
    ServerError,

    /// <summary>Chiude la connessione senza rispondere.</summary>
    AbortConnection,

    /// <summary>200 con un corpo che non e' JSON.</summary>
    InvalidBody,
}

/// <summary>Risposta difettosa data alla prossima richiesta a <c>/internal/strava/*</c> (<see cref="TestIdentityServer.EnqueueInternalFault"/>).</summary>
public enum IdentityInternalFault
{
    /// <summary>401 (ad esempio token di servizio scaduto).</summary>
    Unauthorized,

    /// <summary>503 <c>temporarily-unavailable</c>.</summary>
    Unavailable,

    /// <summary>500.</summary>
    ServerError,

    /// <summary>429.</summary>
    TooManyRequests,

    /// <summary>Chiude la connessione senza rispondere.</summary>
    AbortConnection,

    /// <summary>200 con un corpo che non e' JSON.</summary>
    InvalidBody,

    /// <summary>302 verso un altro indirizzo (che il client non deve seguire).</summary>
    Redirect,

    /// <summary>404 con corpo vuoto (come un gateway o un percorso sbagliato: non e' un dato di identity).</summary>
    PlainNotFound,

    /// <summary>404 <c>ProblemDetails</c> di un tipo che l'endpoint non usa.</summary>
    OtherNotFound,
}

/// <summary>Esito di <c>POST /internal/strava/tokens</c> per un utente.</summary>
public enum IdentityTokenOutcome
{
    /// <summary>200 con i token impostati.</summary>
    Ok,

    /// <summary>404 <c>not-linked</c>.</summary>
    NotLinked,

    /// <summary>409 <c>reauth-required</c>.</summary>
    ReauthRequired,

    /// <summary>503 <c>temporarily-unavailable</c>.</summary>
    Unavailable,
}

/// <summary>Una richiesta ricevuta da <see cref="TestIdentityServer"/>: <see cref="Authorization"/> e' il valore grezzo dell'intestazione.</summary>
public sealed record IdentityRequest(string Method, string Path, string? Authorization, string? ForwardedProto, string Body);

/// <summary>
/// Finto <c>identity</c> in processo (Kestrel su una porta fissa): <c>POST /connect/token</c> (<c>client_credentials</c> per il client
/// atteso, con scope <c>identity-internal</c>) e gli endpoint interni <c>POST /internal/strava/tokens</c>,
/// <c>GET /internal/strava/athletes/{id}</c>, <c>POST /internal/strava/deauthorized</c> con il contratto di <c>identity</c> (corpi camelCase,
/// errori <c>ProblemDetails</c> <c>urn:metrica:problem:*</c>). Gli endpoint interni accettano solo i token di servizio emessi e non revocati
/// (<see cref="RevokeServiceTokens"/>). Risposte impostabili, contatori e registro delle richieste per i test dei client.
/// </summary>
public sealed class TestIdentityServer : IAsyncDisposable
{
    public const string ClientId = "metrica-ingestion";
    public const string DefaultClientSecret = "test-ingestion-client-secret-0123456789abcdef";
    public const string InternalScope = "identity-internal";
    public const string TokenPath = "/connect/token";

    private readonly int _port;
    private readonly ConcurrentDictionary<string, byte> _serviceTokens = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<IdentityRequest> _tokenRequests = new();
    private readonly ConcurrentQueue<IReadOnlyDictionary<string, string>> _tokenForms = new();
    private readonly ConcurrentQueue<IdentityRequest> _internalRequests = new();
    private readonly ConcurrentQueue<IdentityInternalFault> _faults = new();
    private readonly ConcurrentDictionary<Guid, (IdentityTokenOutcome Outcome, StravaAthleteScript? Athlete)> _users = new();
    private readonly ConcurrentDictionary<long, Guid> _athletes = new();
    private readonly ConcurrentDictionary<Guid, ConcurrentQueue<StravaAthleteScript>> _nextTokens = new();
    private readonly ConcurrentQueue<long> _deauthorized = new();
    private readonly ConcurrentQueue<string> _issuedHistory = new();
    private WebApplication? _app;
    private int _tokenBehavior = (int)IdentityTokenBehavior.Normal;
    private long _serviceTokenLifetimeSeconds = 3600;
    private int _requireForwardedProto;
    private int _tokenCounter;
    private string _clientSecret = DefaultClientSecret;

    private TestIdentityServer(int port) => _port = port;

    /// <summary>Indirizzo base (valore di <c>Identity:InternalAddress</c> nei test): <c>http://127.0.0.1:porta</c>.</summary>
    public string BaseAddress => $"http://127.0.0.1:{_port}";

    public string TokenEndpoint => BaseAddress + TokenPath;

    /// <summary>Segreto che il finto si aspetta dal client (<c>Identity:ClientSecret</c>).</summary>
    public string ClientSecret
    {
        get => Volatile.Read(ref _clientSecret);
        set => Volatile.Write(ref _clientSecret, value);
    }

    public IdentityTokenBehavior TokenBehavior
    {
        get => (IdentityTokenBehavior)Volatile.Read(ref _tokenBehavior);
        set => Volatile.Write(ref _tokenBehavior, (int)value);
    }

    /// <summary>Durata dichiarata (<c>expires_in</c>, secondi) dei token di servizio emessi da ora in poi (predefinito 3600).</summary>
    public long ServiceTokenLifetimeSeconds
    {
        get => Volatile.Read(ref _serviceTokenLifetimeSeconds);
        set => Volatile.Write(ref _serviceTokenLifetimeSeconds, value);
    }

    /// <summary>Se vero il finto rifiuta (400) le richieste senza <c>X-Forwarded-Proto: https</c>, come <c>identity</c> fuori da Development (DEC-022).</summary>
    public bool RequireForwardedProto
    {
        get => Volatile.Read(ref _requireForwardedProto) == 1;
        set => Volatile.Write(ref _requireForwardedProto, value ? 1 : 0);
    }

    /// <summary>Ogni richiesta a <c>/connect/token</c> (il corpo contiene il segreto del client: i test lo cercano nei log).</summary>
    public IReadOnlyList<IdentityRequest> TokenRequests => [.. _tokenRequests];

    /// <summary>I campi del modulo di ogni richiesta a <c>/connect/token</c>, in ordine.</summary>
    public IReadOnlyList<IReadOnlyDictionary<string, string>> TokenForms => [.. _tokenForms];

    public int TokenRequestCount => _tokenRequests.Count;

    /// <summary>Ogni richiesta a <c>/internal/strava/*</c>, anche quelle rifiutate.</summary>
    public IReadOnlyList<IdentityRequest> InternalRequests => [.. _internalRequests];

    public int InternalRequestCount => _internalRequests.Count;

    /// <summary>Gli id atleta per cui e' arrivata una <c>deauthorized</c> andata a buon fine, in ordine.</summary>
    public IReadOnlyList<long> DeauthorizedAthletes => [.. _deauthorized];

    /// <summary>I token di servizio emessi e ancora validi (non revocati), in ordine non garantito.</summary>
    public IReadOnlyList<string> IssuedServiceTokens => [.. _serviceTokens.Keys];

    /// <summary>Ogni token di servizio mai emesso, anche se poi revocato: i test di privacy li cercano nei log.</summary>
    public IReadOnlyList<string> AllIssuedServiceTokens => [.. _issuedHistory];

    /// <summary>Invalida tutti i token di servizio emessi: gli endpoint interni rispondono 401 a chi li usa (il client deve chiederne uno nuovo).</summary>
    public void RevokeServiceTokens() => _serviceTokens.Clear();

    /// <summary>Accoda una risposta difettosa per la prossima richiesta a <c>/internal/strava/*</c>.</summary>
    public void EnqueueInternalFault(IdentityInternalFault fault) => _faults.Enqueue(fault);

    /// <summary>Imposta cosa risponde <c>/internal/strava/tokens</c> per <paramref name="userId"/> (predefinito: <c>not-linked</c>).</summary>
    public void SetUser(Guid userId, IdentityTokenOutcome outcome, StravaAthleteScript? athlete = null) => _users[userId] = (outcome, athlete);

    /// <summary>Collega l'utente a un atleta con i token di <paramref name="athlete"/> (e fa valere l'atleta per <c>athletes/{id}</c>).</summary>
    public void LinkUser(Guid userId, StravaAthleteScript athlete)
    {
        _users[userId] = (IdentityTokenOutcome.Ok, athlete);
        _athletes[athlete.AthleteId] = userId;
    }

    /// <summary>Le prossime risposte di <c>tokens</c> per <paramref name="userId"/> portano questi token, una per richiesta (poi torna quello di <see cref="LinkUser"/>): simula un rinnovo.</summary>
    public void EnqueueUserTokens(Guid userId, params StravaAthleteScript[] athletes)
    {
        var queue = _nextTokens.GetOrAdd(userId, _ => new ConcurrentQueue<StravaAthleteScript>());
        foreach (var athlete in athletes)
        {
            queue.Enqueue(athlete);
        }
    }

    /// <summary>Fa valere <c>athletes/{athleteId}</c> per <paramref name="userId"/>.</summary>
    public void LinkAthlete(long athleteId, Guid userId) => _athletes[athleteId] = userId;

    public static async Task<TestIdentityServer> StartAsync()
    {
        var server = new TestIdentityServer(FreePortAllocator.Allocate(1)[0]);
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

    /// <summary>Riaccende il server sulla stessa porta (i token emessi prima restano validi).</summary>
    public async Task RestartAsync()
    {
        if (_app is not null)
        {
            return;
        }

        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["urls"] = BaseAddress });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls(BaseAddress);
        var app = builder.Build();

        app.MapPost(TokenPath, TokenAsync);
        app.MapPost("/internal/strava/tokens", async (HttpContext context) => await InternalAsync(context, TokensAsync));
        app.MapGet("/internal/strava/athletes/{athleteId}", async (HttpContext context) => await InternalAsync(context, AthleteAsync));
        app.MapPost("/internal/strava/deauthorized", async (HttpContext context) => await InternalAsync(context, DeauthorizedAsync));

        await app.StartAsync();
        _app = app;
    }

    private async Task TokenAsync(HttpContext context)
    {
        var form = context.Request.HasFormContentType
            ? (await context.Request.ReadFormAsync()).ToDictionary(p => p.Key, p => p.Value.ToString(), StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        var body = string.Join('&', form.Select(kv => kv.Key + "=" + kv.Value));
        _tokenRequests.Enqueue(Record(context, body));
        _tokenForms.Enqueue(form);

        if (RequireForwardedProto && context.Request.Headers["X-Forwarded-Proto"] != "https")
        {
            await WriteAsync(context, StatusCodes.Status400BadRequest, "{\"error\":\"invalid_request\",\"error_description\":\"Transport security required.\"}");
            return;
        }

        switch (TokenBehavior)
        {
            case IdentityTokenBehavior.ServerError:
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                return;
            case IdentityTokenBehavior.AbortConnection:
                context.Abort();
                return;
            case IdentityTokenBehavior.InvalidBody:
                await WriteAsync(context, StatusCodes.Status200OK, "<html>non json</html>");
                return;
        }

        if (TokenBehavior == IdentityTokenBehavior.InvalidClient
            || form.GetValueOrDefault("grant_type") != "client_credentials"
            || form.GetValueOrDefault("client_id") != ClientId
            || form.GetValueOrDefault("client_secret") != ClientSecret
            || (form.TryGetValue("scope", out var scope) && scope != InternalScope))
        {
            await WriteAsync(context, StatusCodes.Status401Unauthorized, "{\"error\":\"invalid_client\"}");
            return;
        }

        var token = "svc-" + Interlocked.Increment(ref _tokenCounter).ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N");
        _serviceTokens[token] = 0;
        _issuedHistory.Enqueue(token);
        var json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["access_token"] = token,
            ["token_type"] = "Bearer",
            ["expires_in"] = ServiceTokenLifetimeSeconds,
            ["scope"] = InternalScope,
        });
        await WriteAsync(context, StatusCodes.Status200OK, json);
    }

    private async Task InternalAsync(HttpContext context, Func<HttpContext, string, Task> handler)
    {
        string body;
        using (var reader = new StreamReader(context.Request.Body))
        {
            body = await reader.ReadToEndAsync();
        }

        _internalRequests.Enqueue(Record(context, body));

        if (_faults.TryDequeue(out var fault))
        {
            switch (fault)
            {
                case IdentityInternalFault.Unauthorized:
                    await Problem(context, StatusCodes.Status401Unauthorized, "unauthorized-caller");
                    return;
                case IdentityInternalFault.Unavailable:
                    await Problem(context, StatusCodes.Status503ServiceUnavailable, "temporarily-unavailable");
                    return;
                case IdentityInternalFault.ServerError:
                    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                    return;
                case IdentityInternalFault.TooManyRequests:
                    await Problem(context, StatusCodes.Status429TooManyRequests, "rate-limited");
                    return;
                case IdentityInternalFault.AbortConnection:
                    context.Abort();
                    return;
                case IdentityInternalFault.InvalidBody:
                    await WriteAsync(context, StatusCodes.Status200OK, "<html>non json</html>");
                    return;
                case IdentityInternalFault.PlainNotFound:
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                case IdentityInternalFault.OtherNotFound:
                    await Problem(context, StatusCodes.Status404NotFound, "altro-tipo");
                    return;
                case IdentityInternalFault.Redirect:
                    context.Response.Redirect(BaseAddress + "/altrove?token=SEGRETO-DEL-REDIRECT");
                    return;
            }
        }

        var authorization = context.Request.Headers.Authorization.ToString();
        var bearer = authorization.StartsWith("Bearer ", StringComparison.Ordinal) ? authorization["Bearer ".Length..] : null;
        if (bearer is null || !_serviceTokens.ContainsKey(bearer))
        {
            await Problem(context, StatusCodes.Status401Unauthorized, "unauthorized-caller");
            return;
        }

        await handler(context, body);
    }

    private async Task TokensAsync(HttpContext context, string body)
    {
        Guid userId;
        try
        {
            using var document = JsonDocument.Parse(body);
            userId = document.RootElement.GetProperty("userId").GetGuid();
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            await Problem(context, StatusCodes.Status400BadRequest, "invalid-request");
            return;
        }

        if (!_users.TryGetValue(userId, out var user))
        {
            await Problem(context, StatusCodes.Status404NotFound, "not-linked");
            return;
        }

        switch (user.Outcome)
        {
            case IdentityTokenOutcome.NotLinked:
                await Problem(context, StatusCodes.Status404NotFound, "not-linked");
                return;
            case IdentityTokenOutcome.ReauthRequired:
                await Problem(context, StatusCodes.Status409Conflict, "reauth-required");
                return;
            case IdentityTokenOutcome.Unavailable:
                await Problem(context, StatusCodes.Status503ServiceUnavailable, "temporarily-unavailable");
                return;
        }

        var athlete = user.Athlete ?? throw new InvalidOperationException("Un utente 'Ok' richiede un atleta.");
        if (_nextTokens.TryGetValue(userId, out var queue) && queue.TryDequeue(out var next))
        {
            athlete = next;
        }

        var json = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["accessToken"] = athlete.AccessToken,
            ["athleteId"] = athlete.AthleteId,
            ["scope"] = athlete.Scope ?? string.Empty,
            ["expiresAt"] = DateTimeOffset.FromUnixTimeSeconds(athlete.ExpiresAt),
        });
        await WriteAsync(context, StatusCodes.Status200OK, json);
    }

    private async Task AthleteAsync(HttpContext context, string body)
    {
        var raw = context.Request.RouteValues["athleteId"]?.ToString();
        if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var athleteId) || athleteId <= 0)
        {
            await Problem(context, StatusCodes.Status400BadRequest, "invalid-request");
            return;
        }

        if (!_athletes.TryGetValue(athleteId, out var userId))
        {
            await Problem(context, StatusCodes.Status404NotFound, "not-found");
            return;
        }

        await WriteAsync(context, StatusCodes.Status200OK, JsonSerializer.Serialize(new Dictionary<string, object> { ["userId"] = userId }));
    }

    private async Task DeauthorizedAsync(HttpContext context, string body)
    {
        long athleteId;
        try
        {
            using var document = JsonDocument.Parse(body);
            athleteId = document.RootElement.GetProperty("athleteId").GetInt64();
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            await Problem(context, StatusCodes.Status400BadRequest, "invalid-request");
            return;
        }

        if (athleteId <= 0 || !_athletes.ContainsKey(athleteId))
        {
            await Problem(context, athleteId <= 0 ? StatusCodes.Status400BadRequest : StatusCodes.Status404NotFound, athleteId <= 0 ? "invalid-request" : "not-found");
            return;
        }

        _deauthorized.Enqueue(athleteId);
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private static IdentityRequest Record(HttpContext context, string body)
    {
        var authorization = context.Request.Headers.Authorization.ToString();
        var forwarded = context.Request.Headers["X-Forwarded-Proto"].ToString();
        return new IdentityRequest(
            context.Request.Method,
            context.Request.Path.Value ?? string.Empty,
            authorization.Length == 0 ? null : authorization,
            forwarded.Length == 0 ? null : forwarded,
            body);
    }

    private static async Task Problem(HttpContext context, int status, string code)
    {
        context.Response.ContentType = "application/problem+json";
        context.Response.StatusCode = status;
        var json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = "urn:metrica:problem:" + code,
            ["title"] = code,
            ["status"] = status,
            ["detail"] = "Testo fisso del finto identity.",
        });
        await context.Response.WriteAsync(json);
    }

    private static async Task WriteAsync(HttpContext context, int status, string json)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(json);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        FreePortAllocator.Release([_port]);
    }
}
