using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Metrica.Messaging;
using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// Dati di prova UNICI per ogni chiamata: il database della fixture e' condiviso e lo schema <c>identity</c> non si
/// azzera, quindi nessun test conta righe globali ne' riusa email o identificativi di altri test.
/// </summary>
internal static class Unique
{
    public static string Email() => $"u{Guid.NewGuid():N}@example.test";

    /// <summary>Password valida (16+ caratteri), diversa a ogni chiamata.</summary>
    public static string Password() => "Pw-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(10)).ToLowerInvariant();

    public static string DisplayName() => "Utente " + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
}

/// <summary>Cattura tutti i log dell'host (messaggio formattato, scopi ed eccezione intera) per i controlli sulla privacy.</summary>
internal sealed class LogCapture : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

    public ConcurrentQueue<(string Category, LogLevel Level, string Text)> Entries { get; } = new();

    public IEnumerable<string> AllText => Entries.Select(e => e.Text);

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(this, categoryName);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(LogCapture owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => owner._scopes.Push(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = formatter(state, exception);
            if (state is IEnumerable<KeyValuePair<string, object?>> values)
            {
                text += " " + string.Join(' ', values.Select(v => $"{v.Key}={v.Value}"));
            }

            var scopes = new List<string>();
            owner._scopes.ForEachScope(
                (scope, list) => list.Add(scope is IEnumerable<KeyValuePair<string, object?>> pairs
                    ? string.Join(' ', pairs.Select(p => $"{p.Key}={p.Value}"))
                    : scope?.ToString() ?? string.Empty),
                scopes);

            owner.Entries.Enqueue((category, logLevel, string.Join(' ', [text, .. scopes]) + (exception is null ? string.Empty : " " + exception)));
        }
    }
}

/// <summary>Registra le revoche richieste dal cambio password (il vero <see cref="ITokenRevocation"/> arriva con T06).</summary>
internal sealed class RecordingTokenRevocation : ITokenRevocation
{
    private readonly ConcurrentQueue<Guid> _calls = new();

    public IReadOnlyList<Guid> Calls => [.. _calls];

    public Task RevokeAllAsync(Guid userId, CancellationToken ct)
    {
        _calls.Enqueue(userId);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Hasher predefinito di Identity con contatori: prova senza misure di tempo che l'hash e la verifica avvengono (o no)
/// nei punti previsti (hash fittizio per l'email sconosciuta, nessun hash oltre i 128 caratteri).
/// </summary>
internal sealed class CountingPasswordHasher : IPasswordHasher<AppUser>
{
    private readonly PasswordHasher<AppUser> _inner = new();
    private int _hashes;
    private int _verifies;

    public int Hashes => Volatile.Read(ref _hashes);

    public int Verifies => Volatile.Read(ref _verifies);

    public string HashPassword(AppUser user, string password)
    {
        Interlocked.Increment(ref _hashes);
        return _inner.HashPassword(user, password);
    }

    public PasswordVerificationResult VerifyHashedPassword(AppUser user, string hashedPassword, string providedPassword)
    {
        Interlocked.Increment(ref _verifies);
        return _inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
    }
}

/// <summary>Outbox che rifiuta ogni evento: prova che registrazione e evento sono nella stessa transazione.</summary>
internal sealed class ThrowingOutbox : IOutbox
{
    public void Add<T>(string subject, Metrica.Contracts.EventEnvelope<T> envelope) =>
        throw new InvalidOperationException("outbox di prova non disponibile");
}

/// <summary>
/// Imposta l'indirizzo del chiamante visto dal server (come farebbe il socket) PRIMA di <c>UseForwardedHeaders</c>:
/// di norma il gateway (127.0.0.1, proxy fidato); con l'intestazione <see cref="Header"/> un mittente qualsiasi.
/// </summary>
internal sealed class TestRemoteAddressStartupFilter : IStartupFilter
{
    public const string Header = "X-Test-Remote-Ip";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((context, following) =>
        {
            context.Connection.RemoteIpAddress =
                IPAddress.TryParse(context.Request.Headers[Header].ToString(), out var address) ? address : IPAddress.Loopback;
            return following(context);
        });
        next(app);
    };
}

/// <summary>Endpoint di prova che apre la sessione di un utente senza password (la sola via per gli account nati da Strava).</summary>
internal sealed class TestSignInStartupFilter : IStartupFilter
{
    public const string PathPrefix = "/__test/signin/";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        next(app);
        app.UseRouting();
        app.UseEndpoints(endpoints => endpoints.MapPost(
            PathPrefix + "{id:guid}",
            async (Guid id, UserManager<AppUser> users, SignInManager<AppUser> signIn) =>
            {
                var user = await users.FindByIdAsync(id.ToString("D")) ?? throw new InvalidOperationException("utente di prova assente");
                await signIn.SignInAsync(user, isPersistent: true);
                return Results.NoContent();
            }));
    };
}

/// <summary>Risposta HTTP registrata per intero (stato, corpo e intestazioni) per i confronti di uguaglianza.</summary>
internal sealed record Reply(HttpStatusCode Status, string Body, IReadOnlyList<KeyValuePair<string, string>> Headers)
{
    public int Code => (int)Status;

    public string? Header(string name) =>
        Headers.Where(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(h => h.Value).FirstOrDefault();

    public IReadOnlyList<string> SetCookies =>
        [.. Headers.Where(h => h.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase)).Select(h => h.Value)];

    public JsonElement Json() => JsonDocument.Parse(Body).RootElement;

    /// <summary>Il <c>type</c> del ProblemDetails (<c>urn:metrica:problem:...</c>), oppure <c>null</c>.</summary>
    public string? ProblemType => Body.Length > 0 && Json().ValueKind == JsonValueKind.Object && Json().TryGetProperty("type", out var type)
        ? type.GetString()
        : null;

    /// <summary>Le intestazioni senza quelle che cambiano per forza a ogni richiesta, ordinate, per i confronti.</summary>
    public string Fingerprint() =>
        $"{Code}\n" + string.Join('\n', Headers
            .Where(h => !h.Key.Equals("Date", StringComparison.OrdinalIgnoreCase))
            .Select(h => $"{h.Key.ToLowerInvariant()}: {h.Value}")
            .Order(StringComparer.Ordinal)) + "\n" + Body;
}

/// <summary>Un attributo per ciascuna parte di una intestazione <c>Set-Cookie</c>.</summary>
internal sealed class SetCookie
{
    private SetCookie(string name, string value, Dictionary<string, string?> attributes)
    {
        Name = name;
        Value = value;
        Attributes = attributes;
    }

    public string Name { get; }

    public string Value { get; }

    public Dictionary<string, string?> Attributes { get; }

    public bool Has(string attribute) => Attributes.ContainsKey(attribute);

    public string? Get(string attribute) => Attributes.GetValueOrDefault(attribute);

    public static SetCookie Parse(string header)
    {
        var parts = header.Split(';', StringSplitOptions.TrimEntries);
        var pair = parts[0].Split('=', 2);
        var attributes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in parts.Skip(1))
        {
            var kv = part.Split('=', 2);
            attributes[kv[0]] = kv.Length == 2 ? kv[1] : null;
        }

        return new SetCookie(pair[0], pair.Length == 2 ? pair[1] : string.Empty, attributes);
    }
}

/// <summary>
/// Client con un barattolo di cookie MANUALE (un solo cookie, <c>metrica.identity</c>): le sessioni diverse di uno
/// stesso utente sono client diversi sullo stesso server e i cookie <c>Secure</c> non spariscono su HTTP.
/// </summary>
internal sealed class AccountClient(HttpClient http)
{
    public const string CookieName = "metrica.identity";

    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    /// <summary>Il cookie corrente nella forma <c>nome=valore</c> (o <c>null</c>).</summary>
    public string? Cookie { get; set; }

    /// <summary>Un'altra sessione (nessun cookie) sullo stesso server.</summary>
    public AccountClient NewSession() => new(http);

    public Task<Reply> GetAsync(string path, params (string Name, string Value)[] headers) =>
        SendAsync(HttpMethod.Get, path, content: null, headers);

    public Task<Reply> PostAsync(string path, object? body = null, params (string Name, string Value)[] headers) =>
        SendAsync(HttpMethod.Post, path, JsonContent(body), headers);

    public Task<Reply> PutAsync(string path, object? body, params (string Name, string Value)[] headers) =>
        SendAsync(HttpMethod.Put, path, JsonContent(body), headers);

    /// <summary>Corpo arbitrario con un tipo di contenuto a scelta (richieste malformate).</summary>
    public Task<Reply> RawAsync(HttpMethod method, string path, string? body, string? contentType, params (string Name, string Value)[] headers)
    {
        HttpContent? content = null;
        if (body is not null)
        {
            content = new StringContent(body, Encoding.UTF8);
            content.Headers.Remove("Content-Type");
            if (contentType is not null)
            {
                content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            }
        }

        return SendAsync(method, path, content, headers);
    }

    public async Task<Reply> SendAsync(HttpMethod method, string path, HttpContent? content, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (Cookie is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", Cookie);
        }

        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        using var response = await http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        var all = response.Headers.Concat(response.Content.Headers)
            .SelectMany(h => h.Value.Select(v => new KeyValuePair<string, string>(h.Key, v)))
            .ToList();
        var reply = new Reply(response.StatusCode, body, all);

        foreach (var header in reply.SetCookies)
        {
            var cookie = SetCookie.Parse(header);
            if (cookie.Name == CookieName)
            {
                Cookie = cookie.Value.Length == 0 ? null : $"{CookieName}={cookie.Value}";
            }
        }

        return reply;
    }

    private static StringContent? JsonContent(object? body) =>
        body is null ? null : new StringContent(JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json");
}

/// <summary>Righe di <c>identity.users</c> lette con il ruolo amministratore (verifiche indipendenti dal servizio).</summary>
internal sealed record UserRow(
    Guid Id,
    string UserName,
    string? Email,
    string? NormalizedEmail,
    string DisplayName,
    string? PasswordHash,
    string SecurityStamp,
    DateTimeOffset? LockoutEnd,
    bool LockoutEnabled,
    int AccessFailedCount,
    DateTimeOffset CreatedAt);

internal static class AccountsDb
{
    private const string UserColumns =
        "id, user_name, email, normalized_email, display_name, password_hash, security_stamp, lockout_end, lockout_enabled, access_failed_count, created_at";

    public static async Task<UserRow?> FindUserByEmailAsync(string adminConnectionString, string email) =>
        (await QueryUsersAsync(adminConnectionString, "normalized_email = @v", email.Trim().ToUpperInvariant())).SingleOrDefault();

    public static async Task<UserRow?> FindUserByIdAsync(string adminConnectionString, Guid id) =>
        (await QueryUsersAsync(adminConnectionString, "id = @v", id)).SingleOrDefault();

    public static async Task<long> CountUsersByEmailAsync(string adminConnectionString, string email) =>
        (long)(await ScalarAsync(adminConnectionString, "SELECT count(*) FROM identity.users WHERE normalized_email = @v", email.Trim().ToUpperInvariant()))!;

    public static async Task ExecuteAsync(string adminConnectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(adminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    public static async Task<object?> ScalarAsync(string adminConnectionString, string sql, object? value = null)
    {
        await using var connection = new NpgsqlConnection(adminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        if (value is not null)
        {
            command.Parameters.AddWithValue("v", value);
        }

        var result = await command.ExecuteScalarAsync();
        return result is DBNull ? null : result;
    }

    /// <summary>Corpi (JSON) degli eventi dell'outbox il cui <c>userId</c> e' quello dato.</summary>
    public static async Task<IReadOnlyList<(string Subject, string Type, string Payload)>> OutboxOfUserAsync(string adminConnectionString, Guid userId)
    {
        await using var connection = new NpgsqlConnection(adminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT subject, type, convert_from(payload, 'UTF8') FROM identity.outbox WHERE convert_from(payload, 'UTF8')::jsonb ->> 'userId' = @id ORDER BY created_at",
            connection);
        command.Parameters.AddWithValue("id", userId.ToString("D"));
        var rows = new List<(string, string, string)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }

        return rows;
    }

    private static async Task<IReadOnlyList<UserRow>> QueryUsersAsync(string adminConnectionString, string where, object value)
    {
        await using var connection = new NpgsqlConnection(adminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"SELECT {UserColumns} FROM identity.users WHERE {where}", connection);
        command.Parameters.AddWithValue("v", value);
        var rows = new List<UserRow>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new UserRow(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
                reader.GetBoolean(8),
                reader.GetInt32(9),
                reader.GetFieldValue<DateTimeOffset>(10)));
        }

        return rows;
    }
}

/// <summary>
/// L'host reale con tutto il necessario ai test degli account: client con cookie manuale, log catturati, revoca e hasher
/// osservabili, indirizzo del chiamante controllabile. Ogni host e' isolato (limitatori e contatori propri).
/// </summary>
internal sealed class AccountsHarness : IAsyncDisposable
{
    private AccountsHarness(
        IdentityHost host,
        AccountClient client,
        LogCapture logs,
        RecordingTokenRevocation revocations,
        CountingPasswordHasher hasher,
        string adminConnectionString)
    {
        Host = host;
        Client = client;
        Logs = logs;
        Revocations = revocations;
        Hasher = hasher;
        AdminConnectionString = adminConnectionString;
    }

    public IdentityHost Host { get; }

    public AccountClient Client { get; }

    public LogCapture Logs { get; }

    public RecordingTokenRevocation Revocations { get; }

    public CountingPasswordHasher Hasher { get; }

    public string AdminConnectionString { get; }

    /// <summary>
    /// Avvia l'host. Il limite delle richieste e' alto per i test che non lo riguardano (si abbassa/ripristina al
    /// valore di produzione con <paramref name="settings"/>); <paramref name="time"/> sostituisce l'orologio dell'applicazione.
    /// </summary>
    public static AccountsHarness Start(
        TimescaleFixture db,
        NatsFixture nats,
        IReadOnlyDictionary<string, string?>? settings = null,
        TimeProvider? time = null,
        Metrica.Messaging.IOutbox? outbox = null,
        bool realTokenRevocation = false)
    {
        var logs = new LogCapture();
        var revocations = new RecordingTokenRevocation();
        var hasher = new CountingPasswordHasher();
        var merged = new Dictionary<string, string?> { ["Identity:RateLimit:PermitPerMinute"] = "1000" };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            merged[key] = value;
        }

        var host = IdentityHost.Development(
            db,
            nats,
            merged,
            logProvider: logs,
            configureServices: services =>
            {
                // La revoca vera (OpenIddict) resta registrata solo se il test la vuole (T06).
                if (!realTokenRevocation)
                {
                    services.AddSingleton<ITokenRevocation>(revocations);
                }

                services.AddSingleton<IPasswordHasher<AppUser>>(hasher);
                services.AddTransient<IStartupFilter, TestRemoteAddressStartupFilter>();
                services.AddTransient<IStartupFilter, TestSignInStartupFilter>();
                if (time is not null)
                {
                    services.AddSingleton(time);
                }

                if (outbox is not null)
                {
                    services.AddScoped(_ => outbox);
                }
            });
        _ = host.Services;
        var http = host.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
        return new AccountsHarness(host, new AccountClient(http), logs, revocations, hasher, db.AdminConnectionString);
    }

    /// <summary>Registra un account con email e password unici e restituisce i dati e il cookie nel client dato.</summary>
    public async Task<TestAccount> RegisterAsync(AccountClient? client = null, string? email = null, string? password = null, string? displayName = null)
    {
        client ??= Client;
        email ??= Unique.Email();
        password ??= Unique.Password();
        displayName ??= Unique.DisplayName();
        var reply = await client.PostAsync("/account/register", new { email, password, displayName });
        Assert.Equal(201, reply.Code);
        return new TestAccount(reply.Json().GetProperty("id").GetGuid(), email, password, displayName);
    }

    /// <summary>Crea direttamente un utente senza email ne' password (come un account nato da Strava) e apre la sessione di <paramref name="client"/>.</summary>
    public async Task<Guid> CreateAccountWithoutPasswordAsync(AccountClient? client = null, string displayName = "Atleta di prova")
    {
        client ??= Client;
        var id = Guid.NewGuid();
        using (var scope = Host.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var result = await users.CreateAsync(new AppUser
            {
                Id = id,
                UserName = id.ToString("D"),
                DisplayName = displayName,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            Assert.True(result.Succeeded);
        }

        var reply = await client.PostAsync(TestSignInStartupFilter.PathPrefix + id.ToString("D"));
        Assert.Equal(204, reply.Code);
        return id;
    }

    public async Task<UserRow> UserAsync(Guid id) =>
        await AccountsDb.FindUserByIdAsync(AdminConnectionString, id) ?? throw new InvalidOperationException("utente assente");

    public async ValueTask DisposeAsync() => await Host.DisposeAsync();
}

internal sealed record TestAccount(Guid Id, string Email, string Password, string DisplayName);
