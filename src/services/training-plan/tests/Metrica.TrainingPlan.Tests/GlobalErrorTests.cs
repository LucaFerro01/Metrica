using System.Net.Http.Headers;
using System.Text;
using Metrica.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Metrica.TrainingPlan.Tests;

/// <summary>Sostituto di analytics che fallisce con l'eccezione data: l'iniezione di un guasto SOLO nei test, nessun percorso di prova nel codice di produzione.</summary>
internal sealed class ThrowingGateway(Func<Exception> factory) : IAnalyticsGateway
{
    public Task<AnalyticsResult<Metrica.TrainingPlan.Core.AthleteThresholds>> GetThresholdsAsync(CancellationToken ct) => throw factory();

    public Task<AnalyticsResult<Metrica.TrainingPlan.Core.AthleteZones>> GetZonesAsync(CancellationToken ct) => throw factory();

    public Task<AnalyticsResult<IReadOnlyDictionary<Guid, ActivityLoad>>> GetActivityLoadAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) => throw factory();

    public Task<AnalyticsResult<IReadOnlyList<WeeklySummary>>> GetWeeklySummariesAsync(DateOnly from, DateOnly to, CancellationToken ct) => throw factory();

    public static Action<IServiceCollection> Replace(Func<Exception> factory) => services =>
    {
        services.RemoveAll<IAnalyticsGateway>();
        services.AddTransient<IAnalyticsGateway>(_ => new ThrowingGateway(factory));
    };
}

/// <summary>
/// Gestore globale delle eccezioni (REQ-041, AC-024): ogni eccezione non prevista, di qualunque tipo e per qualunque endpoint, e' SEMPRE lo stesso 500
/// <c>urn:metrica:problem:internal-error</c> con il solo <c>traceId</c> (nessun messaggio, stack, causa o dato dell'utente), e i log riportano solo il TIPO
/// dell'eccezione; gli errori del client (BadHttpRequestException: 400, 408, 413, 415) hanno codici 4xx stabili; le risposte specifiche degli endpoint non cambiano.
/// Il guasto e' iniettato con un <c>IAnalyticsGateway</c> sostitutivo registrato dal test.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Privacy")]
public sealed class GlobalErrorTests(TimescaleFixture db)
{
    private const string Marker = "zqxprivacymarker";
    private const string Monday = "2026-09-14";
    private const string Sunday = "2026-09-20";

    private static readonly string[] ProblemFields = ["type", "title", "status", "detail", "traceId"];

    public static TheoryData<string> FailingEndpoints() =>
    [
        $"/calendar?from={Monday}&to={Sunday}",
        $"/calendar/export.ics?from={Monday}&to={Sunday}",
        "/dashboard",
    ];

    private static void AssertFixedInternalError(ApiReply reply)
    {
        Assert.Equal(500, reply.Code);
        Assert.Equal("application/problem+json", reply.ContentType);
        Assert.Equal("internal-error", reply.ProblemCode);
        Assert.Equal("urn:metrica:problem:internal-error", reply.Json.GetProperty("type").GetString());
        Assert.Equal("Errore interno", reply.Json.GetProperty("title").GetString());
        Assert.Equal(500, reply.Json.GetProperty("status").GetInt32());
        Assert.All(reply.Json.EnumerateObject().Select(p => p.Name), name => Assert.Contains(name, ProblemFields));
        Assert.False(string.IsNullOrEmpty(reply.Json.GetProperty("traceId").GetString()));
        Assert.DoesNotContain("   at ", reply.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Exception", reply.Body, StringComparison.Ordinal);
        Assert.False(reply.Headers.ContainsKey("Content-Disposition"));
    }

    // ---------- eccezioni non previste ----------

    [Theory]
    [MemberData(nameof(FailingEndpoints))]
    public async Task AnUnhandledException_IsAlwaysTheSameFixedInternalError_WithNoMessageNoStackNoUserData_AndTheLogsHaveOnlyTheType(string url)
    {
        var user = Guid.NewGuid();
        var secret = $"boom {user} FTP 297 LTHR 171 {Marker} user@example.com Password=hunter2";
        var logs = new CapturingLogs();
        await using var rig = await TemplateRig.StartAsync(
            db, logs: logs, traceLogs: true, configureServices: ThrowingGateway.Replace(() => new InvalidOperationException(secret, new FormatException(secret))));
        await rig.CreateEntryAsync(user, CalendarSamples.Run(Monday, "Voce"));   // le voci esistono: il guasto e' quello di analytics, non dei dati

        var reply = await rig.GetAsync(user, url);

        AssertFixedInternalError(reply);
        foreach (var forbidden in new[] { secret, "297", "171", Marker, user.ToString("D"), user.ToString("N"), "hunter2", "user@example.com", rig.LastToken! })
        {
            Assert.DoesNotContain(forbidden, reply.Body, StringComparison.OrdinalIgnoreCase);
        }

        var all = string.Join('\n', logs.Entries);
        Assert.Contains(logs.Entries, e => e.Contains("Eccezione non gestita", StringComparison.Ordinal) && e.Contains("System.InvalidOperationException", StringComparison.Ordinal)
            && e.Contains("System.FormatException", StringComparison.Ordinal));
        foreach (var forbidden in new[] { "boom", "FTP 297", "LTHR 171", Marker, user.ToString("D"), user.ToString("N"), "hunter2", "user@example.com", rig.LastToken! })
        {
            Assert.DoesNotContain(forbidden, all, StringComparison.OrdinalIgnoreCase);
        }

        // Le richieste successive funzionano ancora e restano 404/401 come prima (nessuno stato rotto).
        Assert.Equal(404, (await rig.GetAsync(user, $"/templates/{Guid.NewGuid()}")).Code);
        Assert.Equal(401, (await rig.GetAsync(null, url)).Code);
    }

    [Fact]
    public async Task TheFixedErrorIsIdentical_WhateverTheExceptionType_AndNeverRevealsWhichOneHappened()
    {
        var kinds = new Func<Exception>[]
        {
            () => new InvalidOperationException("uno " + Marker),
            () => new DbUpdateException("due " + Marker, new InvalidOperationException("23505 duplicate key value " + Marker)),
            () => new ArgumentOutOfRangeException("param", "tre " + Marker),
            () => new TimeoutException("quattro " + Marker),
            () => new OperationCanceledException("cinque " + Marker),   // non e' una richiesta interrotta: e' un 500
            () => new System.Text.Json.JsonException("sei " + Marker),
            () => new NotSupportedException("sette " + Marker),
            () => new AggregateException("otto " + Marker, new Exception("nove " + Marker)),
        };
        var bodies = new List<string>();
        foreach (var kind in kinds)
        {
            await using var rig = await TemplateRig.StartAsync(db, configureServices: ThrowingGateway.Replace(kind));
            var reply = await rig.GetAsync(Guid.NewGuid(), $"/calendar?from={Monday}&to={Sunday}");
            AssertFixedInternalError(reply);
            Assert.DoesNotContain(Marker, reply.Body, StringComparison.Ordinal);
            bodies.Add(reply.Stable);
        }

        Assert.Single(bodies.Distinct());
    }

    [Fact]
    public async Task AnExceptionAfterAHeaderOfADownloadWasSet_DoesNotLeakTheDownloadHeaders()
    {
        // Il file ICS imposta le intestazioni solo a lettura finita; un guasto durante la lettura non lascia ne' nome file ne' tipo di contenuto del file.
        await using var rig = await TemplateRig.StartAsync(db, configureServices: ThrowingGateway.Replace(() => new InvalidOperationException(Marker)));

        var reply = await rig.GetBytesAsync(Guid.NewGuid(), $"/calendar/export.ics?from={Monday}&to={Sunday}");

        Assert.Equal(500, reply.Code);
        Assert.Equal("application/problem+json", reply.ContentType);
        Assert.Null(reply.Header("Content-Disposition"));
        Assert.DoesNotContain(Marker, Encoding.UTF8.GetString(reply.Body), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARealDatabaseFailure_IsTheSameFixedError_WithNoConnectionDetailsInTheResponse_AndNoSecretInTheLogs()
    {
        var logs = new CapturingLogs();
        var user = Guid.NewGuid();
        const string password = "SegretoDbQ1";
        var closed = ClosedPort.Address().Split(':')[^1];
        var connection = $"Host=127.0.0.1;Port={closed};Database=training_plan_unreachable;Username=utente_prova;Password={password};Timeout=3;Command Timeout=3;Pooling=false";
        await using var rig = await TemplateRig.StartAsync(db, logs: logs, traceLogs: true, connectionString: connection);

        var reply = await rig.GetAsync(user, "/templates");

        AssertFixedInternalError(reply);
        foreach (var forbidden in new[] { password, "utente_prova", "training_plan_unreachable", "127.0.0.1", closed, "Npgsql", "Postgres" })
        {
            Assert.DoesNotContain(forbidden, reply.Body, StringComparison.OrdinalIgnoreCase);
        }

        // Nei log ci possono essere categorie dell'infrastruttura di EF, ma mai la password ne' l'identita' dell'utente.
        var all = string.Join('\n', logs.Entries);
        Assert.Contains(logs.Entries, e => e.Contains("Eccezione non gestita", StringComparison.Ordinal));
        Assert.DoesNotContain(password, all, StringComparison.Ordinal);
        Assert.DoesNotContain(user.ToString("D"), all, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(user.ToString("N"), all, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(rig.LastToken!, all, StringComparison.Ordinal);
    }

    // ---------- errori del client (BadHttpRequestException) ----------

    [Theory]
    [InlineData(400, "bad-request")]
    [InlineData(408, "request-timeout")]
    [InlineData(413, "payload-too-large")]
    [InlineData(415, "unsupported-media-type")]
    [InlineData(431, "bad-request")]
    public async Task ABadHttpRequestException_IsAStable4xxProblem_WithTheItsOwnStatus_AndNeverItsMessage(int status, string code)
    {
        var logs = new CapturingLogs();
        await using var rig = await TemplateRig.StartAsync(
            db, logs: logs, traceLogs: true, configureServices: ThrowingGateway.Replace(() => new BadHttpRequestException("messaggio con " + Marker, status)));

        var reply = await rig.GetAsync(Guid.NewGuid(), $"/calendar?from={Monday}&to={Sunday}");

        Assert.Equal(status == 431 ? 431 : status, reply.Code);
        Assert.Equal("application/problem+json", reply.ContentType);
        Assert.Equal(code, reply.ProblemCode);
        Assert.All(reply.Json.EnumerateObject().Select(p => p.Name), name => Assert.Contains(name, ProblemFields));
        Assert.DoesNotContain(Marker, reply.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(Marker, string.Join('\n', logs.Entries), StringComparison.Ordinal);
        Assert.DoesNotContain(logs.Entries, e => e.Contains("Eccezione non gestita", StringComparison.Ordinal));   // un errore del client non e' un errore del servizio
    }

    // ---------- tipo di contenuto, JSON non valido, corpo troppo grande ----------

    private static async Task<ApiReply> SendRawAsync(TemplateRig rig, Guid user, string path, byte[] body, string? contentType, HttpMethod? method = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Post, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rig.TokenFor(user));
        request.Content = new ByteArrayContent(body);
        if (contentType is not null)
        {
            request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }

        using var response = await rig.Http.SendAsync(request);
        var headers = response.Headers.Concat(response.Content.Headers).ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        return new ApiReply(response.StatusCode, response.Content.Headers.ContentType?.MediaType, await response.Content.ReadAsStringAsync(), headers);
    }

    public static TheoryData<string, string> BodyEndpoints() => new()
    {
        { "POST", "/templates" },
        { "POST", "/calendar/entries" },
        { "POST", "/plans" },
        { "POST", "/plans/draft" },
    };

    [Theory]
    [MemberData(nameof(BodyEndpoints))]
    public async Task ABodyThatIsNotJson_Is415UnsupportedMediaType_WithAStableProblem(string method, string path)
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var body = Encoding.UTF8.GetBytes(TemplateSamples.Ac001());

        foreach (var contentType in new[] { "text/plain", "application/x-www-form-urlencoded", "text/xml", "application/octet-stream", null })
        {
            var reply = await SendRawAsync(rig, user, path, body, contentType, new HttpMethod(method));

            Assert.Equal(415, reply.Code);
            Assert.Equal("application/problem+json", reply.ContentType);
            Assert.Equal("unsupported-media-type", reply.ProblemCode);
            Assert.All(reply.Json.EnumerateObject().Select(p => p.Name), name => Assert.Contains(name, ProblemFields));
        }

        Assert.Equal(0L, await TrainingPlanSql.ScalarAsync(db, "SELECT count(*) FROM training_plan.workout_templates WHERE user_id = @u", ("u", user)));
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("application/json; charset=utf-8")]
    [InlineData("APPLICATION/JSON")]
    [InlineData("application/vnd.metrica.v1+json")]
    public async Task AnyJsonMediaType_IsAccepted(string contentType)
    {
        await using var rig = await TemplateRig.StartAsync(db);

        var reply = await SendRawAsync(rig, Guid.NewGuid(), "/templates", Encoding.UTF8.GetBytes(TemplateSamples.Ac001()), contentType);

        Assert.Equal(201, reply.Code);
    }

    [Theory]
    [MemberData(nameof(BodyEndpoints))]
    public async Task InvalidJsonAnEmptyBodyAnArrayOrATooLargeBody_AreTheEndpointsOwnStable400InvalidBody(string method, string path)
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var oversized = new string(' ', 300 * 1024) + "{}";
        string[] bodies = ["", "{", "{\"name\":", "[1,2]", "null", "\"testo\"", "12", "{\"a\":1}{\"b\":2}", oversized];

        foreach (var body in bodies)
        {
            var reply = await rig.SendAsync(user, new HttpMethod(method), path, body);

            Assert.Equal(400, reply.Code);
            Assert.Equal("application/problem+json", reply.ContentType);
            Assert.Equal("invalid-body", reply.ProblemCode);   // il codice dell'endpoint: il gestore globale non lo cambia
            Assert.DoesNotContain("testo", reply.Body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheSpecificResponsesOfTheEndpoints_AreUnchangedByTheGlobalHandler()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateAsync(user, TemplateSamples.Ac001("Uno"));

        Assert.Equal("template-not-found", (await rig.GetAsync(user, $"/templates/{Guid.NewGuid()}")).ProblemCode);
        Assert.Equal("precondition-required", (await rig.PutAsync(user, created.Id, TemplateSamples.Ac001("Due"), null)).ProblemCode);
        Assert.Equal("invalid-if-match", (await rig.PutAsync(user, created.Id, TemplateSamples.Ac001("Due"), "3")).ProblemCode);
        Assert.Equal("version-conflict", (await rig.PutAsync(user, created.Id, TemplateSamples.Ac001("Due"), "\"9\"")).ProblemCode);
        Assert.Equal("validation-failed", (await rig.PostAsync(user, """{"name":"","sport":"run","document":{}}""")).ProblemCode);
        Assert.Equal("invalid-query", (await rig.GetAsync(user, "/calendar?from=x&to=y")).ProblemCode);
        Assert.Equal(401, (await rig.GetAsync(null, "/templates")).Code);
        Assert.Equal(404, (await rig.GetAsync(user, "/percorso-inesistente")).Code);
    }
}
