using System.Text.Json;
using Metrica.Contracts;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// API di scrittura e lettura dei piani (REQ-013..REQ-018, REQ-039, REQ-042, REQ-043; AC-008, AC-009, AC-010, AC-022, AC-023): creazione, lettura, sostituzione e
/// cancellazione con ETag e <c>If-Match</c>, errori di coerenza per campo, avvisi, colonne derivate dal documento, isolamento per utente, limite di 50 piani e
/// concorrenza. Host reale, database reale, token firmati di prova.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Plans")]
public sealed class PlanEndpointsTests(TimescaleFixture db)
{
    private const string Start = "2026-10-05";

    // ---------- creazione e lettura (AC-008) ----------

    [Fact]
    public async Task Create_AValidPlan_Returns201_WithLocationETag_Hierarchy_AndNoWarnings()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var reply = await rig.PostPlanAsync(user, PlanSamples.Body("  Mezza in 16 settimane  ", "run", PlanSamples.Valid16(Start)));

        Assert.Equal(201, reply.Code);
        Assert.Equal("application/json", reply.ContentType);
        Assert.Equal("\"1\"", reply.ETag);
        Assert.Equal($"/plans/{reply.Id}", reply.Location);
        var json = reply.Json;
        Assert.Equal("Mezza in 16 settimane", json.GetProperty("name").GetString());
        Assert.Equal("run", json.GetProperty("sport").GetString());
        Assert.Equal(1, json.GetProperty("version").GetInt32());
        Assert.Equal(1, json.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(0, json.GetProperty("warnings").GetArrayLength());

        // La gerarchia macrociclo -> mesocicli -> microcicli con il carico per settimana.
        var mesocycles = reply.Doc().GetProperty("mesocycles").EnumerateArray().ToList();
        Assert.Equal(["base", "build", "build", "peak", "taper"], mesocycles.Select(m => m.GetProperty("phase").GetString()));
        Assert.Equal(16, mesocycles.Sum(m => m.GetProperty("microcycles").GetArrayLength()));
        Assert.Equal(300, mesocycles[0].GetProperty("microcycles")[0].GetProperty("targetTss").GetDouble());
        Assert.Equal(14, mesocycles[4].GetProperty("taperDays").GetInt32());

        var read = await rig.GetPlanAsync(user, reply.Id);
        Assert.Equal(200, read.Code);
        Assert.Equal("\"1\"", read.ETag);
        Assert.Equal(TemplateSamples.Normalize(reply.Doc()), TemplateSamples.Normalize(read.Doc()));
        Assert.Equal(json.GetProperty("createdAt").GetString(), read.Json.GetProperty("createdAt").GetString());
    }

    [Fact]
    public async Task TheDerivedColumns_AlwaysEqualTheDocument_AfterPostAndPut()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var created = await rig.CreatePlanAsync(user, PlanSamples.Body("Piano", "run", PlanSamples.Valid16(Start, goalName: "  Gara uno  ")));
        var goal1 = DateOnly.Parse(Start).AddDays(111).ToString("yyyy-MM-dd");
        Assert.Equal("Gara uno", created.Json.GetProperty("goalName").GetString());
        Assert.Equal(goal1, created.Json.GetProperty("goalDate").GetString());
        Assert.Equal(Start, created.Json.GetProperty("startDate").GetString());
        Assert.Equal("Gara uno", await PlanSql.TextAsync(db, created.Id, "goal_name"));
        Assert.Equal(goal1, await PlanSql.TextAsync(db, created.Id, "goal_date"));
        Assert.Equal(Start, await PlanSql.TextAsync(db, created.Id, "start_date"));
        Assert.Equal("Gara uno", await PlanSql.TextAsync(db, created.Id, "document->'goal'->>'name'"));
        Assert.Equal(Start, await PlanSql.TextAsync(db, created.Id, "document->>'startDate'"));

        // La sostituzione ricalcola le colonne: un altro obiettivo e un'altra data di inizio.
        var put = await rig.PutPlanAsync(user, created.Id, PlanSamples.Body("Piano 2", "run", PlanSamples.Valid16("2026-11-02", goalName: "Gara due")), created.ETag);
        Assert.Equal(200, put.Code);
        Assert.Equal("Gara due", await PlanSql.TextAsync(db, created.Id, "goal_name"));
        Assert.Equal("2027-02-21", await PlanSql.TextAsync(db, created.Id, "goal_date"));
        Assert.Equal("2026-11-02", await PlanSql.TextAsync(db, created.Id, "start_date"));
        Assert.Equal("2026-11-02", await PlanSql.TextAsync(db, created.Id, "document->>'startDate'"));

        // Senza obiettivo e senza data di inizio le colonne sono vuote, come il documento.
        var bare = PlanSamples.Document("run", [PlanSamples.Meso("base", [PlanSamples.Micro(100), PlanSamples.Micro(110)])]);
        var cleared = await rig.PutPlanAsync(user, created.Id, PlanSamples.Body("Piano 3", "run", bare), put.ETag);
        Assert.Equal(200, cleared.Code);
        Assert.Null(await PlanSql.TextAsync(db, created.Id, "goal_name"));
        Assert.Null(await PlanSql.TextAsync(db, created.Id, "goal_date"));
        Assert.Null(await PlanSql.TextAsync(db, created.Id, "start_date"));
        Assert.Equal(JsonValueKind.Null, (await rig.GetPlanAsync(user, created.Id)).Json.GetProperty("startDate").ValueKind);
    }

    [Fact]
    public async Task APlanWithAGoalDateAndNoStartDate_IsAccepted_AnchoredToTheRace()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var created = await rig.PostPlanAsync(user, PlanSamples.Body("Ancorato", "run", PlanSamples.Valid16(goalDate: "2027-02-14")));

        Assert.Equal(201, created.Code);
        Assert.Equal(JsonValueKind.Null, created.Json.GetProperty("startDate").ValueKind);
        Assert.Null(await PlanSql.TextAsync(db, created.Id, "start_date"));
        Assert.Equal("2027-02-14", await PlanSql.TextAsync(db, created.Id, "goal_date"));
    }

    // ---------- coerenza (AC-009) ----------

    [Fact]
    public async Task AGapOfOneWeekBetweenTwoMesocycles_IsRejected_WithTheExactCoherenceError()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var document = PlanSamples.Document(
            "run",
            [
                PlanSamples.Meso("base", [PlanSamples.Micro(300), PlanSamples.Micro(310), PlanSamples.Micro(320)]),
                PlanSamples.Meso("build", [PlanSamples.Micro(330), PlanSamples.Micro(340)], startWeek: 5),   // la settimana 4 manca
            ]);

        var reply = await rig.PostPlanAsync(user, PlanSamples.Body("Con un buco", "run", document));

        Assert.Equal(400, reply.Code);
        Assert.Equal("application/problem+json", reply.ContentType);
        Assert.Equal("validation-failed", reply.ProblemCode);
        Assert.Equal(["document.mesocycles[1].startWeek=gap"], reply.FieldErrors);
        Assert.Equal(0, await PlanSql.CountPlansAsync(db, user));
    }

    [Fact]
    public async Task AnOverlapBetweenMesocycles_AndATaperThatDoesNotEndAtTheRace_AreRejected_WithTheExactErrors()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var overlap = PlanSamples.Document(
            "run",
            [
                PlanSamples.Meso("base", [PlanSamples.Micro(300), PlanSamples.Micro(310), PlanSamples.Micro(320)]),
                PlanSamples.Meso("build", [PlanSamples.Micro(330), PlanSamples.Micro(340)], startWeek: 3),
            ]);
        var taper = PlanSamples.Valid16(Start, goalDate: DateOnly.Parse(Start).AddDays(110).ToString("yyyy-MM-dd"));   // un giorno prima della fine del taper

        var first = await rig.PostPlanAsync(user, PlanSamples.Body("Sovrapposto", "run", overlap));
        var second = await rig.PostPlanAsync(user, PlanSamples.Body("Taper sbagliato", "run", taper));

        Assert.Equal(400, first.Code);
        Assert.Equal(["document.mesocycles[1].startWeek=overlap"], first.FieldErrors);
        Assert.Equal(400, second.Code);
        Assert.Equal(["document.goal.date=taper-not-at-race"], second.FieldErrors);
        Assert.Equal(0, await PlanSql.CountPlansAsync(db, user));
    }

    [Fact]
    public async Task EveryFieldError_IsReportedWithItsPath_AndNeverEchoesTheReceivedValue()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var document = PlanSamples.Document(
            "ride",
            [
                PlanSamples.Meso("base", [PlanSamples.Micro(null), PlanSamples.Micro(100)]),         // la prima settimana non ha un carico obiettivo
                PlanSamples.Meso("peak", [PlanSamples.Micro(5000), PlanSamples.Micro(100, 200)]),     // TSS e ore oltre il massimo
            ]);

        var reply = await rig.PostPlanAsync(user, PlanSamples.Body("Segreto-ABC", "ride", document));

        Assert.Equal(400, reply.Code);
        Assert.Equal(
            [
                "document.mesocycles[0].microcycles[0]=required",
                "document.mesocycles[1].microcycles[0].targetTss=out-of-range",
                "document.mesocycles[1].microcycles[1].targetHours=out-of-range",
            ],
            reply.FieldErrors);
        Assert.DoesNotContain("Segreto-ABC", reply.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("5000", reply.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TopLevelErrors_UseTheTemplateCodes_AndTheSportMustMatchTheDocument()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var small = PlanSamples.Small(Guid.NewGuid().ToString(), Guid.NewGuid().ToString());

        var cases = new (string Body, string[] Errors)[]
        {
            ("{}", ["name=required", "sport=required", "document=required"]),
            (PlanSamples.Body("A", "run", small).Replace("\"sport\":\"run\",\"document\"", "\"sport\":\"swim\",\"document\""), ["sport=sport-mismatch"]),
            (PlanSamples.Body("A", "bike", small), ["sport=unknown-value"]),
            ("""{"name":"A","sport":"run","document":[1]}""", ["document=invalid-type"]),
            ("""{"name":"A","sport":"run","document":{"schemaVersion":1,"sport":"run","mesocycles":[],"extra":1}}""", ["document=invalid-document"]),
            ("""{"name":"A","sport":"run","document":{"schemaVersion":1,"sport":"run","mesocycles":[]}}""", ["document.mesocycles=required"]),
            ("""{"name":"A","sport":"run","document":{"schemaVersion":2,"sport":"run","mesocycles":[{"phase":"peak","microcycles":[{"targetTss":1,"workouts":[]}]}]}}""", ["document.schemaVersion=out-of-range"]),
            (PlanSamples.Body("A", "run", small).Replace("\"name\":\"A\"", "\"name\":\"A\",\"extra\":1"), ["body=unknown-field"]),
            (PlanSamples.Body(new string('x', 121), "run", small), ["name=out-of-range"]),
            ("""{"name":3,"sport":4,"document":{}}""", ["name=invalid-type", "sport=invalid-type", "document=invalid-document"]),
        };

        foreach (var (body, errors) in cases)
        {
            var reply = await rig.PostPlanAsync(user, body);
            Assert.True(reply.Code == 400, $"{body}: {reply.Code} {reply.Body}");
            Assert.Equal(errors, reply.FieldErrors);
        }

        Assert.Equal(0, await PlanSql.CountPlansAsync(db, user));
    }

    [Fact]
    public async Task DatesOutsideTheCalendar_AndAPlanThatWouldEndAfter2100_AreRejected()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        string Plan(string? start, string? goal) =>
            PlanSamples.Body("A", "run", PlanSamples.Document("run", [PlanSamples.Meso("base", [PlanSamples.Micro(100), PlanSamples.Micro(110)])], goal, null, null, start));

        var early = await rig.PostPlanAsync(user, Plan("1999-12-31", null));
        var late = await rig.PostPlanAsync(user, Plan("2100-12-31", null));       // la seconda settimana finisce nel 2101
        var goalLate = await rig.PostPlanAsync(user, Plan(null, "2101-01-01"));
        var ok = await rig.PostPlanAsync(user, Plan("2100-12-18", null));          // l'ultimo giorno e' il 2100-12-31

        Assert.Equal(["document.startDate=out-of-range"], early.FieldErrors);
        Assert.Equal(["document.startDate=out-of-range"], late.FieldErrors);
        Assert.Equal(["document.goal.date=out-of-range"], goalLate.FieldErrors);
        Assert.Equal(201, ok.Code);
    }

    // ---------- avvisi (AC-010) ----------

    [Fact]
    public async Task APlanWithLoadWarnings_IsSaved_AndTheResponseCarriesTheWarnings_DeclaredAsConventions()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var reply = await rig.PostPlanAsync(user, PlanSamples.Body("Con avvisi", "run", PlanSamples.WithWarnings()));

        Assert.Equal(201, reply.Code);
        var warnings = reply.Json.GetProperty("warnings").EnumerateArray()
            .Select(w => $"{w.GetProperty("code").GetString()}@{w.GetProperty("location").GetString()}").Order(StringComparer.Ordinal).ToList();
        Assert.Equal(
            [
                "goal-date-past@goal.date",
                "load-increase-over-10-percent@mesocycles[0].microcycles[1]",
                "no-recovery-week-over-4@mesocycles[0].microcycles[4]",
                "taper-shorter-than-7-days@mesocycles[1]",
            ],
            warnings);
        foreach (var warning in reply.Json.GetProperty("warnings").EnumerateArray())
        {
            Assert.Contains("convenzione", warning.GetProperty("message").GetString(), StringComparison.Ordinal);
            Assert.Contains("non soglia di sicurezza", warning.GetProperty("message").GetString(), StringComparison.Ordinal);
        }

        // Gli avvisi sono anche nella lettura del piano e, con la data corrente che passa, la gara futura non da' piu' l'avviso di gara passata.
        var read = await rig.GetPlanAsync(user, reply.Id);
        Assert.Equal(4, read.Json.GetProperty("warnings").GetArrayLength());
        Assert.Equal(1L, await PlanSql.CountPlansAsync(db, user));
        var future = await rig.PostPlanAsync(user, PlanSamples.Body("Gara futura", "run", PlanSamples.WithWarnings("2026-10-05", "2026-11-22")));
        Assert.Equal(201, future.Code);
        Assert.DoesNotContain(future.Json.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("code").GetString() == "goal-date-past");
    }

    // ---------- sostituzione, cancellazione, If-Match ----------

    [Fact]
    public async Task Put_ReplacesThePlan_WithANewETag_AndStaleOrMissingOrMalformedIfMatchAreRejected()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreatePlanAsync(user, PlanSamples.Body("Prima", "run", PlanSamples.Valid16(Start)));
        var body = PlanSamples.Body("Seconda", "run", PlanSamples.Valid16(Start));

        var put = await rig.PutPlanAsync(user, created.Id, body, created.ETag);
        Assert.Equal(200, put.Code);
        Assert.Equal("\"2\"", put.ETag);
        Assert.Equal(2, put.Json.GetProperty("version").GetInt32());
        Assert.Equal("Seconda", (await rig.GetPlanAsync(user, created.Id)).Json.GetProperty("name").GetString());

        var stale = await rig.PutPlanAsync(user, created.Id, body, created.ETag);
        Assert.Equal(409, stale.Code);
        Assert.Equal("version-conflict", stale.ProblemCode);

        var missing = await rig.PutPlanAsync(user, created.Id, body, null);
        Assert.Equal(428, missing.Code);
        Assert.Equal("precondition-required", missing.ProblemCode);

        foreach (var malformed in new[] { "*", "W/\"2\"", "2", "\"02\"", "\"2\", \"3\"", "\"abc\"", "\"-1\"" })
        {
            var reply = await rig.PutPlanAsync(user, created.Id, body, malformed);
            Assert.True(reply.Code == 400, $"{malformed}: {reply.Code}");
            Assert.Equal("invalid-if-match", reply.ProblemCode);
        }

        // Un corpo non valido con un If-Match giusto non cambia nulla: la versione resta quella.
        var invalid = await rig.PutPlanAsync(user, created.Id, """{"name":""}""", put.ETag);
        Assert.Equal(400, invalid.Code);
        Assert.Equal("\"2\"", (await rig.GetPlanAsync(user, created.Id)).ETag);
    }

    [Fact]
    public async Task Delete_RequiresIfMatch_Returns204_AndTheNextReadIs404()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreatePlanAsync(user, PlanSamples.Body("Da cancellare", "run", PlanSamples.Valid16(Start)));

        Assert.Equal(428, (await rig.DeletePlanAsync(user, created.Id, null)).Code);
        Assert.Equal(400, (await rig.DeletePlanAsync(user, created.Id, "*")).Code);
        Assert.Equal(409, (await rig.DeletePlanAsync(user, created.Id, "\"7\"")).Code);
        Assert.Equal(200, (await rig.GetPlanAsync(user, created.Id)).Code);

        var deleted = await rig.DeletePlanAsync(user, created.Id, created.ETag);

        Assert.Equal(204, deleted.Code);
        Assert.Equal(string.Empty, deleted.Body);
        Assert.Equal(404, (await rig.GetPlanAsync(user, created.Id)).Code);
        Assert.Equal(404, (await rig.DeletePlanAsync(user, created.Id, created.ETag)).Code);
    }

    // ---------- elenco ----------

    [Fact]
    public async Task List_ReturnsOnlyTheUsersPlans_NewestFirst_WithTheSummaryFields()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var other = Guid.NewGuid();
        var first = await rig.CreatePlanAsync(user, PlanSamples.Body("Uno", "run", PlanSamples.Valid16(Start)));
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        var second = await rig.CreatePlanAsync(user, PlanSamples.Body("Due", "run", PlanSamples.Small(Guid.NewGuid().ToString(), Guid.NewGuid().ToString())));
        await rig.CreatePlanAsync(other, PlanSamples.Body("Altrui", "run", PlanSamples.Valid16(Start)));
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        var put = await rig.PutPlanAsync(user, first.Id, PlanSamples.Body("Uno bis", "run", PlanSamples.Valid16(Start)), first.ETag);
        Assert.Equal(200, put.Code);

        var list = await rig.ListPlansAsync(user);

        Assert.Equal(200, list.Code);
        Assert.Equal(50, list.Json.GetProperty("limit").GetInt32());
        var items = list.Json.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["Uno bis", "Due"], items.Select(i => i.GetProperty("name").GetString()));
        Assert.Equal([first.Id, second.Id], items.Select(i => i.GetProperty("id").GetGuid()));
        Assert.Equal(16, items[0].GetProperty("weeks").GetInt32());
        Assert.Equal(4, items[1].GetProperty("weeks").GetInt32());
        Assert.Equal(2, items[0].GetProperty("version").GetInt32());
        Assert.Equal(Start, items[0].GetProperty("startDate").GetString());
        Assert.Equal(DateOnly.Parse(Start).AddDays(111).ToString("yyyy-MM-dd"), items[0].GetProperty("goalDate").GetString());
        Assert.Equal("Mezza maratona sintetica", items[0].GetProperty("goalName").GetString());
        Assert.Equal("run", items[0].GetProperty("sport").GetString());
        Assert.False(items[0].TryGetProperty("document", out _));
        Assert.Empty((await rig.ListPlansAsync(Guid.NewGuid())).Json.GetProperty("items").EnumerateArray());
    }

    // ---------- testi: NUL e surrogate isolate (REQ-045 di qualita' dei dati) ----------

    [Fact]
    public async Task NulAndLoneSurrogates_InEveryString_AreRejectedWith400_NeverA500_AndNothingIsStored()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var template = Guid.NewGuid().ToString();
        string Doc(string goalName, string raceType, string mesoName, string templateId) =>
            $$"""
            {"schemaVersion":1,"sport":"run","goal":{"name":"{{goalName}}","raceType":"{{raceType}}"},"mesocycles":[
              {"phase":"base","name":"{{mesoName}}","microcycles":[{"targetTss":100,"workouts":[{"dayIndex":0,"templateId":"{{templateId}}"}]},{"targetTss":100,"workouts":[]}]}]}
            """;

        foreach (var bad in new[] { "\\u0000", "\\ud800", "\\udc00", "a\\u0000b" })
        {
            var cases = new (string Body, string Where)[]
            {
                ($$"""{"name":"{{bad}}","sport":"run","document":{{Doc("g", "r", "m", template)}}}""", "name"),
                ($$"""{"name":"n","sport":"run","document":{{Doc(bad, "r", "m", template)}}}""", "goal.name"),
                ($$"""{"name":"n","sport":"run","document":{{Doc("g", bad, "m", template)}}}""", "goal.raceType"),
                ($$"""{"name":"n","sport":"run","document":{{Doc("g", "r", bad, template)}}}""", "meso name"),
                ($$"""{"name":"n","sport":"run","document":{{Doc("g", "r", "m", bad)}}}""", "templateId"),
            };
            foreach (var (body, where) in cases)
            {
                var post = await rig.PostPlanAsync(user, body);
                Assert.True(post.Code == 400, $"{where} {bad}: {post.Code} {post.Body}");
                Assert.Equal("application/problem+json", post.ContentType);
            }
        }

        // Lo stesso vale per sostituzione, bozza e apply.
        var created = await rig.CreatePlanAsync(user, PlanSamples.Body("Buono", "run", PlanSamples.Valid16(Start)));
        var put = await rig.PutPlanAsync(user, created.Id, $$"""{"name":"\u0000","sport":"run","document":{{PlanSamples.Valid16(Start)}}}""", created.ETag);
        Assert.Equal(400, put.Code);
        var draft = await rig.DraftAsync(user, """{"raceName":"a\u0000b","raceDate":"2027-05-02","sport":"run","weeklyHours":6,"availableDays":["monday"]}""");
        Assert.Equal(400, draft.Code);
        Assert.Equal(["raceName=invalid-type"], draft.FieldErrors);
        var draftSurrogate = await rig.DraftAsync(user, """{"raceType":"\ud800","raceDate":"2027-05-02","sport":"run","weeklyHours":6,"availableDays":["\ud800"]}""");
        Assert.Equal(400, draftSurrogate.Code);
        var apply = await rig.ApplyRawAsync(user, created.Id, """{"startDate":"\u0000"}""", created.ETag);
        Assert.Equal(400, apply.Code);

        Assert.Equal(1L, await PlanSql.CountPlansAsync(db, user));
        Assert.Equal("Buono", (await rig.GetPlanAsync(user, created.Id)).Json.GetProperty("name").GetString());
    }

    [Fact]
    public async Task AnInvalidBody_IsInvalidBody400_ForEveryWriteVerb()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreatePlanAsync(user, PlanSamples.Body("Buono", "run", PlanSamples.Valid16(Start)));
        var tooBig = "{\"name\":\"" + new string('a', 300_000) + "\"}";
        var tooDeep = $$"""{"name":"a","sport":"run","document":{{new string('[', 100)}}{{new string(']', 100)}}}""";

        foreach (var body in new[] { "", "not json", "[1]", "\"text\"", "null", tooBig, tooDeep })
        {
            Assert.Equal("invalid-body", (await rig.PostPlanAsync(user, body)).ProblemCode);
            Assert.Equal("invalid-body", (await rig.PutPlanAsync(user, created.Id, body, created.ETag)).ProblemCode);
            Assert.Equal("invalid-body", (await rig.DraftAsync(user, body)).ProblemCode);
            Assert.Equal("invalid-body", (await rig.ApplyRawAsync(user, created.Id, body, created.ETag)).ProblemCode);
        }
    }

    // ---------- isolamento (REQ-039, AC-022) ----------

    [Fact]
    public async Task AnotherUsersPlan_IsA404_WithTheSameBytesAsAnUnknownId_ForEveryVerb_AndNothingChanges()
    {
        await using var analytics = SyntheticAnalytics.Full();
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var owner = Guid.NewGuid();
        var intruder = Guid.NewGuid();
        var created = await rig.CreatePlanAsync(owner, PlanSamples.Body("Riservato", "run", PlanSamples.Valid16(Start)));
        var unknown = Guid.NewGuid();
        var etag = created.ETag!;
        var body = PlanSamples.Body("Rubato", "run", PlanSamples.Valid16(Start));

        var pairs = new (ApiReply Other, ApiReply Missing)[]
        {
            (await rig.GetPlanAsync(intruder, created.Id), await rig.GetPlanAsync(intruder, unknown)),
            (await rig.PutPlanAsync(intruder, created.Id, body, etag), await rig.PutPlanAsync(intruder, unknown, body, etag)),
            (await rig.DeletePlanAsync(intruder, created.Id, etag), await rig.DeletePlanAsync(intruder, unknown, etag)),
            (await rig.ApplyAsync(intruder, created.Id, "2026-10-05", etag), await rig.ApplyAsync(intruder, unknown, "2026-10-05", etag)),
            (await rig.ComparisonAsync(intruder, created.Id), await rig.ComparisonAsync(intruder, unknown)),
        };

        foreach (var (other, missing) in pairs)
        {
            Assert.Equal(404, other.Code);
            Assert.Equal("plan-not-found", other.ProblemCode);
            Assert.Equal(missing.Stable, other.Stable);
        }

        Assert.DoesNotContain(created.Id.ToString(), (await rig.ListPlansAsync(intruder)).Body, StringComparison.Ordinal);
        var intact = await rig.GetPlanAsync(owner, created.Id);
        Assert.Equal("Riservato", intact.Json.GetProperty("name").GetString());
        Assert.Equal("\"1\"", intact.ETag);
        Assert.Equal(0L, await CalendarSql.CountEntriesAsync(db, owner));
    }

    [Fact]
    public async Task TheUserComesOnlyFromTheToken_NotFromTheBodyHeadersOrQuery()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var owner = Guid.NewGuid();
        var intruder = Guid.NewGuid();
        var created = await rig.CreatePlanAsync(owner, PlanSamples.Body("Riservato", "run", PlanSamples.Valid16(Start)));

        var spoofed = await rig.SendAsync(
            intruder, HttpMethod.Get, $"/plans/{created.Id}?userId={owner}", headers: [("X-User-Id", owner.ToString()), ("X-Metrica-User", owner.ToString())]);

        Assert.Equal(404, spoofed.Code);
        var body = await rig.PostPlanAsync(intruder, $$"""{"userId":"{{owner}}","name":"A","sport":"run","document":{{PlanSamples.Valid16(Start)}}}""");
        Assert.Equal(["body=unknown-field"], body.FieldErrors);
    }

    // ---------- limite di 50 piani (REQ-042, AC-023) ----------

    [Fact]
    public async Task At50Plans_APostIsRejectedWith409LimitExceeded_AfterADeleteItWorks_AndOtherUsersAreNotAffected()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var first = await rig.CreatePlanAsync(user, PlanSamples.Body("Primo", "run", PlanSamples.Valid16(Start)));
        await PlanSql.SeedManyAsync(db, user, 49);
        Assert.Equal(50L, await PlanSql.CountPlansAsync(db, user));

        var over = await rig.PostPlanAsync(user, PlanSamples.Body("Il 51", "run", PlanSamples.Valid16(Start)));

        Assert.Equal(409, over.Code);
        Assert.Equal("application/problem+json", over.ContentType);
        Assert.Equal("limit-exceeded", over.ProblemCode);
        Assert.DoesNotContain("51", over.Body, StringComparison.Ordinal);
        Assert.Equal(50L, await PlanSql.CountPlansAsync(db, user));

        // Gli altri utenti non risentono del limite; la sostituzione e la lettura restano possibili al limite.
        Assert.Equal(201, (await rig.PostPlanAsync(Guid.NewGuid(), PlanSamples.Body("Altrui", "run", PlanSamples.Valid16(Start)))).Code);
        Assert.Equal(200, (await rig.PutPlanAsync(user, first.Id, PlanSamples.Body("Primo bis", "run", PlanSamples.Valid16(Start)), first.ETag)).Code);

        Assert.Equal(204, (await rig.DeletePlanAsync(user, first.Id, "\"2\"")).Code);
        Assert.Equal(201, (await rig.PostPlanAsync(user, PlanSamples.Body("Di nuovo", "run", PlanSamples.Valid16(Start)))).Code);
        Assert.Equal(409, (await rig.PostPlanAsync(user, PlanSamples.Body("Ancora troppi", "run", PlanSamples.Valid16(Start)))).Code);
    }

    [Fact]
    public async Task ConcurrentCreates_AtThe49th_ExactlyOneGetsTheLastSlot()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        await PlanSql.SeedManyAsync(db, user, 49);

        var results = await Task.WhenAll(
            Enumerable.Range(0, 5).Select(i => rig.PostPlanAsync(user, PlanSamples.Body($"Piano {i}", "run", PlanSamples.Valid16(Start)))));

        Assert.Single(results, r => r.Code == 201);
        Assert.Equal(4, results.Count(r => r.Code == 409 && r.ProblemCode == "limit-exceeded"));
        Assert.Equal(50L, await PlanSql.CountPlansAsync(db, user));
    }

    // ---------- concorrenza (REQ-043, AC-023) ----------

    [Fact]
    public async Task ConcurrentPuts_WithTheSameETag_ExactlyOneSucceeds_TheOtherIs409()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        for (var round = 0; round < 3; round++)
        {
            var created = await rig.CreatePlanAsync(user, PlanSamples.Body("Piano", "run", PlanSamples.Valid16(Start)));

            var results = await Task.WhenAll(
                rig.PutPlanAsync(user, created.Id, PlanSamples.Body("A", "run", PlanSamples.Valid16(Start)), created.ETag),
                rig.PutPlanAsync(user, created.Id, PlanSamples.Body("B", "run", PlanSamples.Valid16(Start)), created.ETag));

            Assert.Single(results, r => r.Code == 200);
            Assert.Single(results, r => r.Code == 409 && r.ProblemCode == "version-conflict");
            Assert.Equal("\"2\"", (await rig.GetPlanAsync(user, created.Id)).ETag);
        }
    }

    [Fact]
    public async Task ConcurrentDeleteAndPut_WithTheSameETag_ExactlyOneSucceeds()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        for (var round = 0; round < 3; round++)
        {
            var created = await rig.CreatePlanAsync(user, PlanSamples.Body("Piano", "run", PlanSamples.Valid16(Start)));

            var results = await Task.WhenAll(
                rig.PutPlanAsync(user, created.Id, PlanSamples.Body("A", "run", PlanSamples.Valid16(Start)), created.ETag),
                rig.DeletePlanAsync(user, created.Id, created.ETag));

            Assert.Equal(1, results.Count(r => r.Code is 200 or 204));
            Assert.Equal(1, results.Count(r => r.Code is 409 or 404));
        }
    }

    // ---------- sicurezza e riservatezza ----------

    [Fact]
    public async Task EveryOperation_WithoutToken_OrWithAnotherAudience_Is401WithNoBody()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var id = Guid.NewGuid();
        var operations = new (HttpMethod Method, string Path, string? Body)[]
        {
            (HttpMethod.Get, "/plans", null),
            (HttpMethod.Post, "/plans", PlanSamples.Body("A", "run", PlanSamples.Valid16(Start))),
            (HttpMethod.Post, "/plans/draft", """{"raceDate":"2027-05-02","sport":"run","weeklyHours":6,"availableDays":[1]}"""),
            (HttpMethod.Get, $"/plans/{id}", null),
            (HttpMethod.Put, $"/plans/{id}", PlanSamples.Body("A", "run", PlanSamples.Valid16(Start))),
            (HttpMethod.Delete, $"/plans/{id}", null),
            (HttpMethod.Post, $"/plans/{id}/apply", """{"startDate":"2026-10-05"}"""),
            (HttpMethod.Get, $"/plans/{id}/comparison", null),
        };

        foreach (var (method, path, body) in operations)
        {
            var anonymous = await rig.SendAsync(null, method, path, body);
            Assert.Equal(401, anonymous.Code);
            Assert.Equal(string.Empty, anonymous.Body);

            foreach (var audience in new[] { ApiAudiences.Analytics, ApiAudiences.Activities, ApiAudiences.Identity })
            {
                var wrong = await rig.SendAsync(Guid.NewGuid(), method, path, body, audience: audience);
                Assert.Equal(401, wrong.Code);
                Assert.Equal(string.Empty, wrong.Body);
            }
        }
    }

    [Fact]
    public async Task NoPlanContent_EverReachesTheLogs()
    {
        var logs = new CapturingLogs();
        await using var rig = await TemplateRig.StartAsync(db, null, logs, traceLogs: false);
        var user = Guid.NewGuid();
        var template = await rig.RunTemplateAsync(user, "Modello-Riservato-77");
        var document = PlanSamples.Small(template.ToString(), template.ToString(), "2026-09-14", goalDate: "2026-10-11", goalName: "Gara-Riservata-99");
        var created = await rig.CreatePlanAsync(user, PlanSamples.Body("Piano-Riservato-42", "run", document));
        await rig.GetPlanAsync(user, created.Id);
        await rig.ApplyAsync(user, created.Id, "2026-09-14", created.ETag);
        await rig.ComparisonAsync(user, created.Id);
        await rig.PostPlanAsync(user, PlanSamples.Body("Piano-Rifiutato-55\u0000", "run", document));
        await rig.PutPlanAsync(Guid.NewGuid(), created.Id, PlanSamples.Body("A", "run", document), created.ETag);

        var text = string.Join("\n", logs.Entries);
        foreach (var secret in new[] { "Piano-Riservato-42", "Gara-Riservata-99", "Modello-Riservato-77", "Piano-Rifiutato-55", template.ToString(), created.Id.ToString(), user.ToString() })
        {
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        }
    }
}
