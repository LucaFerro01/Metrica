using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Metrica.IntegrationTests.Support;

/// <summary>Token ottenuti da uno scambio del codice o da un rinnovo.</summary>
internal sealed record OidcTokens(string AccessToken, string RefreshToken);

/// <summary>
/// Il client OIDC del gateway fatto a mano dal test (stesso <c>client_id</c>, segreto e <c>redirect_uri</c> registrati da identity),
/// per ottenere un refresh token vero e poterlo riusare: il gateway tiene i suoi sul server e non li mostra mai. Tutto passa dal
/// gateway (<c>/api/identity/connect/authorize</c>, con la sessione di identity di un <see cref="BrowserSession"/>); lo scambio e il rinnovo
/// del token vanno invece all'indirizzo INTERNO di identity: il gateway blocca <c>/connect/token</c> (strava-sync T04, DEC-016), come il
/// back-channel del gateway che non passa dal gateway.
/// </summary>
internal sealed class ManualOidc(EndToEndSystem system, BrowserSession browser)
{
    private const string ClientId = "metrica-gateway";
    private const string Scope = "openid profile offline_access activities ingestion analytics";

    /// <summary>Segreto del client del gateway: il valore <c>dev_only_*</c> del file reale di identity.</summary>
    private static readonly string ClientSecret =
        ServiceConfiguration.Load("identity", "Metrica.Identity")["Identity:Gateway:ClientSecret"];

    private string RedirectUri => system.PublicOrigin + "/api/bff/signin-oidc";

    /// <summary>Autorizzazione con PKCE (con il cookie di identity del browser) e scambio del codice.</summary>
    public async Task<OidcTokens> AuthorizeAsync()
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var parameters = new (string Name, string Value)[]
        {
            ("client_id", ClientId), ("redirect_uri", RedirectUri), ("response_type", "code"), ("response_mode", "query"),
            ("scope", Scope), ("state", Guid.NewGuid().ToString("N")), ("nonce", Guid.NewGuid().ToString("N")),
            ("code_challenge", challenge), ("code_challenge_method", "S256"),
        };
        var query = "?" + string.Join('&', parameters.Select(p => $"{p.Name}={Uri.EscapeDataString(p.Value)}"));

        var authorize = await browser.GetAsync("/api/identity/connect/authorize" + query);
        Assert.True(authorize.IsRedirect, $"authorize: atteso un redirect, ricevuto {(int)authorize.Status} {authorize.Body}");
        var location = authorize.Location!;
        var code = System.Web.HttpUtility.ParseQueryString(location[(location.IndexOf('?') + 1)..])["code"];
        Assert.False(string.IsNullOrEmpty(code), "authorize: nessun codice nel redirect");
        system.Secrets.AddSecret("codice di autorizzazione di identity", code);
        system.Secrets.AddSecret("code verifier PKCE", verifier);
        foreach (var (name, value) in parameters.Where(p => p.Name is "state" or "nonce"))
        {
            system.Secrets.AddSecret($"{name} del client OIDC fatto a mano", value);
        }

        var exchange = await TokenAsync(
            ("grant_type", "authorization_code"), ("code", code), ("redirect_uri", RedirectUri), ("code_verifier", verifier));
        Assert.True(exchange.Status == HttpStatusCode.OK, $"token (codice): {(int)exchange.Status} {exchange.Body}");
        return Register(Read(exchange));
    }

    /// <summary>Rinnovo con il refresh token (la risposta cosi' com'e': 200 con i nuovi token oppure 400 <c>invalid_grant</c>).</summary>
    public Task<ApiResponse> RefreshAsync(string refreshToken)
    {
        system.Secrets.AddSecret("refresh token di identity", refreshToken);
        return TokenAsync(("grant_type", "refresh_token"), ("refresh_token", refreshToken));
    }

    /// <summary>Come <see cref="Read"/> ma registra i token tra i valori sensibili (il test li usa per rinnovare e riusare).</summary>
    public OidcTokens ReadRegistered(ApiResponse tokenResponse) => Register(Read(tokenResponse));

    private OidcTokens Register(OidcTokens tokens)
    {
        system.Secrets.AddSecret("access token di identity", tokens.AccessToken);
        system.Secrets.AddSecret("refresh token di identity", tokens.RefreshToken);
        return tokens;
    }

    public static OidcTokens Read(ApiResponse tokenResponse) =>
        new(tokenResponse.Document.GetProperty("access_token").GetString()!, tokenResponse.Document.GetProperty("refresh_token").GetString()!);

    private async Task<ApiResponse> TokenAsync(params (string Name, string Value)[] fields)
    {
        // Indirizzo interno di identity, senza cookie ne' intestazione CSRF (non passa dal gateway).
        using var internalClient = new ServiceClient(system.Identity.Address);
        return await internalClient.SendAsync(
            HttpMethod.Post,
            "/connect/token",
            new FormUrlEncodedContent(fields.Concat([("client_id", ClientId), ("client_secret", ClientSecret)])
                .Select(f => KeyValuePair.Create(f.Item1, f.Item2))),
            ("X-Forwarded-Proto", "https")); // come il canale interno del gateway (DEC-022): identity esige il trasporto sicuro
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
