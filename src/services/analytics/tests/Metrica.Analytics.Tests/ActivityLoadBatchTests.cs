using System.Text.Json;
using Metrica.Contracts;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.ReadJson;

namespace Metrica.Analytics.Tests;

/// <summary>
/// <c>GET /activities/load?ids=</c> (REQ-028, DEC-011): il TSS svolto di piu' attivita' in una sola richiesta. Da 1 a 100 GUID canonici
/// separati da virgola, senza spazi; i doppioni si restituiscono una volta, nell'ordine della prima comparsa. Le attivita' sconosciute, di
/// un altro utente o senza risultato di carico sono omesse: la risposta non distingue "non esiste" da "e' di un altro". L'utente viene
/// solo dal token. Dati sintetici scritti direttamente nel database.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Api")]
public sealed class ActivityLoadBatchTests(TimescaleFixture db, NatsFixture nats)
{
    private const string Day = "2026-08-20T08:00:00Z";

    private static string Ids(params Guid[] ids) => string.Join(',', ids);

    private static string Url(params Guid[] ids) => $"/activities/load?ids={Ids(ids)}";

    private static List<(Guid Id, double Tss, string Method)> Entries(ApiResponse response) =>
        [.. response.Json.EnumerateArray().Select(e => (e.Prop("activityId").GetGuid(), e.Num("tss"), e.Str("method")!))];

    private Task<Guid> SeedAsync(Guid user, double? tss, bool withMetrics = true) =>
        ReadSeed.ActivityAsync(db, user, Day, "ride", tss, withMetrics: withMetrics);

    private Task SetMethodAsync(Guid publicId, string code) =>
        AnalyticsData.ExecuteAsync(
            db,
            "UPDATE analytics.activity_metrics SET tss_method = @c WHERE activity_id = (SELECT id FROM analytics.activities WHERE activity_id = @p)",
            ("c", code), ("p", publicId));

    [Fact]
    public async Task ReturnsTssAndMethodOfTheTokenUsersActivities_InOrderOfFirstAppearance()
    {
        var user = Guid.NewGuid();
        var (a, b, c) = (await SeedAsync(user, 41.5), await SeedAsync(user, 77.25), await SeedAsync(user, 12));
        await SetMethodAsync(b, "hr-trimp-male");
        await using var rig = await ApiRig.StartAsync(db, nats);

        var response = await rig.GetAsync(user, Url(c, a, b));

        Assert.Equal(200, response.Code);
        Assert.Equal("application/json", response.ContentType);
        Assert.Equal(
            [(c, 12d, "power-np-coggan"), (a, 41.5, "power-np-coggan"), (b, 77.25, "hr-banister-trimp-male")],   // il metodo della formula, non il codice abbreviato salvato
            Entries(response));
        Assert.All(response.Json.EnumerateArray(), e => Assert.Equal(["activityId", "method", "tss"], e.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)));
    }

    [Fact]
    public async Task ExposesTheSameValueAndMethodAsTheMetricsEndpoint()
    {
        var user = Guid.NewGuid();
        var a = await SeedAsync(user, 33.333333333333336);
        await SetMethodAsync(a, "hr-trimp-female");
        await using var rig = await ApiRig.StartAsync(db, nats);

        var batch = Assert.Single(Entries(await rig.GetAsync(user, Url(a))));
        var load = (await rig.GetAsync(user, $"/activities/{a}/metrics")).Json.Prop("load");

        Assert.Equal((load.Num("tss"), load.Str("method")), (batch.Tss, batch.Method));
        Assert.Equal("hr-banister-trimp-female", batch.Method);
    }

    [Fact]
    public async Task AnotherUsersIds_AreOmitted_AndTheResponseIsByteIdenticalToUnknownIds()
    {
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        var aliceActivity = await SeedAsync(alice, 50);
        var bobActivity = await SeedAsync(bob, 80);
        await using var rig = await ApiRig.StartAsync(db, nats);

        var foreign = await rig.GetAsync(alice, Url(aliceActivity, bobActivity));
        var unknown = await rig.GetAsync(alice, Url(aliceActivity, Guid.NewGuid()));
        var onlyForeign = await rig.GetAsync(alice, Url(bobActivity));
        var onlyUnknown = await rig.GetAsync(alice, Url(Guid.NewGuid()));

        Assert.Equal(200, foreign.Code);
        Assert.Equal([(aliceActivity, 50d, "power-np-coggan")], Entries(foreign));
        Assert.Equal(unknown.Body, foreign.Body);
        Assert.Equal(unknown.ContentType, foreign.ContentType);
        Assert.Equal(unknown.HeaderNames, foreign.HeaderNames);
        Assert.Equal("[]", onlyForeign.Body);
        Assert.Equal(onlyUnknown.Body, onlyForeign.Body);
        Assert.Equal(onlyUnknown.HeaderNames, onlyForeign.HeaderNames);
        Assert.DoesNotContain(bobActivity.ToString(), foreign.Body, StringComparison.Ordinal);
        Assert.Equal([(bobActivity, 80d, "power-np-coggan")], Entries(await rig.GetAsync(bob, Url(aliceActivity, bobActivity))));
    }

    [Fact]
    public async Task TheUserComesOnlyFromTheToken_NeverFromTheQuery()
    {
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        var bobActivity = await SeedAsync(bob, 80);
        await using var rig = await ApiRig.StartAsync(db, nats);

        var response = await rig.SendAsync(
            alice, HttpMethod.Get, $"{Url(bobActivity)}&userId={bob}&user_id={bob}&sub={bob}", headers: [("X-User-Id", bob.ToString())]);

        Assert.Equal(200, response.Code);
        Assert.Equal("[]", response.Body);
    }

    [Fact]
    public async Task ActivitiesWithoutALoadResult_AreOmitted()
    {
        var user = Guid.NewGuid();
        var withLoad = await SeedAsync(user, 60);
        var noTss = await SeedAsync(user, null);                       // metriche presenti ma carico omesso
        var noMetrics = await SeedAsync(user, 90, withMetrics: false); // nessun risultato ancora
        await using var rig = await ApiRig.StartAsync(db, nats);

        var response = await rig.GetAsync(user, Url(noMetrics, noTss, withLoad));

        Assert.Equal(200, response.Code);
        Assert.Equal([(withLoad, 60d, "power-np-coggan")], Entries(response));
        Assert.Equal("[]", (await rig.GetAsync(user, Url(noMetrics, noTss))).Body);
    }

    [Fact]
    public async Task Duplicates_AreAcceptedAndReturnedOnce_InOrderOfFirstAppearance()
    {
        var user = Guid.NewGuid();
        var (a, b) = (await SeedAsync(user, 10), await SeedAsync(user, 20));
        await using var rig = await ApiRig.StartAsync(db, nats);

        var response = await rig.GetAsync(user, Url(b, a, b, a, b));

        Assert.Equal(200, response.Code);
        Assert.Equal([b, a], Entries(response).Select(e => e.Id));
    }

    [Fact]
    public async Task UppercaseGuidsAndAnEncodedComma_AreAccepted_AndTheIdIsReturnedInCanonicalForm()
    {
        var user = Guid.NewGuid();
        var (a, b) = (await SeedAsync(user, 10), await SeedAsync(user, 20));
        await using var rig = await ApiRig.StartAsync(db, nats);

        var upper = await rig.GetAsync(user, $"/activities/load?ids={a.ToString().ToUpperInvariant()}%2C{b.ToString().ToUpperInvariant()}");

        Assert.Equal(200, upper.Code);
        Assert.Equal([a, b], Entries(upper).Select(e => e.Id));
        Assert.Contains(a.ToString(), upper.Body, StringComparison.Ordinal);   // minuscolo, come nelle altre risposte
    }

    [Fact]
    public async Task ExactlyOneHundredIds_AreAccepted_AndOneHundredAndOneAreRejected()
    {
        var user = Guid.NewGuid();
        var real = await SeedAsync(user, 42);
        var hundred = Enumerable.Range(0, 99).Select(_ => Guid.NewGuid()).Append(real).ToArray();
        var tooMany = hundred.Append(Guid.NewGuid()).ToArray();
        await using var rig = await ApiRig.StartAsync(db, nats);

        var ok = await rig.GetAsync(user, Url(hundred));
        var rejected = await rig.GetAsync(user, Url(tooMany));

        Assert.Equal(200, ok.Code);
        Assert.Equal([real], Entries(ok).Select(e => e.Id));
        AssertInvalidQuery(rejected, tooMany[^1].ToString());
        Assert.DoesNotContain(real.ToString(), rejected.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OneHundredDuplicatesOfTheSameId_CountAs100Items_AndOneMoreIsRejected()
    {
        var user = Guid.NewGuid();
        var id = await SeedAsync(user, 42);
        await using var rig = await ApiRig.StartAsync(db, nats);

        var ok = await rig.GetAsync(user, Url([.. Enumerable.Repeat(id, 100)]));
        var rejected = await rig.GetAsync(user, Url([.. Enumerable.Repeat(id, 101)]));

        Assert.Equal(200, ok.Code);
        Assert.Single(Entries(ok));
        AssertInvalidQuery(rejected);
    }

    public static TheoryData<string> InvalidIds()
    {
        var good = "00000000-0000-0000-0000-0000000000a1";
        var other = "00000000-0000-0000-0000-0000000000a2";
        return new()
        {
            { string.Empty },                                    // ids=
            { "zqxbad" },                                        // non e' un GUID
            { $"{good},zqxbad" },
            { $"{good},{other[..35]}" },                         // troppo corto
            { $"{good},{other}0" },                              // troppo lungo
            { $"{good}," },                                      // elemento vuoto in coda
            { $",{good}" },                                      // elemento vuoto in testa
            { $"{good},,{other}" },                              // elemento vuoto in mezzo
            { "," },
            { $"{good},%20{other}" },                            // spazi attorno agli elementi: non ammessi
            { $"{good}%20,{other}" },
            { $"%20{good}" },
            { $"{good},+{other}" },
            { "%20" },
            { good.Replace("-", string.Empty) },                 // formato senza trattini
            { $"{{{good}}}" },                                   // con parentesi graffe
            { $"({good})" },
            { $"{good};{other}" },                               // altro separatore
            { $"{good}%00" },
            { "00000000-0000-0000-0000-00000000000g" },
        };
    }

    [Theory]
    [MemberData(nameof(InvalidIds))]
    public async Task AMalformedOrEmptyItem_IsA400InvalidQuery_NamingTheParameterButNeverTheValue(string ids)
    {
        var user = Guid.NewGuid();
        await SeedAsync(user, 42);
        await using var rig = await ApiRig.StartAsync(db, nats);

        var response = await rig.GetAsync(user, $"/activities/load?ids={ids}");

        AssertInvalidQuery(response, ids.Length > 4 ? ids : null);
    }

    [Fact]
    public async Task AMissingOrRepeatedIdsParameter_IsA400InvalidQuery()
    {
        var user = Guid.NewGuid();
        var (a, b) = (await SeedAsync(user, 10), await SeedAsync(user, 20));
        await using var rig = await ApiRig.StartAsync(db, nats);

        AssertInvalidQuery(await rig.GetAsync(user, "/activities/load"));
        AssertInvalidQuery(await rig.GetAsync(user, "/activities/load?ids"));
        AssertInvalidQuery(await rig.GetAsync(user, "/activities/load?other=1"));
        AssertInvalidQuery(await rig.GetAsync(user, $"/activities/load?ids={a}&ids={b}"));
        AssertInvalidQuery(await rig.GetAsync(user, $"/activities/load?IDS_={a}"));
    }

    [Fact]
    public async Task WithoutToken_OrWithAnotherAudience_Is401WithAnEmptyBody()
    {
        await using var rig = await ApiRig.StartAsync(db, nats);
        var path = Url(Guid.NewGuid());

        var responses = new List<ApiResponse> { await rig.GetAsync(null, path), await rig.GetAsync(null, "/activities/load") };
        foreach (var audience in new[] { ApiAudiences.Activities, ApiAudiences.Ingestion, ApiAudiences.Identity })
        {
            responses.Add(await rig.SendAsync(Guid.NewGuid(), HttpMethod.Get, path, audience: audience));
        }

        Assert.All(responses, r =>
        {
            Assert.Equal(401, r.Code);
            Assert.Equal(string.Empty, r.Body);
        });
    }

    [Fact]
    public async Task TheNewRoute_DoesNotCaptureTheMetricsRoute_AndViceVersa()
    {
        var user = Guid.NewGuid();
        var a = await SeedAsync(user, 55);
        await using var rig = await ApiRig.StartAsync(db, nats);

        var metrics = await rig.GetAsync(user, $"/activities/{a}/metrics");
        var batch = await rig.GetAsync(user, Url(a));

        Assert.Equal(200, metrics.Code);
        Assert.Equal(a, metrics.Json.Prop("activityId").GetGuid());
        Assert.Equal(55, metrics.Json.Prop("load").Num("tss"), 6);
        Assert.Equal(200, batch.Code);
        Assert.Equal(JsonValueKind.Array, batch.Json.ValueKind);

        // Altri percorsi e metodi vicini restano 404 con il token (e 401 senza).
        foreach (var (method, path) in new[]
        {
            (HttpMethod.Post, Url(a)),
            (HttpMethod.Delete, Url(a)),
            (HttpMethod.Get, $"/activities/load/metrics?ids={a}"),
            (HttpMethod.Get, $"/activities/{a}"),
        })
        {
            var withToken = await rig.SendAsync(user, method, path);
            Assert.Equal(404, withToken.Code);
            Assert.Equal(401, (await rig.SendAsync(null, method, path)).Code);
        }
    }

    [Fact]
    public async Task TheLogs_NeverContainTheIdsOrTheUserId()
    {
        var logs = new CapturingLoggerProvider();
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        var aliceActivity = await SeedAsync(alice, 50);
        var bobActivity = await SeedAsync(bob, 80);
        var unknown = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats, logs: logs, traceLogs: true);

        var good = await rig.GetAsync(alice, Url(aliceActivity, bobActivity, unknown));
        var bad = await rig.GetAsync(alice, $"/activities/load?ids={aliceActivity},zqxbadid");

        Assert.Equal(200, good.Code);
        Assert.Equal(400, bad.Code);
        var messages = logs.Messages.ToArray();
        Assert.Contains(messages, m => m.Contains("DbCommand", StringComparison.Ordinal));   // la cattura funziona: la query e' nel log
        var all = string.Join('\n', messages);
        foreach (var secret in new[] { aliceActivity, bobActivity, unknown, alice, bob }.SelectMany(g => new[] { g.ToString(), g.ToString("N") }).Append("zqxbadid"))
        {
            Assert.DoesNotContain(secret, all, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task OpenApi_DocumentsTheOperation_WithTheSiblingsErrorCodes()
    {
        await using var rig = await ApiRig.StartAsync(db, nats);
        var root = JsonDocument.Parse(await rig.Http.GetStringAsync("/openapi/v1.json")).RootElement;

        var operation = root.GetProperty("paths").GetProperty("/activities/load").GetProperty("get");
        Assert.Equal("GetActivityLoadBatch", operation.GetProperty("operationId").GetString());
        Assert.False(string.IsNullOrWhiteSpace(operation.GetProperty("summary").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(operation.GetProperty("description").GetString()));
        Assert.NotEmpty(operation.GetProperty("tags").EnumerateArray());
        var responses = operation.GetProperty("responses");
        foreach (var status in new[] { "200", "400", "401", "500" })
        {
            Assert.True(responses.TryGetProperty(status, out _), $"manca la risposta {status}");
        }

        Assert.Contains("ProblemDetails", responses.GetProperty("400").GetRawText());
        Assert.Contains("ProblemDetails", responses.GetProperty("500").GetRawText());
        var ids = operation.GetProperty("parameters").EnumerateArray().Single();
        Assert.Equal(("ids", "query", "string"), (ids.GetProperty("name").GetString(), ids.GetProperty("in").GetString(), ids.GetProperty("schema").GetProperty("type").GetString()));
        Assert.True(ids.GetProperty("required").GetBoolean());

        // Risposta: un array di voci con tutti i campi obbligatori.
        var ok = responses.GetProperty("200").GetRawText();
        Assert.Contains("\"array\"", ok, StringComparison.Ordinal);
        Assert.Contains("#/components/schemas/ActivityLoadBatchEntry", ok, StringComparison.Ordinal);
        var entry = root.GetProperty("components").GetProperty("schemas").GetProperty("ActivityLoadBatchEntry");
        Assert.Equal(["activityId", "method", "tss"], entry.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["activityId", "method", "tss"], entry.GetProperty("required").EnumerateArray().Select(r => r.GetString()!).Order(StringComparer.Ordinal));
        Assert.Equal("uuid", entry.GetProperty("properties").GetProperty("activityId").GetProperty("format").GetString());

        // L'operazione esistente e' ancora presente accanto alla nuova.
        Assert.True(root.GetProperty("paths").TryGetProperty("/activities/{activityId}/metrics", out _));
    }

    private static void AssertInvalidQuery(ApiResponse response, string? echoed = null)
    {
        Assert.Equal(400, response.Code);
        Assert.Equal("application/problem+json", response.ContentType);
        Assert.Equal("invalid-query", response.ProblemCode);
        Assert.Contains("'ids'", response.Json.GetProperty("detail").GetString(), StringComparison.Ordinal);
        if (echoed is not null)
        {
            Assert.DoesNotContain(echoed, response.Body, StringComparison.Ordinal);   // mai il valore ricevuto
        }
    }
}
