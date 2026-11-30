using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Metrica.IntegrationTests.Support;

/// <summary>Esito di un accesso completo: tutte le risposte incontrate, dalla prima richiesta al ritorno sul gateway.</summary>
internal sealed record LoginOutcome(IReadOnlyList<ApiResponse> Responses)
{
    /// <summary>L'ultima risposta: il redirect del gateway verso <c>next</c> quando l'accesso e' riuscito.</summary>
    public ApiResponse Last => Responses[^1];
}

/// <summary>
/// Un browser: cookie propri, redirect seguiti a mano e tutto attraverso il GATEWAY (la sola origine pubblica, come il web).
/// </summary>
/// <remarks>
/// <para><b>Accesso.</b> <see cref="RegisterAsync"/> e <see cref="SignInAsync"/> chiamano <c>/api/identity/account/*</c> con
/// l'intestazione <c>X-Metrica-Csrf: 1</c> e, se l'account risponde con successo, <c>GET /api/bff/login</c> seguendo i redirect
/// (authorize di identity, ritorno <c>signin-oidc</c> sul gateway) fino al ritorno al percorso <c>next</c>. Da quel momento
/// il cookie <c>metrica.session</c> e' nel barattolo e <see cref="UserId"/> e' l'identificativo dell'utente (letto da
/// <c>/api/bff/session</c>). Se l'account rifiuta, la risposta e' restituita cosi com'e' e non si va oltre.</para>
/// <para><b>Indirizzi.</b> Il gateway ascolta su <c>127.0.0.1:porta</c> ma l'origine pubblica (issuer, <c>Bff:PublicOrigin</c>,
/// redirect registrati) e' <c>http://localhost:porta</c>: i redirect assoluti verso l'origine pubblica o verso il gateway si
/// riportano sul gateway mantenendo percorso e query; ogni altro host e' un errore del test. I cookie stanno tutti sotto
/// <c>127.0.0.1</c>.</para>
/// <para><b>Dati.</b> Email casuale e unica (lo schema <c>identity</c> non si azzera tra gli scenari), password casuale: mai nei log.</para>
/// </remarks>
internal sealed class BrowserSession : IDisposable
{
    public const string CsrfHeader = "X-Metrica-Csrf";
    public const string SessionCookie = "metrica.session";

    private const int MaxRedirects = 10;
    private const string SignInReturnPath = "/api/bff/signin-oidc";

    private static readonly string[] PasswordFields = ["password", "currentPassword", "newPassword"];

    private readonly ServiceClient _client;
    private readonly Uri _gateway;
    private readonly string _publicOrigin;
    private readonly string? _stravaOrigin;
    private readonly PrivacyProbes? _secrets;

    /// <param name="gatewayAddress">Indirizzo reale del gateway (<c>http://127.0.0.1:porta</c>).</param>
    /// <param name="publicOrigin">Origine pubblica (<c>http://localhost:porta</c>, <c>Bff:PublicOrigin</c>).</param>
    /// <param name="secrets">
    /// Registro dei valori che non devono comparire nei log (REQ-026): la password dell'utente e OGNI password inviata in un corpo
    /// JSON (<c>password</c>, <c>currentPassword</c>, <c>newPassword</c>, comprese quelle dei tentativi falliti) vi si registrano da sole.
    /// </param>
    /// <param name="stravaOrigin">Origine del finto Strava (<c>http://127.0.0.1:porta</c>): il browser la segue nei redirect dell'accesso con Strava.</param>
    public BrowserSession(
        string gatewayAddress, string publicOrigin, string? email = null, string? password = null, string? displayName = null,
        PrivacyProbes? secrets = null, string? stravaOrigin = null)
    {
        _gateway = new Uri(gatewayAddress);
        _publicOrigin = publicOrigin.TrimEnd('/');
        _stravaOrigin = stravaOrigin?.TrimEnd('/');
        _secrets = secrets;
        _client = new ServiceClient(gatewayAddress, cookies: true);
        Email = email ?? $"utente-{Guid.NewGuid():N}@esempio.test";
        Password = password ?? $"pw-{Guid.NewGuid():N}";
        DisplayName = displayName ?? "Utente di prova";
        secrets?.AddSecret("password di un utente dello scenario", Password);
    }

    /// <summary>Email dell'account (minuscola, ASCII: la sola forma accettata da identity).</summary>
    public string Email { get; }

    public string Password { get; }

    public string DisplayName { get; }

    /// <summary>Identificativo dell'utente: noto dopo un accesso riuscito (<see cref="RegisterAsync"/>, <see cref="SignInAsync"/>).</summary>
    public Guid UserId { get; private set; }

    /// <summary>Client sottostante (cookie del browser), per le chiamate che il test vuole fare del tutto a mano.</summary>
    public ServiceClient Client => _client;

    /// <summary>Il valore del cookie, o <c>null</c> se il browser non lo ha.</summary>
    public string? Cookie(string name) => _client.Cookies.GetCookies(_gateway).Cast<Cookie>().FirstOrDefault(c => c.Name == name)?.Value;

    /// <summary>Tutti i cookie che il browser ha per il gateway (nome e valore).</summary>
    public IReadOnlyDictionary<string, string> Cookies =>
        _client.Cookies.GetCookies(_gateway).Cast<Cookie>().ToDictionary(c => c.Name, c => c.Value);

    // ---- Accesso ------------------------------------------------------------------------------------------------------------

    /// <summary>Registra l'account (<c>POST /api/identity/account/register</c>) e, se riesce, completa l'accesso del gateway. Restituisce la risposta della registrazione.</summary>
    public async Task<ApiResponse> RegisterAsync(string next = "/")
    {
        var response = await PostIdentityAsync("account/register", new { email = Email, password = Password, displayName = DisplayName });
        if ((int)response.Status is >= 200 and < 300)
        {
            await BeginLoginAsync(next);
        }

        return response;
    }

    /// <summary>Accede (<c>POST /api/identity/account/login</c>) e, se riesce, completa l'accesso del gateway. Restituisce la risposta dell'accesso.</summary>
    public async Task<ApiResponse> SignInAsync(string? password = null, string next = "/")
    {
        var response = await PostIdentityAsync("account/login", new { email = Email, password = password ?? Password });
        if ((int)response.Status is >= 200 and < 300)
        {
            await BeginLoginAsync(next);
        }

        return response;
    }

    /// <summary>Registrazione riuscita e sessione aperta (o il test fallisce con il motivo).</summary>
    public async Task<BrowserSession> RegisterAndSignInAsync()
    {
        var response = await RegisterAsync();
        Assert.True(response.Status == HttpStatusCode.Created, $"Registrazione: {(int)response.Status} {response.Body}");
        Assert.True(UserId != Guid.Empty, "Registrazione riuscita ma nessuna sessione del gateway.");
        return this;
    }

    /// <summary>
    /// <c>GET /api/bff/login?next=</c> seguendo i redirect fino al ritorno del gateway (<c>signin-oidc</c>), la cui risposta e'
    /// l'ultima. Se l'accesso riesce legge <c>/api/bff/session</c> per <see cref="UserId"/>. Il test puo' chiamarlo anche da solo
    /// (per esempio con l'account gia' autenticato su identity da un'altra sessione).
    /// </summary>
    public async Task<LoginOutcome> BeginLoginAsync(string next = "/")
    {
        var first = await SendObservedAsync(HttpMethod.Get, "/api/bff/login?next=" + Uri.EscapeDataString(next));
        var responses = new List<ApiResponse> { first };
        var current = first;
        var currentPath = "/api/bff/login";
        for (var hop = 0; hop < MaxRedirects && current.IsRedirect; hop++)
        {
            // Dopo il ritorno sul gateway la risposta e' il redirect verso `next`: li' si ferma (non esiste un web da raggiungere).
            if (currentPath.Equals(SignInReturnPath, StringComparison.Ordinal))
            {
                break;
            }

            var target = LocalTarget(current.Location!);
            current = await SendObservedAsync(HttpMethod.Get, target);
            currentPath = target.Split('?')[0];
            responses.Add(current);
        }

        var outcome = new LoginOutcome(responses);
        if (currentPath.Equals(SignInReturnPath, StringComparison.Ordinal) && current.IsRedirect)
        {
            var session = await GetAsync("/api/bff/session");
            if (session.Status == HttpStatusCode.OK)
            {
                UserId = session.Document.GetProperty("userId").GetGuid();
            }
        }

        return outcome;
    }

    /// <summary><c>POST /api/bff/logout</c> (con l'intestazione CSRF di default).</summary>
    public Task<ApiResponse> LogoutAsync(bool csrf = true) => SendAsync(HttpMethod.Post, "/api/bff/logout", null, csrf);

    /// <summary><c>GET /api/bff/session</c>: 200 con <c>userId</c> e <c>displayName</c>, oppure 401.</summary>
    public Task<ApiResponse> SessionAsync() => GetAsync("/api/bff/session");

    // ---- Chiamate /api/* con la sessione ------------------------------------------------------------------------------------

    public Task<ApiResponse> GetAsync(string pathAndQuery, params (string Name, string Value)[] headers) =>
        SendObservedAsync(HttpMethod.Get, pathAndQuery, null, headers);

    /// <summary>Richiesta con corpo JSON (se <paramref name="body"/> non e' nullo); l'intestazione CSRF c'e' se <paramref name="csrf"/> e il metodo non e' sicuro.</summary>
    public Task<ApiResponse> SendAsync(
        HttpMethod method, string pathAndQuery, object? body = null, bool csrf = true, params (string Name, string Value)[] headers)
    {
        HttpContent? content = null;
        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body);
            RegisterPasswords(json);
            content = new StringContent(json, Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        }

        return SendObservedAsync(method, pathAndQuery, content, WithCsrf(method, csrf, headers));
    }

    // ---- Accesso e collegamento con Strava ------------------------------------------------------------------------------------

    /// <summary>
    /// Accesso con Strava come lo fa il web: <c>GET /api/identity/external/strava/start?returnUrl=/api/bff/login?next=...</c>, poi
    /// tutti i redirect (finto Strava, ritorno su <c>/api/identity/external/strava/callback</c>, login del gateway, authorize di
    /// identity, <c>signin-oidc</c>). Se il flusso arriva fino a <c>signin-oidc</c> la sessione e' aperta e <see cref="UserId"/> e'
    /// noto; altrimenti l'ultima risposta e' il rifiuto (di norma il redirect a <c>/accedi?error=...</c>).
    /// </summary>
    public async Task<LoginOutcome> SignInWithStravaAsync(string next = "/")
    {
        var returnUrl = "/api/bff/login?next=" + Uri.EscapeDataString(next);
        var (outcome, reachedSignIn) = await FollowAsync("/api/identity/external/strava/start?returnUrl=" + Uri.EscapeDataString(returnUrl));
        if (reachedSignIn)
        {
            var session = await GetAsync("/api/bff/session");
            if (session.Status == HttpStatusCode.OK)
            {
                UserId = session.Document.GetProperty("userId").GetGuid();
            }
        }

        return outcome;
    }

    /// <summary>
    /// Collegamento di Strava dal profilo (<c>GET /api/identity/external/strava/link?returnUrl=...</c>, serve la sessione di identity
    /// del browser) fino al ritorno: la risposta e' il redirect a <paramref name="returnUrl"/> oppure il <c>ProblemDetails</c> del rifiuto.
    /// </summary>
    public async Task<LoginOutcome> LinkStravaAsync(string returnUrl = "/profilo") =>
        (await FollowAsync("/api/identity/external/strava/link?returnUrl=" + Uri.EscapeDataString(returnUrl))).Outcome;

    /// <summary>
    /// Segue i redirect a partire da <paramref name="pathAndQuery"/> (gateway e finto Strava) e si ferma alla prima risposta che non
    /// e' un redirect o che porta a una pagina del web (che il gateway non serve).
    /// </summary>
    private async Task<(LoginOutcome Outcome, bool ReachedSignInReturn)> FollowAsync(string pathAndQuery)
    {
        var current = await SendObservedAsync(HttpMethod.Get, pathAndQuery);
        var responses = new List<ApiResponse> { current };
        var reachedSignIn = pathAndQuery.StartsWith(SignInReturnPath, StringComparison.Ordinal);
        for (var hop = 0; hop < MaxRedirects && current.IsRedirect; hop++)
        {
            var target = LocalTarget(current.Location!);
            if (!target.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !target.StartsWith("/api/", StringComparison.Ordinal))
            {
                break;
            }

            current = await SendObservedAsync(HttpMethod.Get, target);
            responses.Add(current);
            reachedSignIn |= target.StartsWith(SignInReturnPath, StringComparison.Ordinal);
        }

        return (new LoginOutcome(responses), reachedSignIn && current.IsRedirect);
    }

    private async Task<ApiResponse> SendObservedAsync(
        HttpMethod method, string pathAndQuery, HttpContent? content = null, params (string Name, string Value)[] headers)
    {
        var response = await _client.SendAsync(method, pathAndQuery, content, headers);
        Observe(response);
        return response;
    }

    /// <summary>
    /// Registra tra i valori che non devono comparire nei log cio' che il browser vede passare: <c>code</c> e <c>state</c> dei
    /// <c>Location</c> (accessi OIDC e Strava) e il valore dei cookie <c>metrica.session</c> e <c>metrica.identity</c>.
    /// </summary>
    private void Observe(ApiResponse response)
    {
        if (_secrets is null)
        {
            return;
        }

        if (response.Location is { } location && location.IndexOf('?') is var q and >= 0)
        {
            var query = System.Web.HttpUtility.ParseQueryString(location[(q + 1)..]);
            foreach (var name in new[] { "code", "state" })
            {
                _secrets.AddSecret($"{name} visto in un redirect", query[name]);
            }
        }

        foreach (var header in response.SetCookies)
        {
            var pair = header.Split(';', 2)[0].Split('=', 2);
            if (pair.Length == 2 && pair[0] is SessionCookie or "metrica.identity")
            {
                _secrets.AddSecret($"valore del cookie {pair[0]}", pair[1]);
            }
        }
    }

    private void RegisterPasswords(string json)
    {
        if (_secrets is null)
        {
            return;
        }

        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var name in PasswordFields)
        {
            if (document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                _secrets.AddSecret("password inviata dal test", value.GetString());
            }
        }
    }

    /// <summary><c>POST /api/identity/&lt;path&gt;</c> con corpo JSON e intestazione CSRF (<paramref name="csrf"/> falso la omette).</summary>
    public Task<ApiResponse> PostIdentityAsync(string path, object body, bool csrf = true) =>
        SendAsync(HttpMethod.Post, "/api/identity/" + path.TrimStart('/'), body, csrf);

    /// <summary>Upload multipart come il web (campo <c>file</c>); CSRF di default, <paramref name="csrf"/> falso lo omette.</summary>
    public Task<ApiResponse> UploadAsync(
        string path, string fileName, byte[] content, bool expectContinue = false, bool csrf = true, params (string Name, string Value)[] headers) =>
        _client.UploadAsync(path, fileName, content, expectContinue, WithCsrf(HttpMethod.Post, csrf, headers));

    /// <summary>Come <see cref="UploadAsync"/> ma restituisce anche l'eccezione di rete (rifiuti oltre il limite).</summary>
    public Task<(ApiResponse? Response, HttpRequestException? Failure)> TryUploadAsync(
        string path, string fileName, byte[] content, bool expectContinue = false, bool csrf = true, params (string Name, string Value)[] headers) =>
        _client.TryUploadAsync(path, fileName, content, expectContinue, WithCsrf(HttpMethod.Post, csrf, headers));

    public void Dispose() => _client.Dispose();

    private static (string Name, string Value)[] WithCsrf(HttpMethod method, bool csrf, (string Name, string Value)[] headers) =>
        csrf && method != HttpMethod.Get && method != HttpMethod.Head && method != HttpMethod.Options
            ? [.. headers, (CsrfHeader, "1")]
            : headers;

    /// <summary>Percorso e query di un redirect: l'origine pubblica e il gateway sono lo stesso sito, ogni altro host no.</summary>
    private string LocalTarget(string location)
    {
        if (!Uri.TryCreate(location, UriKind.RelativeOrAbsolute, out var uri))
        {
            throw new InvalidOperationException("Redirect non valido durante l'accesso.");
        }

        if (!uri.IsAbsoluteUri)
        {
            return location;
        }

        var origin = uri.GetLeftPart(UriPartial.Authority);
        if (_stravaOrigin is not null && origin.Equals(_stravaOrigin, StringComparison.OrdinalIgnoreCase))
        {
            return uri.AbsoluteUri;   // il finto Strava non sta dietro il gateway: il browser lo raggiunge direttamente
        }

        if (!origin.Equals(_publicOrigin, StringComparison.OrdinalIgnoreCase)
            && !origin.Equals(_gateway.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Redirect verso un'origine inattesa ({origin}) durante l'accesso.");
        }

        return uri.PathAndQuery;
    }
}
