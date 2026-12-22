using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Metrica.Contracts;
using Metrica.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Metrica.TrainingPlan.Tests;

/// <summary>Risposta HTTP letta per intero: stato, tipo di contenuto, corpo e intestazioni.</summary>
internal sealed record ApiReply(HttpStatusCode Status, string? ContentType, string Body, IReadOnlyDictionary<string, string> Headers)
{
    public int Code => (int)Status;

    public JsonElement Json => JsonDocument.Parse(Body).RootElement.Clone();

    public string? ETag => Headers.TryGetValue("ETag", out var value) ? value : null;

    public string? Location => Headers.TryGetValue("Location", out var value) ? value : null;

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

    /// <summary>Codice del problema (suffisso di <c>type</c> dopo <c>urn:metrica:problem:</c>).</summary>
    public string ProblemCode => CodeOf(Json.GetProperty("type").GetString()!);

    /// <summary>Errori per campo come <c>campo=codice</c>.</summary>
    public IReadOnlyList<string> FieldErrors =>
        [.. Json.GetProperty("errors").EnumerateArray().Select(e => $"{e.GetProperty("field").GetString()}={CodeOf(e.GetProperty("type").GetString()!)}")];

    public Guid Id => Json.GetProperty("id").GetGuid();

    private static string CodeOf(string type)
    {
        const string prefix = "urn:metrica:problem:";
        Assert.StartsWith(prefix, type, StringComparison.Ordinal);
        return type[prefix.Length..];
    }
}

/// <summary>Risposta HTTP con corpo binario.</summary>
internal sealed record BinaryReply(HttpStatusCode Status, string? ContentType, byte[] Body, IReadOnlyDictionary<string, string> Headers)
{
    public int Code => (int)Status;

    /// <summary>Come <see cref="ApiReply"/> per le risposte di errore (JSON).</summary>
    public ApiReply AsText() => new(Status, ContentType, Encoding.UTF8.GetString(Body), Headers);

    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
}

/// <summary>Documenti e corpi sintetici dei template (JSON come lo legge <c>WorkoutDocumentJson</c>).</summary>
internal static class TemplateSamples
{
    public static string Name(string name) => JsonSerializer.Serialize(name);

    /// <summary>JSON compatto con i numeri riscritti come double (<c>3.0</c> e <c>3</c> sono lo stesso valore): serve a confrontare due documenti.</summary>
    public static string Normalize(JsonElement element)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            Write(writer, element);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void Write(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    Write(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    Write(writer, item);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.Number:
                writer.WriteNumberValue(element.GetDouble());
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    /// <summary>AC-001: riscaldamento 10', 5 x (3' in zona 4 di ritmo + 2' di recupero), defaticamento 10'. Totale 45 minuti.</summary>
    public const string Ac001Document = """
        {"schemaVersion":1,"sport":"run","nodes":[
          {"type":"step","kind":"warmup","duration":{"kind":"time","value":600},"absolute":{"unit":"m/s","min":3.0,"max":3.0}},
          {"type":"repeat","repetitions":5,"children":[
            {"type":"step","kind":"work","duration":{"kind":"time","value":180},"relative":{"metric":"run_pace","zone":4}},
            {"type":"step","kind":"recovery","duration":{"kind":"time","value":120},"absolute":{"unit":"m/s","min":2.0,"max":3.0}}]},
          {"type":"step","kind":"cooldown","duration":{"kind":"time","value":600},"absolute":{"unit":"m/s","min":3.0,"max":3.0}}]}
        """;

    public const string RideDocument = """
        {"schemaVersion":1,"sport":"ride","nodes":[
          {"type":"step","kind":"warmup","duration":{"kind":"time","value":600},"relative":{"metric":"power","zone":2}},
          {"type":"step","kind":"work","duration":{"kind":"time","value":1200},"relative":{"metric":"power","percentMin":95,"percentMax":95},"absolute":{"unit":"watt","min":200,"max":210}}]}
        """;

    public const string SwimDocument = """
        {"schemaVersion":1,"sport":"swim","nodes":[
          {"type":"step","kind":"warmup","duration":{"kind":"distance","value":400},"relative":{"metric":"swim_pace","zone":2}},
          {"type":"repeat","repetitions":8,"children":[
            {"type":"step","kind":"work","duration":{"kind":"distance","value":100},"relative":{"metric":"swim_pace","percentMin":100,"percentMax":100},"absolute":{"unit":"s/100m","min":85,"max":92}},
            {"type":"step","kind":"recovery","duration":{"kind":"time","value":20}}]}]}
        """;

    /// <summary>Triathlon: nuoto 750 m, transizione 120 s, bici 3600 s, transizione 90 s, corsa 5000 m.</summary>
    public const string TriathlonDocument = """
        {"schemaVersion":1,"sport":"multisport","segments":[
          {"type":"sport","sport":"swim","nodes":[{"type":"step","kind":"work","duration":{"kind":"distance","value":750},"absolute":{"unit":"s/100m","min":100,"max":100}}]},
          {"type":"transition","durationSeconds":120},
          {"type":"sport","sport":"ride","nodes":[{"type":"step","kind":"work","duration":{"kind":"time","value":3600},"absolute":{"unit":"watt","min":200,"max":200}}]},
          {"type":"transition","durationSeconds":90},
          {"type":"sport","sport":"run","nodes":[{"type":"step","kind":"work","duration":{"kind":"distance","value":5000},"absolute":{"unit":"s/km","min":300,"max":300}}]}]}
        """;

    /// <summary>Un solo step a tempo con target assoluto di velocita': 600 s a 3 m/s (1800 m).</summary>
    public const string MinimalDocument = """{"schemaVersion":1,"sport":"run","nodes":[{"type":"step","kind":"work","duration":{"kind":"time","value":600},"absolute":{"unit":"m/s","min":3.0,"max":3.0}}]}""";

    /// <summary>Solo un target relativo (nessun assoluto): senza la soglia lo step non e' risolto.</summary>
    public const string RelativeOnlyDocument = """{"schemaVersion":1,"sport":"run","nodes":[{"type":"step","kind":"work","duration":{"kind":"time","value":600},"relative":{"metric":"run_pace","percentMin":90,"percentMax":90}}]}""";

    public static string Body(string name, string sport, string document, string? description = null) =>
        $$"""{"name":{{Name(name)}},"sport":"{{sport}}"{{(description is null ? "" : $",\"description\":{Name(description)}")}},"document":{{document}}}""";

    public static string Ac001(string name = "Ripetute 5x3") => Body(name, "run", Ac001Document, "sintetico");
}

/// <summary>Analytics finto con dati sintetici nella forma dei modelli reali (<c>GET /profile</c>, <c>GET /zones</c>).</summary>
internal static class SyntheticAnalytics
{
    private static string Entry(string kind, string unit, double value) =>
        $$"""{"kind":"{{kind}}","unit":"{{unit}}","inForce":{"id":"11111111-1111-1111-1111-111111111111","kind":"{{kind}}","validFrom":"2026-01-01","valueNumber":{{value.ToString(CultureInfo.InvariantCulture)}},"valueText":null},"history":[]}""";

    public static string Profile(params string[] kinds) => $$"""{"asOf":"2026-06-10","kinds":[{{string.Join(",", kinds)}}],"pendingProposals":[]}""";

    /// <summary>Soglie sintetiche: FTP 250 W, soglia di corsa 4,0 m/s, CSS 1,0 m/s, FC max 190, a riposo 50.</summary>
    public static readonly string FullProfile = Profile(
        Entry("ftp", "W", 250), Entry("run_threshold_pace", "m/s", 4.0), Entry("css", "m/s", 1.0), Entry("hr_max", "bpm", 190), Entry("hr_rest", "bpm", 50));

    /// <summary>Zona 4 di ritmo di corsa 250-200 s/km (5,0-4,0 m/s); potenza zona 2 150-200 W; nuoto zona 2 120-110 s/100m.</summary>
    public const string FullZones = """
        {"on":"2026-06-10","metrics":[
          {"metric":"run_pace","unit":"s/km","sports":["run"],"source":"default","method":"m","omittedReason":null,
           "zones":[{"number":4,"name":"z4","lowerBound":250,"upperBound":200}]},
          {"metric":"power","unit":"W","sports":["ride"],"source":"default","method":"m","omittedReason":null,
           "zones":[{"number":2,"name":"z2","lowerBound":150,"upperBound":200}]},
          {"metric":"swim_pace","unit":"s/100m","sports":["swim"],"source":"default","method":"m","omittedReason":null,
           "zones":[{"number":2,"name":"z2","lowerBound":120,"upperBound":110}]}
        ]}
        """;

    public const string EmptyZones = """
        {"on":"2026-06-10","metrics":[
          {"metric":"run_pace","unit":"s/km","sports":["run"],"source":"default","method":null,"omittedReason":"missing-threshold","zones":null},
          {"metric":"power","unit":"W","sports":["ride"],"source":"default","method":null,"omittedReason":"missing-threshold","zones":null}
        ]}
        """;

    public static FakeAnalytics WithData(string profile, string zones) => new(async context =>
    {
        var body = context.Request.Path.Value switch
        {
            "/profile" => profile,
            "/zones" => zones,
            _ => null,
        };
        if (body is null)
        {
            context.Response.StatusCode = 404;
            return;
        }

        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(body);
    });

    public static FakeAnalytics Full() => WithData(FullProfile, FullZones);

    public static FakeAnalytics NoThresholds() => WithData(Profile(), EmptyZones);
}

/// <summary>
/// L'host reale con token firmati di prova e un orologio controllato dal test, collegato a un analytics finto (client di produzione vero) o,
/// se non c'e', a una porta chiusa (analytics non disponibile). L'utente viene sempre e solo dal token.
/// </summary>
internal sealed class TemplateRig : IAsyncDisposable
{
    public static readonly DateTimeOffset DefaultNow = new(2026, 9, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly TestTokenIssuer _issuer;
    private readonly TestJwksServer _jwks;
    private readonly TrainingPlanHost _host;

    private TemplateRig(TestTokenIssuer issuer, TestJwksServer jwks, TrainingPlanHost host, ManualTimeProvider clock, FakeAnalytics? analytics)
    {
        _issuer = issuer;
        _jwks = jwks;
        _host = host;
        Clock = clock;
        Analytics = analytics;
        Http = host.Start();
    }

    public ManualTimeProvider Clock { get; }

    public FakeAnalytics? Analytics { get; }

    public HttpClient Http { get; }

    /// <summary>I servizi dell'host (per le statistiche dei consumatori e per aprire contesti sul suo database).</summary>
    public IServiceProvider Services => _host.Services;

    /// <summary>L'ultimo token inviato da <see cref="SendAsync"/> (serve a verificare l'inoltro verso analytics).</summary>
    public string? LastToken { get; private set; }

    /// <summary>Un token valido di <paramref name="user"/> (e' anche l'ultimo token inviato, <see cref="LastToken"/>).</summary>
    public string TokenFor(Guid user, string audience = ApiAudiences.TrainingPlan)
    {
        LastToken = _issuer.Create(user, audience);
        return LastToken;
    }

    public static async Task<TemplateRig> StartAsync(
        TimescaleFixture db, FakeAnalytics? analytics = null, ILoggerProvider? logs = null, bool traceLogs = false,
        IReadOnlyDictionary<string, string?>? extraSettings = null, Action<IServiceCollection>? configureServices = null, string? connectionString = null)
    {
        await MigratedDatabase.EnsureAsync(db);
        var issuer = new TestTokenIssuer();
        var jwks = await TestJwksServer.StartAsync(issuer);
        var clock = new ManualTimeProvider(DefaultNow);
        var settings = new Dictionary<string, string?> { ["Analytics:InternalAddress"] = analytics?.BaseAddress ?? ClosedPort.Address() };
        if (traceLogs)
        {
            settings["Logging:LogLevel:Default"] = "Trace";
            settings["Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command"] = "Trace";
        }

        foreach (var (key, value) in extraSettings ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        var host = TrainingPlanHost.Development(
            db,
            issuer,
            jwks,
            settings,
            logs,
            services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
                configureServices?.Invoke(services);
            },
            connectionString);
        return new TemplateRig(issuer, jwks, host, clock, analytics);
    }

    /// <summary>Richiesta con il token di <paramref name="user"/> (nessun token se <c>null</c>) e corpo testuale (JSON o altro).</summary>
    public async Task<ApiReply> SendAsync(
        Guid? user,
        HttpMethod method,
        string path,
        string? body = null,
        string audience = ApiAudiences.TrainingPlan,
        string contentType = "application/json",
        IReadOnlyList<(string Name, string Value)>? headers = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (user is { } id)
        {
            LastToken = _issuer.Create(id, audience);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", LastToken);
        }

        foreach (var (name, value) in headers ?? [])
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, contentType);
        }

        using var response = await Http.SendAsync(request);
        var responseHeaders = response.Headers.Concat(response.Content.Headers)
            .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        return new ApiReply(response.StatusCode, response.Content.Headers.ContentType?.MediaType, await response.Content.ReadAsStringAsync(), responseHeaders);
    }

    /// <summary>GET con il token di <paramref name="user"/> e corpo letto come BYTE (esportazioni binarie).</summary>
    public async Task<BinaryReply> GetBytesAsync(Guid? user, string path, string audience = ApiAudiences.TrainingPlan)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (user is { } id)
        {
            LastToken = _issuer.Create(id, audience);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", LastToken);
        }

        using var response = await Http.SendAsync(request);
        var headers = response.Headers.Concat(response.Content.Headers)
            .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        return new BinaryReply(response.StatusCode, response.Content.Headers.ContentType?.MediaType, await response.Content.ReadAsByteArrayAsync(), headers);
    }

    public Task<ApiReply> GetAsync(Guid? user, string path) => SendAsync(user, HttpMethod.Get, path);

    public Task<ApiReply> PostAsync(Guid? user, string body) => SendAsync(user, HttpMethod.Post, "/templates", body);

    public Task<ApiReply> PutAsync(Guid user, Guid id, string body, string? ifMatch) =>
        SendAsync(user, HttpMethod.Put, $"/templates/{id}", body, headers: ifMatch is null ? null : [("If-Match", ifMatch)]);

    public Task<ApiReply> DeleteAsync(Guid user, Guid id, string? ifMatch) =>
        SendAsync(user, HttpMethod.Delete, $"/templates/{id}", headers: ifMatch is null ? null : [("If-Match", ifMatch)]);

    /// <summary>Crea un template (il test fallisce se la risposta non e' 201) e restituisce la risposta.</summary>
    public async Task<ApiReply> CreateAsync(Guid user, string body)
    {
        var reply = await PostAsync(user, body);
        Assert.True(reply.Code == 201, $"POST /templates: {reply.Code} {reply.Body}");
        return reply;
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await _host.DisposeAsync();
        await _jwks.DisposeAsync();
        _issuer.Dispose();
        if (Analytics is not null)
        {
            await Analytics.DisposeAsync();
        }
    }
}
