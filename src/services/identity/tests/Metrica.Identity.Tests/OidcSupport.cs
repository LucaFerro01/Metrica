using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;

namespace Metrica.Identity.Tests;

/// <summary>Valori di prova del server OIDC (T06): nessun segreto reale, chiavi RSA effimere create a ogni esecuzione.</summary>
internal static class OidcTestValues
{
    public const string IssuerKey = "Auth:Issuer";

    /// <summary>Issuer di sviluppo: il percorso <c>/api/identity</c> e' quello con cui il gateway espone identity.</summary>
    public const string Issuer = "http://localhost:5173/api/identity";

    public const string ProductionIssuer = "https://identity.example.test/api/identity";

    public const string ClientId = "metrica-gateway";

    public const string ClientSecret = "test-only-gateway-secret-0123456789";

    public const string RedirectUri = "http://localhost:5173/api/bff/signin-oidc";

    public const string SecondRedirectUri = "http://localhost:5080/api/bff/signin-oidc";

    public const string PostLogoutUri = "http://localhost:5173/";

    public const string ProductionRedirectUri = "https://app.example.test/api/bff/signin-oidc";

    public const string ProductionPostLogoutUri = "https://app.example.test/";

    public const string AllScopes = "openid profile offline_access activities ingestion analytics training-plan";

    private static readonly Lazy<string> SigningPem = new(NewPemCore);
    private static readonly Lazy<string> EncryptionPem = new(NewPemCore);

    /// <summary>
    /// PEM RSA 2048 effimero. Per non generare una chiave per ogni host di prova se ne creano due per esecuzione e le si
    /// alterna: i test che hanno bisogno di chiavi proprie le passano a mano.
    /// </summary>
    public static string SigningPemValue => SigningPem.Value;

    public static string EncryptionPemValue => EncryptionPem.Value;

    public static string FreshPem() => NewPemCore();

    private static string NewPemCore()
    {
        using var rsa = RSA.Create(2048);
        return rsa.ExportPkcs8PrivateKeyPem();
    }
}

/// <summary>Coppia verificatore/sfida di PKCE (S256).</summary>
internal sealed record Pkce(string Verifier, string Challenge)
{
    public static Pkce New()
    {
        var verifier = Base64UrlTextEncoder.Encode(RandomNumberGenerator.GetBytes(48));
        return new Pkce(verifier, Base64UrlTextEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }
}

/// <summary>I token restituiti da <c>/connect/token</c>, con il decoder dei JWT (solo lettura, nessuna verifica).</summary>
internal sealed record Tokens(string AccessToken, string RefreshToken, string IdToken, JsonElement Raw)
{
    public JsonElement AccessHeader => Header(AccessToken);

    public JsonElement AccessPayload => Payload(AccessToken);

    public JsonElement IdPayload => Payload(IdToken);

    public static JsonElement Header(string jwt) => Decode(jwt, 0);

    public static JsonElement Payload(string jwt) => Decode(jwt, 1);

    private static JsonElement Decode(string jwt, int part)
    {
        var parts = jwt.Split('.');
        Assert.Equal(3, parts.Length);
        return JsonDocument.Parse(Base64UrlTextEncoder.Decode(parts[part])).RootElement.Clone();
    }
}

/// <summary>Il flusso codice + PKCE come lo fa il gateway, a passi (richieste HTTP vere, redirect seguiti a mano).</summary>
internal static class OidcFlow
{
    public static string AuthorizeUrl(
        Pkce? pkce,
        string state = "stato-di-prova",
        string redirectUri = OidcTestValues.RedirectUri,
        string clientId = OidcTestValues.ClientId,
        string scope = OidcTestValues.AllScopes,
        string? codeChallengeMethod = "S256",
        IEnumerable<KeyValuePair<string, string?>>? extra = null)
    {
        var query = new List<KeyValuePair<string, string?>>
        {
            new("client_id", clientId),
            new("redirect_uri", redirectUri),
            new("response_type", "code"),
            new("scope", scope),
            new("state", state),
            new("nonce", "nonce-di-prova"),
        };
        if (pkce is not null)
        {
            query.Add(new("code_challenge", pkce.Challenge));
            if (codeChallengeMethod is not null)
            {
                query.Add(new("code_challenge_method", codeChallengeMethod));
            }
        }

        query.AddRange(extra ?? []);
        return QueryHelpers.AddQueryString("/connect/authorize", query);
    }

    /// <summary>GET dell'endpoint di autorizzazione con la sessione di <paramref name="session"/> (senza seguire i redirect).</summary>
    public static Task<Reply> AuthorizeAsync(AccountClient session, Pkce? pkce, string state = "stato-di-prova", string redirectUri = OidcTestValues.RedirectUri, string scope = OidcTestValues.AllScopes) =>
        session.GetAsync(AuthorizeUrl(pkce, state, redirectUri, scope: scope));

    /// <summary>Il parametro <paramref name="name"/> della <c>Location</c> di un redirect (query).</summary>
    public static string? LocationParameter(Reply reply, string name)
    {
        var location = reply.Header("Location") ?? throw new InvalidOperationException("nessuna Location");
        var query = QueryHelpers.ParseQuery(new Uri(new Uri("http://localhost"), location).Query);
        return query.TryGetValue(name, out var values) ? values.ToString() : null;
    }

    public static Task<Reply> TokenRequestAsync(AccountClient client, IEnumerable<KeyValuePair<string, string>> form) =>
        client.SendAsync(HttpMethod.Post, "/connect/token", new FormUrlEncodedContent(form));

    public static Task<Reply> ExchangeAsync(
        AccountClient client,
        string code,
        string verifier,
        string redirectUri = OidcTestValues.RedirectUri,
        string clientSecret = OidcTestValues.ClientSecret) =>
        TokenRequestAsync(client, new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["client_id"] = OidcTestValues.ClientId,
            ["client_secret"] = clientSecret,
            ["code_verifier"] = verifier,
        });

    public static Task<Reply> RefreshAsync(AccountClient client, string refreshToken, string clientSecret = OidcTestValues.ClientSecret) =>
        TokenRequestAsync(client, new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = OidcTestValues.ClientId,
            ["client_secret"] = clientSecret,
        });

    public static Task<Reply> RevokeAsync(AccountClient client, string token, string tokenTypeHint = "refresh_token", string clientSecret = OidcTestValues.ClientSecret) =>
        client.SendAsync(
            HttpMethod.Post,
            "/connect/revocation",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["token"] = token,
                ["token_type_hint"] = tokenTypeHint,
                ["client_id"] = OidcTestValues.ClientId,
                ["client_secret"] = clientSecret,
            }));

    public static Tokens ParseTokens(Reply reply)
    {
        Assert.True(reply.Code == 200, $"/connect/token ha risposto {reply.Code}: {reply.Body}");
        var json = reply.Json();
        return new Tokens(
            json.GetProperty("access_token").GetString()!,
            json.TryGetProperty("refresh_token", out var refresh) ? refresh.GetString()! : string.Empty,
            json.TryGetProperty("id_token", out var idToken) ? idToken.GetString()! : string.Empty,
            json.Clone());
    }

    /// <summary>
    /// Accesso completo di una sessione di identity gia' aperta (<paramref name="session"/> ha il cookie): autorizzazione,
    /// codice, scambio. Ogni sessione del gateway e' un'autorizzazione distinta.
    /// </summary>
    public static async Task<Tokens> SignInAsync(AccountClient session, AccountClient anonymous, string state = "stato-di-prova")
    {
        var pkce = Pkce.New();
        var authorize = await AuthorizeAsync(session, pkce, state);
        Assert.True(authorize.Code == 302, $"authorize ha risposto {authorize.Code}: {authorize.Body}");
        var code = LocationParameter(authorize, "code") ?? throw new InvalidOperationException("nessun codice nella Location");
        return ParseTokens(await ExchangeAsync(anonymous, code, pkce.Verifier));
    }
}

/// <summary>Righe di <c>oidc_authorizations</c> e <c>oidc_tokens</c> lette con il ruolo amministratore.</summary>
internal static class OidcDb
{
    public static async Task<IReadOnlyList<string>> AuthorizationStatusesAsync(string adminConnectionString, Guid userId) =>
        await ColumnAsync(adminConnectionString, "SELECT coalesce(status, '') FROM identity.oidc_authorizations WHERE subject = @v ORDER BY creation_date", userId.ToString("D"));

    /// <summary>Stato dei token (di un tipo, se indicato: <c>refresh_token</c>, <c>access_token</c>... il tipo e' un URN che termina cosi') dell'utente.</summary>
    public static async Task<IReadOnlyList<string>> TokenStatusesAsync(string adminConnectionString, Guid userId, string? type = null) =>
        await ColumnAsync(
            adminConnectionString,
            "SELECT coalesce(status, '') FROM identity.oidc_tokens WHERE subject = @v" + (type is null ? string.Empty : $" AND type LIKE '%{type}'") + " ORDER BY creation_date",
            userId.ToString("D"));

    public static async Task<IReadOnlyList<string>> ColumnAsync(string adminConnectionString, string sql, object value)
    {
        await using var connection = new Npgsql.NpgsqlConnection(adminConnectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("v", value);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }
}

/// <summary>
/// Endpoint di prova che simulano richieste HTTP errate (eccezione di Kestrel e stato 413/415 senza corpo) sotto
/// <c>/account</c> e sotto <c>/connect</c>: le prime diventano <c>malformed-request</c>, le seconde non si toccano.
/// </summary>
internal sealed class BadRequestStartupFilter : Microsoft.AspNetCore.Hosting.IStartupFilter
{
    public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next) => app =>
    {
        next(app);
        app.UseRouting();
        app.UseEndpoints(endpoints =>
        {
            foreach (var root in new[] { "/account", "/connect" })
            {
                endpoints.MapGet(root + "/__test/bad", (Microsoft.AspNetCore.Http.HttpContext _) =>
                    throw new Microsoft.AspNetCore.Http.BadHttpRequestException("richiesta errata di prova", 413));
                endpoints.MapGet(root + "/__test/413", () => Microsoft.AspNetCore.Http.Results.StatusCode(413));
            }
        });
    };
}
