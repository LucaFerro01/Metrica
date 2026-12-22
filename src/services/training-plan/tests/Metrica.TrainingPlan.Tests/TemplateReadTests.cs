using System.Text.Json;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Lettura di un template con i dati risolti (REQ-003, REQ-004, REQ-007; AC-001, AC-002, AC-003): target risolti con soglie e zone di
/// <c>analytics</c> (client di produzione vero, token inoltrato), origine e motivo di non risoluzione, durata, distanza, carico e metodo per
/// step e per template, con <c>partial</c> e motivi. Se analytics non risponde la lettura resta 200 con le sole durate e distanze.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Templates")]
public sealed class TemplateReadTests(TimescaleFixture db)
{
    private const double Tolerance = 1e-9;

    private static JsonElement StepAt(JsonElement read, string path) =>
        read.GetProperty("resolved").GetProperty("segments").EnumerateArray()
            .SelectMany(s => s.GetProperty("steps").EnumerateArray())
            .Single(s => s.GetProperty("path").GetString() == path);

    private async Task<(TemplateRig Rig, Guid User, JsonElement Read, ApiReply Reply)> ReadAsync(string body, FakeAnalytics? analytics)
    {
        var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var created = await rig.CreateAsync(user, body);
        var reply = await rig.GetAsync(user, $"/templates/{created.Id}");
        Assert.Equal(200, reply.Code);
        return (rig, user, reply.Json, reply);
    }

    // ---------- AC-001 ----------

    [Fact]
    public async Task Ac001_ReadReturnsTheStructure_45Minutes_AndTheHandComputedLoad()
    {
        var (rig, _, read, reply) = await ReadAsync(TemplateSamples.Ac001(), SyntheticAnalytics.Full());
        await using var scope = rig;

        Assert.Equal("\"1\"", reply.ETag);
        Assert.True(read.GetProperty("analytics").GetProperty("available").GetBoolean());
        Assert.Equal(JsonValueKind.Null, read.GetProperty("analytics").GetProperty("reason").ValueKind);
        var totals = read.GetProperty("resolved").GetProperty("totals");
        Assert.Equal(2700, totals.GetProperty("durationSeconds").GetDouble(), Tolerance);   // 45 minuti
        Assert.False(totals.GetProperty("durationPartial").GetBoolean());
        // Zona 4 = 200-250 s/km = 5,0-4,0 m/s; soglia 4,0 m/s: lavoro IF 1,125, recupero IF 0,625, riscaldamento e defaticamento IF 0,75.
        var expected = 2 * 9.375 + 5 * (6.328125 + 1.3020833333333333);
        Assert.Equal(56.90104166666667, expected, 9);
        Assert.Equal(expected, totals.GetProperty("loadTss").GetDouble(), Tolerance);
        Assert.False(totals.GetProperty("loadPartial").GetBoolean());
        Assert.Equal(["pace-run-rtss"], totals.GetProperty("loadMethods").EnumerateArray().Select(m => m.GetString()));
        Assert.Equal(1800 + 5 * (180 * 4.5 + 120 * 2.5) + 1800, totals.GetProperty("distanceMeters").GetDouble(), Tolerance);
        Assert.False(totals.GetProperty("distancePartial").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(totals.GetProperty("loadMethodNote").GetString()));

        var work = StepAt(read, "nodes[1].children[0]");
        Assert.Equal("work", work.GetProperty("kind").GetString());
        Assert.Equal(5, work.GetProperty("repetitions").GetInt64());
        Assert.Equal("resolved", work.GetProperty("status").GetString());
        Assert.Equal("relative", work.GetProperty("origin").GetString());
        Assert.Equal("zone", work.GetProperty("basis").GetString());
        var target = work.GetProperty("target");
        Assert.Equal("s/km", target.GetProperty("unit").GetString());
        Assert.Equal(200, target.GetProperty("min").GetDouble());
        Assert.Equal(250, target.GetProperty("max").GetDouble());
        Assert.Equal(180, work.GetProperty("durationSeconds").GetDouble());
        Assert.Equal(180 * 4.5, work.GetProperty("distanceMeters").GetDouble(), Tolerance);
        var load = work.GetProperty("load");
        Assert.Equal(6.328125, load.GetProperty("tss").GetDouble(), Tolerance);
        Assert.Equal(5 * 6.328125, load.GetProperty("totalTss").GetDouble(), Tolerance);
        Assert.Equal(1.125, load.GetProperty("intensityFactor").GetDouble(), Tolerance);
        Assert.Equal("pace-run-rtss", load.GetProperty("method").GetString());

        var recovery = StepAt(read, "nodes[1].children[1]");
        Assert.Equal("absolute", recovery.GetProperty("origin").GetString());
        Assert.Equal("m/s", recovery.GetProperty("target").GetProperty("unit").GetString());
        Assert.Equal(1.30208333333333333, recovery.GetProperty("load").GetProperty("tss").GetDouble(), 9);

        // Il documento restituito e' quello salvato, non quello risolto.
        Assert.Equal(3, read.GetProperty("document").GetProperty("nodes").GetArrayLength());
        Assert.False(read.GetProperty("document").GetProperty("nodes")[1].GetProperty("children")[0].TryGetProperty("target", out _));
    }

    [Fact]
    public async Task TheClientGoesThroughTheRealAnalyticsClient_ForwardingTheUsersToken_ToProfileAndZonesOnly()
    {
        var analytics = SyntheticAnalytics.Full();
        var (rig, _, _, _) = await ReadAsync(TemplateSamples.Ac001(), analytics);
        await using var scope = rig;

        Assert.Equal(["/profile", "/zones"], analytics.Requests.Select(r => r.Path).Order(StringComparer.Ordinal));
        Assert.All(analytics.Requests, r =>
        {
            Assert.Equal("Bearer " + rig.LastToken, r.Header("Authorization"));
            Assert.Null(r.Header("Cookie"));
            Assert.Equal(string.Empty, r.RawQuery);
        });
    }

    // ---------- AC-002 ----------

    [Fact]
    public async Task Ac002_TheRelativeTargetWins_AndTheResponseSaysItComesFromTheThreshold()
    {
        var (rig, _, read, _) = await ReadAsync(TemplateSamples.Body("Bici", "ride", TemplateSamples.RideDocument), SyntheticAnalytics.Full());
        await using var scope = rig;

        var step = StepAt(read, "nodes[1]");
        Assert.Equal("relative", step.GetProperty("origin").GetString());
        Assert.Equal("percentOfThreshold", step.GetProperty("basis").GetString());
        var target = step.GetProperty("target");
        Assert.Equal("watt", target.GetProperty("unit").GetString());
        Assert.Equal(237.5, target.GetProperty("min").GetDouble(), Tolerance);   // 95% di 250 W, non l'intervallo assoluto 200-210
        Assert.Equal(237.5, target.GetProperty("max").GetDouble(), Tolerance);
        var warmup = StepAt(read, "nodes[0]");
        Assert.Equal("zone", warmup.GetProperty("basis").GetString());
        Assert.Equal(150, warmup.GetProperty("target").GetProperty("min").GetDouble());
        Assert.Equal(200, warmup.GetProperty("target").GetProperty("max").GetDouble());
        // Carico da potenza: 600 s a 175/250 + 1200 s a 237,5/250.
        var expected = 600.0 / 3600 * 0.7 * 0.7 * 100 + 1200.0 / 3600 * 0.95 * 0.95 * 100;
        Assert.Equal(expected, read.GetProperty("resolved").GetProperty("totals").GetProperty("loadTss").GetDouble(), 9);
    }

    [Fact]
    public async Task Ac002_WhenTheThresholdIsUnknown_TheAbsoluteTargetIsUsed_AndTheReasonOfTheRelativeIsDeclared()
    {
        var (rig, _, read, _) = await ReadAsync(TemplateSamples.Body("Bici", "ride", TemplateSamples.RideDocument), SyntheticAnalytics.NoThresholds());
        await using var scope = rig;

        var step = StepAt(read, "nodes[1]");
        Assert.Equal("absolute", step.GetProperty("origin").GetString());
        Assert.Equal("resolved", step.GetProperty("status").GetString());
        Assert.Equal(200, step.GetProperty("target").GetProperty("min").GetDouble());
        Assert.Equal(210, step.GetProperty("target").GetProperty("max").GetDouble());
        Assert.Equal("missing-threshold", step.GetProperty("relativeUnresolvedReason").GetString());
        Assert.Equal(JsonValueKind.Null, step.GetProperty("basis").ValueKind);
    }

    // ---------- AC-003 ----------

    [Fact]
    public async Task Ac003_MissingThreshold_TheStepIsUnresolvedWithTheReason_DurationIsKnown_LoadIsNotComputable()
    {
        var (rig, _, read, _) = await ReadAsync(TemplateSamples.Body("Senza soglia", "run", TemplateSamples.RelativeOnlyDocument), SyntheticAnalytics.NoThresholds());
        await using var scope = rig;

        var step = StepAt(read, "nodes[0]");
        Assert.Equal("unresolved", step.GetProperty("status").GetString());
        Assert.Equal("missing-threshold", step.GetProperty("unresolvedReason").GetString());
        Assert.Equal("none", step.GetProperty("origin").GetString());
        Assert.Equal(JsonValueKind.Null, step.GetProperty("target").ValueKind);
        Assert.Equal(600, step.GetProperty("durationSeconds").GetDouble());
        Assert.Equal(JsonValueKind.Null, step.GetProperty("load").GetProperty("tss").ValueKind);
        Assert.Equal("missing-threshold", step.GetProperty("load").GetProperty("omissionReason").GetString());

        var totals = read.GetProperty("resolved").GetProperty("totals");
        Assert.Equal(600, totals.GetProperty("durationSeconds").GetDouble());
        Assert.False(totals.GetProperty("durationPartial").GetBoolean());
        Assert.Equal(JsonValueKind.Null, totals.GetProperty("loadTss").ValueKind);
        Assert.True(totals.GetProperty("loadPartial").GetBoolean());
        var reason = Assert.Single(totals.GetProperty("loadPartialReasons").EnumerateArray());
        Assert.Equal("nodes[0]", reason.GetProperty("path").GetString());
        Assert.Equal("missing-threshold", reason.GetProperty("reason").GetString());
        Assert.True(totals.GetProperty("distancePartial").GetBoolean());   // distanza non ricavabile senza velocita'
        Assert.True(read.GetProperty("analytics").GetProperty("available").GetBoolean());   // analytics ha risposto: le soglie semplicemente mancano
    }

    // ---------- analytics non disponibile ----------

    [Fact]
    public async Task WhenAnalyticsIsUnavailable_TheReadIs200_WithDurationsAndDistancesOnly_AndTheReason()
    {
        var (rig, _, read, reply) = await ReadAsync(TemplateSamples.Ac001(), analytics: null);   // porta chiusa
        await using var scope = rig;

        Assert.Equal(200, reply.Code);
        var status = read.GetProperty("analytics");
        Assert.False(status.GetProperty("available").GetBoolean());
        Assert.Equal("network", status.GetProperty("reason").GetString());
        var totals = read.GetProperty("resolved").GetProperty("totals");
        Assert.Equal(2700, totals.GetProperty("durationSeconds").GetDouble(), Tolerance);
        Assert.Equal(JsonValueKind.Null, totals.GetProperty("loadTss").ValueKind);
        Assert.True(totals.GetProperty("loadPartial").GetBoolean());
        // Lo step di zona non ha zone: non risolto, ma durata e struttura ci sono. Gli step assoluti restano risolti.
        Assert.Equal("unresolved", StepAt(read, "nodes[1].children[0]").GetProperty("status").GetString());
        Assert.Equal("resolved", StepAt(read, "nodes[0]").GetProperty("status").GetString());
        Assert.Equal(3, read.GetProperty("document").GetProperty("nodes").GetArrayLength());
    }

    [Theory]
    [InlineData(500, "server-error")]
    [InlineData(401, "unauthorized")]
    [InlineData(404, "not-found")]
    public async Task WhenAnalyticsAnswersAnError_TheReadStays200_WithTheStableReason(int status, string reason)
    {
        var (rig, _, read, reply) = await ReadAsync(TemplateSamples.Ac001(), FakeAnalytics.Status(status));
        await using var scope = rig;

        Assert.Equal(200, reply.Code);
        Assert.False(read.GetProperty("analytics").GetProperty("available").GetBoolean());
        Assert.Equal(reason, read.GetProperty("analytics").GetProperty("reason").GetString());
        Assert.Equal(2700, read.GetProperty("resolved").GetProperty("totals").GetProperty("durationSeconds").GetDouble(), Tolerance);
    }

    [Fact]
    public async Task WhenOnlyTheZonesFail_TheThresholdsAreStillUsed_AndTheReadDeclaresAnalyticsUnavailable()
    {
        await using var analytics = SyntheticAnalytics.WithData(SyntheticAnalytics.FullProfile, "{not json");
        var (rig, _, read, _) = await ReadAsync(TemplateSamples.Body("Bici", "ride", TemplateSamples.RideDocument), analytics);
        await using var scope = rig;

        Assert.False(read.GetProperty("analytics").GetProperty("available").GetBoolean());
        Assert.Equal("invalid-response", read.GetProperty("analytics").GetProperty("reason").GetString());
        var step = StepAt(read, "nodes[1]");
        Assert.Equal("relative", step.GetProperty("origin").GetString());   // la soglia FTP c'e': il 95% si risolve senza le zone
        Assert.Equal(237.5, step.GetProperty("target").GetProperty("min").GetDouble(), Tolerance);
        Assert.Equal("unresolved", StepAt(read, "nodes[0]").GetProperty("status").GetString());   // la zona 2 no
    }

    // ---------- documento salvato non leggibile ----------

    [Fact]
    public async Task AStoredDocumentThatCannotBeRead_Is500Problem_WithoutLeakingData_OnGetAndList()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        var id = Guid.NewGuid();
        await TrainingPlanSql.InsertTemplateAsync(db, id, user);   // documento {}: non e' un documento di allenamento

        var get = await rig.GetAsync(user, $"/templates/{id}");
        var list = await rig.GetAsync(user, "/templates");

        foreach (var reply in new[] { get, list })
        {
            Assert.Equal(500, reply.Code);
            Assert.Equal("application/problem+json", reply.ContentType);
            Assert.Equal("stored-document-invalid", reply.ProblemCode);
            Assert.DoesNotContain("sintetico", reply.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(user.ToString(), reply.Body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("{}", reply.Body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AStoredDocumentWithAnUnknownField_Is500_NotReturnedBlindly()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var id = Guid.NewGuid();
        await TrainingPlanSql.ExecuteAsync(
            db,
            """
            INSERT INTO training_plan.workout_templates (id, user_id, name, sport, document, schema_version, version, created_at, updated_at)
            VALUES (@id, @u, 'x', 'run', '{"schemaVersion":1,"sport":"run","nodes":[],"secret":"leak"}'::jsonb, 1, 1, now(), now())
            """,
            ("id", id), ("u", user));

        var get = await rig.GetAsync(user, $"/templates/{id}");

        Assert.Equal(500, get.Code);
        Assert.DoesNotContain("leak", get.Body, StringComparison.Ordinal);
    }

    // ---------- riservatezza nei log ----------

    [Fact]
    public async Task NoLogCarriesThresholds_TheUserId_TheToken_OrTemplateTexts()
    {
        var logs = new CapturingLogs();
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.WithData(
            SyntheticAnalytics.Profile("""{"kind":"ftp","unit":"W","inForce":{"id":"11111111-1111-1111-1111-111111111111","kind":"ftp","validFrom":"2026-01-01","valueNumber":287.6543,"valueText":null},"history":[]}"""),
            SyntheticAnalytics.EmptyZones), logs, traceLogs: true);
        var user = Guid.NewGuid();
        var created = await rig.CreateAsync(user, TemplateSamples.Body("Nome-sentinella-77", "ride", TemplateSamples.RideDocument, "descrizione-sentinella-88"));
        await rig.GetAsync(user, $"/templates/{created.Id}");
        await rig.GetAsync(user, "/templates");
        await rig.PutAsync(user, created.Id, TemplateSamples.Body("Nome-sentinella-99", "ride", TemplateSamples.RideDocument), created.ETag);
        await rig.PostAsync(user, "{ not json");
        await rig.DeleteAsync(user, created.Id, "\"2\"");

        var all = string.Join("\n", logs.Entries);
        Assert.Contains("DbCommand", all, StringComparison.Ordinal);   // i log di EF ci sono: la loro assenza di dati non e' casuale
        foreach (var secret in new[] { "287.6543", user.ToString(), user.ToString("N"), rig.LastToken!, "Nome-sentinella", "descrizione-sentinella" })
        {
            Assert.DoesNotContain(secret, all, StringComparison.OrdinalIgnoreCase);
        }
    }
}
