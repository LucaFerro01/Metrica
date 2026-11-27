using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// Un "browser" con un barattolo di cookie completo (per nome), senza redirect automatici: i test seguono a mano ogni salto
/// (identity, finto Strava, identity). Conserva ogni risposta ricevuta per i controlli sulla privacy.
/// </summary>
internal sealed class StravaBrowser(HttpClient http)
{
    private readonly Dictionary<string, string> _cookies = new(StringComparer.Ordinal);
    private readonly List<Reply> _history = [];

    /// <summary>Ogni risposta ricevuta da questo browser, in ordine.</summary>
    public IReadOnlyList<Reply> History => _history;

    /// <summary>Ogni intestazione <c>Set-Cookie</c> ricevuta, in ordine.</summary>
    public IEnumerable<string> AllSetCookies => _history.SelectMany(r => r.SetCookies);

    public string? CookieValue(string name) => _cookies.GetValueOrDefault(name);

    public bool HasIdentitySession => _cookies.ContainsKey(AccountClient.CookieName);

    /// <summary>Importa il cookie di sessione di un <see cref="AccountClient"/> (forma <c>nome=valore</c>).</summary>
    public void ImportSession(AccountClient client)
    {
        var cookie = client.Cookie ?? throw new InvalidOperationException("il client non ha una sessione");
        var parts = cookie.Split('=', 2);
        _cookies[parts[0]] = parts[1];
    }

    public void DropCookie(string name) => _cookies.Remove(name);

    /// <summary>Prende la sessione di identity di un altro browser (lo stesso browser, utente cambiato).</summary>
    public void CopySessionFrom(StravaBrowser other) =>
        _cookies[AccountClient.CookieName] = other.CookieValue(AccountClient.CookieName) ?? throw new InvalidOperationException("nessuna sessione");

    public Task<Reply> GetAsync(string path, params (string Name, string Value)[] headers) =>
        SendAsync(HttpMethod.Get, path, null, headers);

    public Task<Reply> DeleteAsync(string path, params (string Name, string Value)[] headers) =>
        SendAsync(HttpMethod.Delete, path, null, headers);

    public Task<Reply> PostAsync(string path, object? body = null, params (string Name, string Value)[] headers) =>
        SendAsync(HttpMethod.Post, path, body, headers);

    public async Task<Reply> SendAsync(HttpMethod method, string path, object? body, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, JsonSerializerOptions.Web), Encoding.UTF8, "application/json");
        }

        if (_cookies.Count > 0)
        {
            request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", _cookies.Select(c => $"{c.Key}={c.Value}")));
        }

        foreach (var (name, value) in headers)
        {
            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.Host = value;
            }
            else
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }
        }

        using var response = await http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        var all = response.Headers.Concat(response.Content.Headers)
            .SelectMany(h => h.Value.Select(v => new KeyValuePair<string, string>(h.Key, v)))
            .ToList();
        var reply = new Reply(response.StatusCode, text, all);
        lock (_history)
        {
            _history.Add(reply);
        }

        foreach (var header in reply.SetCookies)
        {
            var cookie = SetCookie.Parse(header);
            var expired = cookie.Value.Length == 0
                || cookie.Get("max-age") == "0"
                || (cookie.Get("expires") is { } expires && DateTimeOffset.TryParse(expires, out var when) && when < DateTimeOffset.UtcNow);
            if (expired)
            {
                _cookies.Remove(cookie.Name);
            }
            else
            {
                _cookies[cookie.Name] = cookie.Value;
            }
        }

        return reply;
    }
}

/// <summary>I tre salti di un accesso con Strava: <c>start</c> (o <c>link</c>), il finto Strava e il ritorno su <c>callback</c>.</summary>
internal sealed record StravaFlow(Reply Start, Reply? Authorize, Reply? Callback)
{
    /// <summary>L'URL con cui il finto Strava ha rimandato l'utente a identity (con <c>code</c> e <c>state</c>).</summary>
    public string? CallbackUrl => Authorize?.Header("Location");
}

/// <summary>
/// Finto Strava + host di identity configurato per usarlo. Ogni sistema ha il proprio finto Strava e il proprio host
/// (limitatori, log e contatori propri); atleti e utenti di ogni test sono unici.
/// </summary>
internal sealed class StravaSystem : IAsyncDisposable
{
    public const string ClientId = "client-id-di-prova";

    public const string ClientSecret = "strava-client-secret-di-prova-0123456789";

    private readonly HttpClient _fakeStravaHttp;

    private StravaSystem(AccountsHarness accounts, TestStravaServer strava)
    {
        Accounts = accounts;
        Strava = strava;
        _fakeStravaHttp = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
    }

    public AccountsHarness Accounts { get; }

    public TestStravaServer Strava { get; }

    public string AdminConnectionString => Accounts.AdminConnectionString;

    public LogCapture Logs => Accounts.Logs;

    /// <summary>Percorso pubblico di identity (la parte path di <c>Auth:Issuer</c>): ci si arriva dal web attraverso il gateway.</summary>
    public static string IssuerPath { get; } = new Uri(OidcTestValues.Issuer).AbsolutePath.TrimEnd('/');

    /// <summary>Il <c>redirect_uri</c> atteso: <c>Auth:Issuer</c> + <c>/external/strava/callback</c> (DEC-017).</summary>
    public static string ExpectedRedirectUri => OidcTestValues.Issuer + "/external/strava/callback";

    public static async Task<StravaSystem> StartAsync(
        TimescaleFixture db,
        NatsFixture nats,
        bool configured = true,
        IReadOnlyDictionary<string, string?>? settings = null,
        TimeProvider? time = null,
        StravaAthleteScript? athlete = null)
    {
        var strava = await TestStravaServer.StartAsync(athlete);
        var merged = new Dictionary<string, string?>();
        if (configured)
        {
            merged["Strava:ClientId"] = ClientId;
            merged["Strava:ClientSecret"] = ClientSecret;
            merged["Strava:AuthorizationEndpoint"] = strava.AuthorizeEndpoint;
            merged["Strava:TokenEndpoint"] = strava.TokenEndpoint;
        }

        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            merged[key] = value;
        }

        try
        {
            return new StravaSystem(AccountsHarness.Start(db, nats, merged, time), strava);
        }
        catch
        {
            await strava.DisposeAsync();
            throw;
        }
    }

    /// <summary>Un browser nuovo (nessun cookie) collegato all'host di identity.</summary>
    public StravaBrowser NewBrowser() =>
        new(Accounts.Host.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false }));

    /// <summary>Un account con email e password (sessione nel browser dato).</summary>
    public async Task<(TestAccount Account, StravaBrowser Browser)> RegisterWithBrowserAsync()
    {
        var browser = NewBrowser();
        var client = Accounts.Client.NewSession();
        var account = await Accounts.RegisterAsync(client);
        browser.ImportSession(client);
        return (account, browser);
    }

    /// <summary>
    /// Percorre il flusso intero: <paramref name="startPath"/> su identity, il finto Strava (che rimanda subito a identity) e il
    /// ritorno su <c>/external/strava/callback</c>. Si ferma al primo salto che non e' un reindirizzamento.
    /// </summary>
    public async Task<StravaFlow> RunAsync(StravaBrowser browser, string startPath, (string Name, string Value)[]? headers = null)
    {
        var (flow, callbackPath) = await PrepareAsync(browser, startPath, headers);
        return callbackPath is null ? flow : flow with { Callback = await browser.GetAsync(callbackPath, headers ?? []) };
    }

    /// <summary>
    /// Come <see cref="RunAsync"/> ma senza l'ultimo salto: restituisce il percorso locale del ritorno (con <c>code</c> e
    /// <c>state</c>) da richiamare quando si vuole (per sovrapporre due ritorni).
    /// </summary>
    public async Task<(StravaFlow Flow, string? CallbackPath)> PrepareAsync(
        StravaBrowser browser, string startPath, (string Name, string Value)[]? headers = null)
    {
        var start = await browser.GetAsync(startPath, headers ?? []);
        if (start.Code != 302 || start.Header("Location") is not { } authorizeUrl
            || !authorizeUrl.StartsWith(Strava.BaseAddress, StringComparison.Ordinal))
        {
            return (new StravaFlow(start, null, null), null);
        }

        using var authorizeResponse = await _fakeStravaHttp.GetAsync(authorizeUrl);
        var authorize = new Reply(
            authorizeResponse.StatusCode,
            await authorizeResponse.Content.ReadAsStringAsync(),
            [.. authorizeResponse.Headers.SelectMany(h => h.Value.Select(v => new KeyValuePair<string, string>(h.Key, v)))]);
        return authorize.Code == 302 && authorize.Header("Location") is { } callbackUrl
            ? (new StravaFlow(start, authorize, null), ToLocal(callbackUrl))
            : (new StravaFlow(start, authorize, null), null);
    }

    /// <summary>
    /// Riporta un URL pubblico di identity (<c>Auth:Issuer</c> + percorso) al percorso locale che vede il server: e' quello che
    /// farebbe il gateway togliendo il prefisso <c>/api/identity</c>.
    /// </summary>
    public static string ToLocal(string publicUrl)
    {
        var uri = new Uri(publicUrl);
        Assert.StartsWith(IssuerPath + "/", uri.AbsolutePath, StringComparison.Ordinal);
        return uri.AbsolutePath[IssuerPath.Length..] + uri.Query;
    }

    /// <summary>Un accesso riuscito con l'atleta dato (o quello impostato nel finto Strava).</summary>
    public async Task<(Guid UserId, StravaBrowser Browser, StravaFlow Flow)> SignInAsync(
        StravaAthleteScript? athlete = null, string returnUrl = "/home")
    {
        if (athlete is not null)
        {
            Strava.NextAthlete = athlete;
        }

        var browser = NewBrowser();
        var flow = await RunAsync(browser, "/external/strava/start?returnUrl=" + Uri.EscapeDataString(returnUrl));
        Assert.Equal(302, flow.Callback?.Code);
        Assert.Equal(returnUrl, flow.Callback!.Header("Location"));
        var me = await browser.GetAsync("/account/me");
        Assert.Equal(200, me.Code);
        return (me.Json().GetProperty("id").GetGuid(), browser, flow);
    }

    public async ValueTask DisposeAsync()
    {
        _fakeStravaHttp.Dispose();
        await Accounts.DisposeAsync();
        await Strava.DisposeAsync();
    }
}

/// <summary>Una riga di <c>identity.strava_connections</c> letta con il ruolo amministratore.</summary>
internal sealed record ConnectionRow(
    Guid UserId,
    long AthleteId,
    byte[] AccessTokenEnc,
    byte[] RefreshTokenEnc,
    string KeyId,
    DateTimeOffset ExpiresAt,
    string Scope,
    DateTimeOffset LinkedAt);

internal static class StravaDb
{
    /// <summary>L'utente collegato all'atleta (tabella <c>user_logins</c>, provider <c>Strava</c>), oppure <c>null</c>.</summary>
    public static async Task<Guid?> UserOfAthleteAsync(string adminConnectionString, long athleteId) =>
        await AccountsDb.ScalarAsync(
            adminConnectionString,
            "SELECT user_id FROM identity.user_logins WHERE login_provider = 'Strava' AND provider_key = @v",
            athleteId.ToString(System.Globalization.CultureInfo.InvariantCulture)) is Guid id ? id : null;

    public static async Task<long> CountLoginsOfAthleteAsync(string adminConnectionString, long athleteId) =>
        (long)(await AccountsDb.ScalarAsync(
            adminConnectionString,
            "SELECT count(*) FROM identity.user_logins WHERE login_provider = 'Strava' AND provider_key = @v",
            athleteId.ToString(System.Globalization.CultureInfo.InvariantCulture)))!;

    public static async Task<long> CountLoginsOfUserAsync(string adminConnectionString, Guid userId) =>
        (long)(await AccountsDb.ScalarAsync(
            adminConnectionString, "SELECT count(*) FROM identity.user_logins WHERE user_id = @v", userId))!;

    public static async Task<long> CountConnectionsOfAthleteAsync(string adminConnectionString, long athleteId) =>
        (long)(await AccountsDb.ScalarAsync(
            adminConnectionString, "SELECT count(*) FROM identity.strava_connections WHERE athlete_id = @v", athleteId))!;

    public static async Task<ConnectionRow?> ConnectionOfUserAsync(string adminConnectionString, Guid userId)
    {
        await using var connection = new NpgsqlConnection(adminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT user_id, athlete_id, access_token_enc, refresh_token_enc, key_id, expires_at, scope, linked_at "
            + "FROM identity.strava_connections WHERE user_id = @v",
            connection);
        command.Parameters.AddWithValue("v", userId);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new ConnectionRow(
                reader.GetGuid(0),
                reader.GetInt64(1),
                (byte[])reader[2],
                (byte[])reader[3],
                reader.GetString(4),
                reader.GetFieldValue<DateTimeOffset>(5),
                reader.GetString(6),
                reader.GetFieldValue<DateTimeOffset>(7))
            : null;
    }

    /// <summary>
    /// Quante righe delle tabelle del servizio contengono <paramref name="needle"/> in chiaro (come testo UTF-8 della riga
    /// intera: i campi <c>bytea</c> compaiono in esadecimale, quindi si cerca anche la forma esadecimale).
    /// </summary>
    public static async Task<long> RowsContainingAsync(string adminConnectionString, string needle)
    {
        var hex = Convert.ToHexString(Encoding.UTF8.GetBytes(needle)).ToLowerInvariant();
        long total = 0;
        foreach (var table in new[] { "users", "user_logins", "user_tokens", "user_claims", "strava_connections", "outbox" })
        {
            await using var connection = new NpgsqlConnection(adminConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"SELECT count(*) FROM identity.{table} t WHERE t::text LIKE '%' || @v || '%' OR t::text LIKE '%' || @h || '%'",
                connection);
            command.Parameters.AddWithValue("v", needle);
            command.Parameters.AddWithValue("h", hex);
            total += (long)(await command.ExecuteScalarAsync())!;
        }

        return total;
    }

    /// <summary>Contenuto di un evento dell'outbox del tipo dato per l'utente: <c>data</c> del payload.</summary>
    public static async Task<IReadOnlyList<JsonElement>> EventsAsync(string adminConnectionString, Guid userId, string type)
    {
        var rows = await AccountsDb.OutboxOfUserAsync(adminConnectionString, userId);
        return [.. rows.Where(r => r.Type == type).Select(r => JsonDocument.Parse(r.Payload).RootElement.Clone())];
    }
}
