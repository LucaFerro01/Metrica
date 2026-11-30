using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Metrica.TestInfrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Metrica.Gateway.Tests;

/// <summary>Difetto da introdurre nell'id_token emesso dal finto provider (il gateway deve rifiutare l'accesso).</summary>
public enum IdTokenDefect
{
    None,
    WrongAudience,
    WrongIssuer,
    SignedByOtherKey,
    Expired,
    WrongNonce,
    MissingNonce,
    NonUuidSubject,
}

/// <summary>Una richiesta ricevuta dal finto provider: parametri del modulo o della query, intestazioni di interesse.</summary>
internal sealed record ProviderRequest(
    IReadOnlyDictionary<string, string> Parameters,
    string? ForwardedProto,
    string? Authorization)
{
    public string? this[string name] => Parameters.TryGetValue(name, out var value) ? value : null;
}

/// <summary>
/// Provider OIDC finto in processo (Kestrel su porta preallocata), con il comportamento di <c>identity</c> che interessa al
/// gateway: authorize che reindirizza con codice e <c>state</c> (publico, sotto <c>/api/identity</c>), PKCE S256 verificato,
/// codice monouso, refresh token con rotazione e riuso rifiutato (revoca dell'intera autorizzazione), revoca, JWKS. I token sono
/// firmati con la chiave di un <see cref="TestTokenIssuer"/>. Registra ogni richiesta ricevuta (anche il client secret).
/// </summary>
internal sealed class FakeOidcProvider : IAsyncDisposable
{
    public const string ClientId = "metrica-gateway";
    public const string ClientSecret = "dev_only_gateway_secret";
    public const string PublicRedirectUri = "http://localhost:5173/api/bff/signin-oidc";

    private readonly WebApplication _app;
    private readonly TimeProvider _clock;
    private readonly RSA _signingKey = RSA.Create(2048);
    private readonly object _gate = new();
    private readonly Dictionary<string, CodeGrant> _codes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RefreshGrant> _refreshTokens = new(StringComparer.Ordinal);
    private readonly HashSet<string> _revokedFamilies = [];
    private readonly ConcurrentQueue<ProviderRequest> _authorize = new();
    private readonly ConcurrentQueue<ProviderRequest> _tokens = new();
    private readonly ConcurrentQueue<ProviderRequest> _revocations = new();
    private readonly ConcurrentQueue<string> _issued = new();
    private readonly ConcurrentQueue<string> _accessTokens = new();
    private int _codeExchanges;
    private int _refreshExchanges;

    private FakeOidcProvider(WebApplication app, int port, TimeProvider clock, TestTokenIssuer tokens)
    {
        _app = app;
        _clock = clock;
        Tokens = tokens;
        Origin = $"http://127.0.0.1:{port}";
        _signingKey.ImportFromPem(tokens.PrivateKeyPem);
    }

    public string Origin { get; }

    /// <summary>Issuer pubblico, come in Development ma sull'origine del finto provider: <c>&lt;origine&gt;/api/identity</c>.</summary>
    public string Issuer => Origin + "/api/identity";

    public TestTokenIssuer Tokens { get; }

    public Guid UserId { get; set; } = Guid.NewGuid();

    public string DisplayName { get; set; } = "Mario Rossi";

    public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Ritardo prima di rispondere a un rinnovo: allarga la finestra in cui richieste concorrenti si sovrapporrebbero.</summary>
    public TimeSpan RefreshDelay { get; set; } = TimeSpan.Zero;

    /// <summary>Se vero ogni rinnovo e' rifiutato con <c>invalid_grant</c>.</summary>
    public bool RejectRefresh { get; set; }

    /// <summary>Se valorizzato ogni rinnovo risponde con questo stato HTTP (per esempio 500 o 429) senza ruotare nulla.</summary>
    public int? RefreshHttpStatus { get; set; }

    /// <summary>Ritardo prima di rispondere alla revoca.</summary>
    public TimeSpan RevocationDelay { get; set; } = TimeSpan.Zero;

    public IdTokenDefect IdTokenDefect { get; set; }

    /// <summary>Se vero la revoca risponde 500.</summary>
    public bool FailRevocation { get; set; }

    public IReadOnlyList<string> RegisteredRedirectUris { get; set; } = [PublicRedirectUri, "http://localhost:5080/api/bff/signin-oidc"];

    public IReadOnlyList<ProviderRequest> AuthorizeRequests => [.. _authorize];

    public IReadOnlyList<ProviderRequest> TokenRequests => [.. _tokens];

    public IReadOnlyList<ProviderRequest> RevocationRequests => [.. _revocations];

    /// <summary>Scambi di codice riusciti.</summary>
    public int CodeExchanges => Volatile.Read(ref _codeExchanges);

    /// <summary>Rinnovi riusciti.</summary>
    public int RefreshExchanges => Volatile.Read(ref _refreshExchanges);

    /// <summary>Ogni token (access, refresh, id) emesso da quando il provider e' partito.</summary>
    public IReadOnlyList<string> IssuedTokens => [.. _issued];

    /// <summary>Ultimo access token emesso (quello che il gateway deve inoltrare ai servizi).</summary>
    public string LastAccessToken => _accessTokens.Last();

    /// <summary>Ultimo refresh token emesso.</summary>
    public string LastRefreshToken => _issued.Where(t => t.StartsWith("rt-", StringComparison.Ordinal)).Last();

    public static async Task<FakeOidcProvider> StartAsync(TimeProvider? clock = null)
    {
        var builder = WebApplication.CreateBuilder();
        // Niente configurazione ereditata: la cartella dei binari contiene l'appsettings.json del gateway (Kestrel su localhost:5080).
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        // Porta 0: la sceglie il sistema operativo al momento del bind (nessuna porta "prenotata e rilasciata" che un altro processo
        // o un altro server di prova potrebbe prendere nel frattempo). L'issuer dei token dipende dalla porta: si crea dopo l'avvio.
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        FakeOidcProvider? provider = null;
        app.MapGet("/api/identity/connect/authorize", (HttpContext context) => provider!.Authorize(context));
        app.MapPost("/connect/token", (Delegate)((HttpContext context) => provider!.TokenAsync(context)));
        app.MapPost("/connect/revocation", (Delegate)((HttpContext context) => provider!.RevokeAsync(context)));
        app.MapGet("/.well-known/jwks", () => Results.Content(provider!.Tokens.JwksJson, "application/json"));
        await app.StartAsync();

        var port = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
        var tokens = new TestTokenIssuer(issuer: $"http://127.0.0.1:{port}/api/identity");
        provider = new FakeOidcProvider(app, port, clock ?? TimeProvider.System, tokens);
        return provider;
    }

    // Come identity: un errore di authorize e' un 400 locale in text/plain, mai un redirect con error=.
    private IResult Authorize(HttpContext context)
    {
        var parameters = context.Request.Query.ToDictionary(q => q.Key, q => q.Value.ToString(), StringComparer.Ordinal);
        var request = Record(_authorize, context, parameters);

        if (request["client_id"] != ClientId
            || request["response_type"] != "code"
            || request["redirect_uri"] is not { } redirectUri
            || !RegisteredRedirectUris.Contains(redirectUri)
            || request["code_challenge_method"] != "S256"
            || string.IsNullOrEmpty(request["code_challenge"])
            || string.IsNullOrEmpty(request["state"]))
        {
            return Results.Text("invalid_request", "text/plain", statusCode: 400);
        }

        var code = "code-" + Random();
        lock (_gate)
        {
            _codes[code] = new CodeGrant(request["code_challenge"]!, request["nonce"], redirectUri, request["scope"] ?? string.Empty);
        }

        return Results.Redirect($"{redirectUri}?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(request["state"]!)}");
    }

    private async Task<IResult> TokenAsync(HttpContext context)
    {
        var form = await ReadFormAsync(context);
        var request = Record(_tokens, context, form);
        if (!AuthenticateClient(context, form))
        {
            return Error("invalid_client", 401);
        }

        switch (request["grant_type"])
        {
            case "authorization_code":
                return ExchangeCode(request);
            case "refresh_token":
                return await RefreshAsync(request);
            default:
                return Error("unsupported_grant_type", 400);
        }
    }

    private IResult ExchangeCode(ProviderRequest request)
    {
        CodeGrant? grant;
        lock (_gate)
        {
            if (request["code"] is not { } code || !_codes.Remove(code, out grant))
            {
                return Error("invalid_grant", 400); // sconosciuto o gia' usato: il codice e' monouso
            }
        }

        var verifier = request["code_verifier"];
        var challenge = verifier is null ? null : Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        if (challenge != grant.CodeChallenge || request["redirect_uri"] != grant.RedirectUri)
        {
            return Error("invalid_grant", 400);
        }

        Interlocked.Increment(ref _codeExchanges);
        var family = Guid.NewGuid().ToString("N");
        var refresh = NewRefreshToken(family);
        var response = new Dictionary<string, object>
        {
            ["token_type"] = "Bearer",
            ["access_token"] = NewAccessToken(),
            ["expires_in"] = (int)AccessTokenLifetime.TotalSeconds,
            ["refresh_token"] = refresh,
            ["id_token"] = NewIdToken(grant.Nonce),
            ["scope"] = grant.Scope,
        };
        _issued.Enqueue((string)response["access_token"]);
        _accessTokens.Enqueue((string)response["access_token"]);
        _issued.Enqueue((string)response["id_token"]);
        return Results.Json(response);
    }

    private async Task<IResult> RefreshAsync(ProviderRequest request)
    {
        if (RefreshDelay > TimeSpan.Zero)
        {
            await Task.Delay(RefreshDelay);
        }

        if (RefreshHttpStatus is { } status)
        {
            return Results.StatusCode(status);
        }

        string family;
        lock (_gate)
        {
            if (RejectRefresh
                || request["refresh_token"] is not { } token
                || !_refreshTokens.TryGetValue(token, out var grant)
                || _revokedFamilies.Contains(grant.Family))
            {
                return Error("invalid_grant", 400);
            }

            if (grant.Rotated)
            {
                _revokedFamilies.Add(grant.Family); // riuso di un token gia' ruotato: si revoca l'intera autorizzazione
                return Error("invalid_grant", 400);
            }

            grant.Rotated = true;
            family = grant.Family;
        }

        Interlocked.Increment(ref _refreshExchanges);
        var response = new Dictionary<string, object>
        {
            ["token_type"] = "Bearer",
            ["access_token"] = NewAccessToken(),
            ["expires_in"] = (int)AccessTokenLifetime.TotalSeconds,
            ["refresh_token"] = NewRefreshToken(family),
        };
        _issued.Enqueue((string)response["access_token"]);
        _accessTokens.Enqueue((string)response["access_token"]);
        return Results.Json(response);
    }

    private async Task<IResult> RevokeAsync(HttpContext context)
    {
        var form = await ReadFormAsync(context);
        var request = Record(_revocations, context, form);
        if (RevocationDelay > TimeSpan.Zero)
        {
            await Task.Delay(RevocationDelay);
        }

        if (!AuthenticateClient(context, form))
        {
            return Error("invalid_client", 401);
        }

        if (FailRevocation)
        {
            return Results.StatusCode(500);
        }

        lock (_gate)
        {
            if (request["token"] is { } token && _refreshTokens.TryGetValue(token, out var grant))
            {
                _revokedFamilies.Add(grant.Family);
            }
        }

        return Results.Ok();
    }

    private static bool AuthenticateClient(HttpContext context, IReadOnlyDictionary<string, string> form) =>
        form.GetValueOrDefault("client_id") == ClientId && form.GetValueOrDefault("client_secret") == ClientSecret;

    private static async Task<Dictionary<string, string>> ReadFormAsync(HttpContext context) =>
        (await context.Request.ReadFormAsync()).ToDictionary(f => f.Key, f => f.Value.ToString(), StringComparer.Ordinal);

    private static ProviderRequest Record(ConcurrentQueue<ProviderRequest> queue, HttpContext context, Dictionary<string, string> parameters)
    {
        var request = new ProviderRequest(
            parameters,
            context.Request.Headers.TryGetValue("X-Forwarded-Proto", out var proto) ? proto.ToString() : null,
            context.Request.Headers.Authorization.ToString() is { Length: > 0 } auth ? auth : null);
        queue.Enqueue(request);
        return request;
    }

    private static IResult Error(string code, int status) => Results.Json(new { error = code }, statusCode: status);

    private string NewAccessToken() =>
        Tokens.Create(UserId, "metrica-activities", AccessTokenLifetime, name: DisplayName, now: _clock.GetUtcNow());

    private string NewRefreshToken(string family)
    {
        var token = "rt-" + Random();
        lock (_gate)
        {
            _refreshTokens[token] = new RefreshGrant(family);
        }

        _issued.Enqueue(token);
        return token;
    }

    // L'id_token e' validato dal gestore OIDC con l'orologio vero del processo: si firma con quello (il gateway non lo rilegge).
    private string NewIdToken(string? nonce)
    {
        var defect = IdTokenDefect;
        var now = DateTime.UtcNow;
        var claims = new Dictionary<string, object>
        {
            ["sub"] = defect == IdTokenDefect.NonUuidSubject ? "non-un-uuid" : UserId.ToString(),
            ["name"] = DisplayName,
        };
        if (defect == IdTokenDefect.WrongNonce)
        {
            claims["nonce"] = "nonce-sbagliato";
        }
        else if (nonce is not null && defect != IdTokenDefect.MissingNonce)
        {
            claims["nonce"] = nonce;
        }

        using var otherKey = RSA.Create(2048);
        var signingKey = defect == IdTokenDefect.SignedByOtherKey ? otherKey : _signingKey;
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = defect == IdTokenDefect.WrongIssuer ? "http://attaccante.invalid/api/identity" : Issuer,
            Audience = defect == IdTokenDefect.WrongAudience ? "altro-client" : ClientId,
            IssuedAt = defect == IdTokenDefect.Expired ? now.AddHours(-2) : now,
            NotBefore = defect == IdTokenDefect.Expired ? now.AddHours(-2) : now.AddMinutes(-1),
            Expires = defect == IdTokenDefect.Expired ? now.AddHours(-1) : now.AddHours(1),
            Claims = claims,
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(signingKey) { KeyId = Tokens.KeyId }, SecurityAlgorithms.RsaSha256),
        };
        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    private static string Random() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(24));

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        _signingKey.Dispose();
        Tokens.Dispose();
    }

    private sealed record CodeGrant(string CodeChallenge, string? Nonce, string RedirectUri, string Scope);

    private sealed class RefreshGrant(string family)
    {
        public string Family { get; } = family;

        public bool Rotated { get; set; }
    }
}
