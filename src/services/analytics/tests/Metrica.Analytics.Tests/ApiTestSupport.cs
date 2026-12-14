using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Metrica.Contracts;
using Metrica.TestInfrastructure;

namespace Metrica.Analytics.Tests;

/// <summary>Risposta HTTP letta per intero: stato, tipo di contenuto, corpo e nomi delle intestazioni.</summary>
internal sealed record ApiResponse(HttpStatusCode Status, string? ContentType, string Body, IReadOnlyList<string> HeaderNames)
{
    public int Code => (int)Status;

    public JsonElement Json => JsonDocument.Parse(Body).RootElement.Clone();

    /// <summary>Corpo senza i campi che cambiano a ogni richiesta (<c>traceId</c>): serve a confrontare due risposte "uguali".</summary>
    public string Stable
    {
        get
        {
            if (Body.Length == 0 || JsonNode.Parse(Body) is not JsonObject node)
            {
                return Body;
            }

            node.Remove("traceId");
            return node.ToJsonString();
        }
    }

    /// <summary>Codici <c>type</c> (suffisso dopo <c>urn:metrica:problem:</c>) degli errori per campo, come <c>campo=codice</c>.</summary>
    public IReadOnlyList<string> FieldErrors =>
        [.. Json.GetProperty("errors").EnumerateArray().Select(e => $"{e.GetProperty("field").GetString()}={CodeOf(e.GetProperty("type").GetString()!)}")];

    /// <summary>Codice del problema (suffisso di <c>type</c>).</summary>
    public string ProblemCode => CodeOf(Json.GetProperty("type").GetString()!);

    private static string CodeOf(string type)
    {
        const string prefix = "urn:metrica:problem:";
        Assert.StartsWith(prefix, type, StringComparison.Ordinal);
        return type[prefix.Length..];
    }
}

/// <summary>
/// Host reale di <c>analytics</c> con i token firmati di prova e un orologio controllato dal test: una richiesta HTTP vera, un
/// utente per token. L'utente viene sempre e solo dal token.
/// </summary>
internal sealed class ApiRig : IAsyncDisposable
{
    /// <summary>"Oggi" dell'host: 15 settembre 2026.</summary>
    public static readonly DateTimeOffset DefaultNow = new(2026, 9, 15, 12, 0, 0, TimeSpan.Zero);

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly TestTokenIssuer _issuer;
    private readonly TestJwksServer _jwks;

    private ApiRig(TestTokenIssuer issuer, TestJwksServer jwks, AnalyticsHost host, ManualTimeProvider clock)
    {
        _issuer = issuer;
        _jwks = jwks;
        Host = host;
        Clock = clock;
        Http = host.Start();
    }

    public AnalyticsHost Host { get; }

    public ManualTimeProvider Clock { get; }

    public HttpClient Http { get; }

    public static async Task<ApiRig> StartAsync(
        TimescaleFixture db,
        NatsFixture nats,
        DateTimeOffset? now = null,
        ILoggerProvider? logs = null,
        bool traceLogs = false,
        IReadOnlyDictionary<string, string?>? extraSettings = null,
        Action<IServiceCollection>? configureServices = null)
    {
        await MigratedDatabase.EnsureAsync(db);
        var issuer = new TestTokenIssuer();
        var jwks = await TestJwksServer.StartAsync(issuer);
        var clock = new ManualTimeProvider(now ?? DefaultNow);
        Dictionary<string, string?>? settings = traceLogs
            ? new()
            {
                ["Logging:LogLevel:Default"] = "Trace",
                ["Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command"] = "Trace",
            }
            : null;
        foreach (var (key, value) in extraSettings ?? new Dictionary<string, string?>())
        {
            settings ??= [];
            settings[key] = value;
        }

        var host = AnalyticsHost.Development(
            db,
            nats,
            issuer,
            jwks,
            settings,
            logs,
            services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
                configureServices?.Invoke(services);
            });
        return new ApiRig(issuer, jwks, host, clock);
    }

    /// <summary>Richiesta con il token di <paramref name="user"/> (nessun token se <c>null</c>) e corpo JSON o testo grezzo.</summary>
    public async Task<ApiResponse> SendAsync(
        Guid? user,
        HttpMethod method,
        string path,
        object? json = null,
        string? raw = null,
        string audience = ApiAudiences.Analytics,
        string contentType = "application/json",
        IReadOnlyList<(string Name, string Value)>? headers = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (user is { } id)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _issuer.Create(id, audience));
        }

        foreach (var (name, value) in headers ?? [])
        {
            request.Headers.Add(name, value);
        }

        if (json is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(json, Web), Encoding.UTF8, contentType);
        }
        else if (raw is not null)
        {
            request.Content = new StringContent(raw, Encoding.UTF8, contentType);
        }

        using var response = await Http.SendAsync(request);
        return new ApiResponse(
            response.StatusCode,
            response.Content.Headers.ContentType?.MediaType,
            await response.Content.ReadAsStringAsync(),
            [.. response.Headers.Select(h => h.Key).Where(k => k != "X-Correlation-Id").Order(StringComparer.Ordinal)]);
    }

    public Task<ApiResponse> GetAsync(Guid? user, string path) => SendAsync(user, HttpMethod.Get, path);

    public Task<ApiResponse> PutValueAsync(Guid user, string kind, string validFrom, object value) =>
        SendAsync(user, HttpMethod.Put, "/profile/values", new { kind, validFrom, value });

    public Task<ApiResponse> DeleteAsync(Guid user, string path) => SendAsync(user, HttpMethod.Delete, path);

    public Task<ApiResponse> PostAsync(Guid user, string path) => SendAsync(user, HttpMethod.Post, path);

    /// <summary>Crea un valore e ne restituisce l'id (il test fallisce se la risposta non e' 200/201).</summary>
    public async Task<Guid> SeedValueAsync(Guid user, string kind, string validFrom, object value)
    {
        var response = await PutValueAsync(user, kind, validFrom, value);
        Assert.True(response.Code is 200 or 201, $"{kind}@{validFrom}: {response.Code} {response.Body}");
        return response.Json.GetProperty("id").GetGuid();
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await Host.DisposeAsync();
        await _jwks.DisposeAsync();
        _issuer.Dispose();
    }
}

/// <summary>Lavoro di ricalcolo letto come superutente.</summary>
internal sealed record JobRow(Guid Id, string Reason, DateOnly? From, DateOnly? To, int AlgorithmVersion, string State, int Processed, DateTime CreatedAt);

internal sealed record StoredValueRow(Guid Id, string Kind, DateOnly ValidFrom, double? Number, string? Text);

/// <summary>Letture e scritture di verifica per le API come superutente (indipendenti dal codice sotto test).</summary>
internal static class ApiData
{
    public static async Task<IReadOnlyList<JobRow>> JobsAsync(TimescaleFixture db, Guid userId)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT id, reason, from_date, to_date, algorithm_version, state, processed_count, created_at FROM analytics.recompute_jobs WHERE user_id = @u ORDER BY created_at, reason, from_date",
            connection);
        command.Parameters.AddWithValue("u", userId);
        var rows = new List<JobRow>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new JobRow(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetFieldValue<DateOnly>(2),
                reader.IsDBNull(3) ? null : reader.GetFieldValue<DateOnly>(3),
                reader.GetInt32(4),
                reader.GetString(5),
                reader.GetInt32(6),
                DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc)));
        }

        return rows;
    }

    public static async Task<IReadOnlyList<StoredValueRow>> ValuesAsync(TimescaleFixture db, Guid userId, string? kind = null)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT id, kind, valid_from, value_number, value_text FROM analytics.profile_values WHERE user_id = @u AND (@k::text IS NULL OR kind = @k) ORDER BY kind, valid_from",
            connection);
        command.Parameters.AddWithValue("u", userId);
        command.Parameters.AddWithValue("k", (object?)kind ?? DBNull.Value);
        var rows = new List<StoredValueRow>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new StoredValueRow(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetFieldValue<DateOnly>(2),
                reader.IsDBNull(3) ? null : reader.GetDouble(3),
                reader.IsDBNull(4) ? null : reader.GetString(4)));
        }

        return rows;
    }

    public static async Task<double[]?> ZoneOverrideAsync(TimescaleFixture db, Guid userId, string metric)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT boundaries FROM analytics.zone_overrides WHERE user_id = @u AND metric = @m", connection);
        command.Parameters.AddWithValue("u", userId);
        command.Parameters.AddWithValue("m", metric);
        return await command.ExecuteScalarAsync() as double[];
    }

    public static Task<long> CountAsync(TimescaleFixture db, string table, Guid userId) => AnalyticsData.CountAsync(db, table, userId);

    /// <summary>Inserisce direttamente una proposta (per i casi che il calcolo non produce: stato diverso da pending, valori fuori scala).</summary>
    public static async Task<Guid> InsertProposalAsync(
        TimescaleFixture db, Guid userId, string kind, double value, string status = "pending", string? basisHash = null)
    {
        var id = Guid.NewGuid();
        await AnalyticsData.ExecuteAsync(
            db,
            """
            INSERT INTO analytics.threshold_proposals (id, user_id, kind, value_number, basis, basis_hash, confidence, status, created_at, decided_at)
            VALUES (@i, @u, @k, @v, '{"method":"test"}'::jsonb, @h, 'low', @s, now(), NULL)
            """,
            ("i", id), ("u", userId), ("k", kind), ("v", value), ("h", basisHash ?? Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N")), ("s", status));
        return id;
    }

    public static Task<string> ProposalStatusAsync(TimescaleFixture db, Guid proposalId) =>
        AnalyticsData.ScalarAsync<string>(db, "SELECT status FROM analytics.threshold_proposals WHERE id = @i", ("i", proposalId));

    public static DateOnly D(string iso) => DateOnly.ParseExact(iso, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
}
