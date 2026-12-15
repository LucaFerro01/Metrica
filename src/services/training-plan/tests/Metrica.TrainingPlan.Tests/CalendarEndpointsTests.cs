using System.Text.Json;
using Metrica.Contracts;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// API di scrittura del calendario (REQ-009, REQ-010, REQ-039, REQ-042, REQ-043; AC-005, AC-006, AC-022, AC-023): creazione da template (copia) o
/// da documento nuovo, sostituzione, spostamento, copia e cancellazione con ETag e <c>If-Match</c>, isolamento per utente, limite di 5000
/// voci per utente e concorrenza. Host reale, database reale, token firmati di prova.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Calendar")]
public sealed class CalendarEndpointsTests(TimescaleFixture db)
{
    private const string Day = "2026-09-20";
    private const string OtherDay = "2026-09-22";

    // ---------- creazione ----------

    [Fact]
    public async Task Create_FromANewDocument_Returns201_WithLocation_ETag_AndTheFullEntry()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var reply = await rig.PostEntryAsync(user, CalendarSamples.NewEntry(Day, "  Lungo  ", "run", TemplateSamples.Ac001Document));

        Assert.Equal(201, reply.Code);
        Assert.Equal("application/json", reply.ContentType);
        var json = reply.Json;
        var id = json.GetProperty("id").GetGuid();
        Assert.Equal($"/calendar/entries/{id}", reply.Location);
        Assert.Equal("\"1\"", reply.ETag);
        Assert.Equal(Day, json.GetProperty("day").GetString());
        Assert.Equal("run", json.GetProperty("sport").GetString());
        Assert.Equal("Lungo", json.GetProperty("title").GetString());
        Assert.Equal(1, json.GetProperty("version").GetInt32());
        Assert.Equal(1, json.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("planId").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("phase").ValueKind);
        Assert.False(json.GetProperty("editedByUser").GetBoolean());   // la creazione dell'atleta non e' una modifica
        Assert.Equal(TemplateRig.DefaultNow, json.GetProperty("createdAt").GetDateTimeOffset());
        Assert.Equal(TemplateRig.DefaultNow, json.GetProperty("updatedAt").GetDateTimeOffset());
        Assert.Equal(3, json.GetProperty("document").GetProperty("nodes").GetArrayLength());
        Assert.False(json.TryGetProperty("userId", out _));
    }

    [Fact]
    public async Task Create_FromATemplate_CopiesTheDocument_AndTheTitleDefaultsToTheTemplateName()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var template = await rig.CreateAsync(user, TemplateSamples.Body("Soglia 5x3", "run", TemplateSamples.Ac001Document));

        var plain = await rig.CreateEntryAsync(user, CalendarSamples.FromTemplate(Day, template.Id));
        var renamed = await rig.CreateEntryAsync(user, CalendarSamples.FromTemplate(Day, template.Id, "Mercoledi' duro"));

        Assert.Equal("Soglia 5x3", plain.Json.GetProperty("title").GetString());
        Assert.Equal("Mercoledi' duro", renamed.Json.GetProperty("title").GetString());
        Assert.Equal("run", plain.Json.GetProperty("sport").GetString());
        Assert.NotEqual(plain.Id, renamed.Id);
        Assert.Equal(template.Json.GetProperty("document").GetRawText(), plain.Json.GetProperty("document").GetRawText());
        Assert.False(plain.Json.GetProperty("editedByUser").GetBoolean());
        Assert.Equal(1, plain.Json.GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task Create_FromAMultisportTemplate_TakesTheSportFromTheTemplate()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var template = await rig.CreateAsync(user, TemplateSamples.Body("Triathlon", "multisport", TemplateSamples.TriathlonDocument));

        var entry = await rig.CreateEntryAsync(user, CalendarSamples.FromTemplate(Day, template.Id));

        Assert.Equal("multisport", entry.Json.GetProperty("sport").GetString());
        Assert.Equal(5, entry.Json.GetProperty("document").GetProperty("segments").GetArrayLength());
    }

    [Fact]
    public async Task Ac006_TheEntryIsASnapshot_ChangingOrDeletingTheTemplateNeverTouchesIt()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var template = await rig.CreateAsync(user, TemplateSamples.Body("Originale", "run", TemplateSamples.Ac001Document));
        var entry = await rig.CreateEntryAsync(user, CalendarSamples.FromTemplate(Day, template.Id));
        var before = await rig.GetEntryAsync(user, entry.Id);

        var put = await rig.PutAsync(user, template.Id, TemplateSamples.Body("Cambiato", "ride", TemplateSamples.RideDocument), template.ETag);
        Assert.Equal(200, put.Code);
        var afterEdit = await rig.GetEntryAsync(user, entry.Id);
        var delete = await rig.DeleteAsync(user, template.Id, put.ETag);
        Assert.Equal(204, delete.Code);
        var afterDelete = await rig.GetEntryAsync(user, entry.Id);

        foreach (var after in new[] { afterEdit, afterDelete })
        {
            Assert.Equal(200, after.Code);
            Assert.Equal("Originale", after.Json.GetProperty("title").GetString());
            Assert.Equal("run", after.Json.GetProperty("sport").GetString());
            Assert.Equal(before.Json.GetProperty("document").GetRawText(), after.Json.GetProperty("document").GetRawText());
            Assert.Equal(before.ETag, after.ETag);
            Assert.Equal(before.Json.GetProperty("updatedAt").GetDateTimeOffset(), after.Json.GetProperty("updatedAt").GetDateTimeOffset());
        }

        // Il verso opposto: modificare la voce non cambia il template (che qui non c'e' piu'): si verifica con un altro template.
        var second = await rig.CreateAsync(user, TemplateSamples.Body("Secondo", "run", TemplateSamples.Ac001Document));
        var copy = await rig.CreateEntryAsync(user, CalendarSamples.FromTemplate(Day, second.Id));
        var edit = await rig.PutEntryAsync(user, copy.Id, CalendarSamples.Replace("Mia", "run", TemplateSamples.MinimalDocument), copy.ETag);
        Assert.Equal(200, edit.Code);
        var templateRead = await rig.GetAsync(user, $"/templates/{second.Id}");
        Assert.Equal("Secondo", templateRead.Json.GetProperty("name").GetString());
        Assert.Equal(3, templateRead.Json.GetProperty("document").GetProperty("nodes").GetArrayLength());
        Assert.Equal("\"1\"", templateRead.ETag);
    }

    [Fact]
    public async Task Create_WithAnotherUsersTemplate_OrAnUnknownOne_Is404TemplateNotFound_WithTheSameBytes_AndNothingIsCreated()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var owner = Guid.NewGuid();
        var intruder = Guid.NewGuid();
        var template = await rig.CreateAsync(owner, TemplateSamples.Body("Riservato", "run", TemplateSamples.Ac001Document));

        var foreign = await rig.PostEntryAsync(intruder, CalendarSamples.FromTemplate(Day, template.Id));
        var unknown = await rig.PostEntryAsync(intruder, CalendarSamples.FromTemplate(Day, Guid.NewGuid()));

        Assert.Equal(404, foreign.Code);
        Assert.Equal(404, unknown.Code);
        Assert.Equal("template-not-found", foreign.ProblemCode);
        Assert.Equal(unknown.Stable, foreign.Stable);
        Assert.DoesNotContain("Riservato", foreign.Body, StringComparison.Ordinal);
        Assert.Equal(0L, await CalendarSql.CountEntriesAsync(db, intruder));
    }

    [Fact]
    public async Task Create_SameDayTwice_IsAllowed_EachWithItsOwnId()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var first = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day, "Mattina"));
        var second = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day, "Mattina"));

        Assert.NotEqual(first.Id, second.Id);
    }

    public static TheoryData<string, string, string> InvalidCreateCases()
    {
        var doc = TemplateSamples.MinimalDocument;
        var template = Guid.NewGuid();
        return new TheoryData<string, string, string>
        {
            { "day-missing", $$"""{"title":"T","sport":"run","document":{{doc}}}""", "day=required" },
            { "day-null", $$"""{"day":null,"title":"T","sport":"run","document":{{doc}}}""", "day=required" },
            { "day-number", $$"""{"day":20260920,"title":"T","sport":"run","document":{{doc}}}""", "day=invalid-type" },
            { "day-short", $$"""{"day":"2026-9-20","title":"T","sport":"run","document":{{doc}}}""", "day=invalid-format" },
            { "day-compact", $$"""{"day":"20260920","title":"T","sport":"run","document":{{doc}}}""", "day=invalid-format" },
            { "day-datetime", $$"""{"day":"2026-09-20T00:00:00Z","title":"T","sport":"run","document":{{doc}}}""", "day=invalid-format" },
            { "day-feb30", $$"""{"day":"2026-02-30","title":"T","sport":"run","document":{{doc}}}""", "day=invalid-format" },
            { "day-before-2000", $$"""{"day":"1999-12-31","title":"T","sport":"run","document":{{doc}}}""", "day=out-of-range" },
            { "day-after-2100", $$"""{"day":"2101-01-01","title":"T","sport":"run","document":{{doc}}}""", "day=out-of-range" },
            { "title-missing", $$"""{"day":"2026-09-20","sport":"run","document":{{doc}}}""", "title=required" },
            { "title-blank", $$"""{"day":"2026-09-20","title":"   ","sport":"run","document":{{doc}}}""", "title=required" },
            { "title-long", $$"""{"day":"2026-09-20","title":"{{new string('x', 121)}}","sport":"run","document":{{doc}}}""", "title=out-of-range" },
            { "sport-missing", $$"""{"day":"2026-09-20","title":"T","document":{{doc}}}""", "sport=required" },
            { "sport-unknown", $$"""{"day":"2026-09-20","title":"T","sport":"bike","document":{{doc}}}""", "sport=unknown-value" },
            { "sport-mismatch", $$"""{"day":"2026-09-20","title":"T","sport":"ride","document":{{doc}}}""", "sport=sport-mismatch" },
            { "document-missing", """{"day":"2026-09-20","title":"T","sport":"run"}""", "document=required" },
            { "document-array", """{"day":"2026-09-20","title":"T","sport":"run","document":[]}""", "document=invalid-type" },
            { "document-empty-object", """{"day":"2026-09-20","title":"T","sport":"run","document":{}}""", "document=invalid-document" },
            { "unknown-field", $$"""{"day":"2026-09-20","title":"T","sport":"run","userId":"{{template}}","document":{{doc}}}""", "body=unknown-field" },
            { "templateid-bad", """{"day":"2026-09-20","templateId":"not-a-guid"}""", "templateId=invalid-type" },
            { "templateid-number", """{"day":"2026-09-20","templateId":5}""", "templateId=invalid-type" },
            { "template-and-document", $$"""{"day":"2026-09-20","templateId":"{{template}}","document":{{doc}}}""", "templateId=exclusive-fields" },
            { "template-and-sport", $$"""{"day":"2026-09-20","templateId":"{{template}}","sport":"run"}""", "templateId=exclusive-fields" },
            { "template-title-blank", $$"""{"day":"2026-09-20","templateId":"{{template}}","title":" "}""", "title=required" },
        };
    }

    [Theory]
    [MemberData(nameof(InvalidCreateCases))]
    public async Task Create_WithInvalidData_Is400ValidationFailed_WithTheFieldError_AndNothingIsStored(string caseName, string body, string expected)
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var reply = await rig.PostEntryAsync(user, body);

        Assert.Equal(400, reply.Code);
        Assert.Equal("application/problem+json", reply.ContentType);
        Assert.Equal("validation-failed", reply.ProblemCode);
        Assert.Contains(expected, reply.FieldErrors);
        Assert.Equal(0L, await CalendarSql.CountEntriesAsync(db, user));
        Assert.NotEmpty(caseName);
    }

    [Fact]
    public async Task Create_WithoutTemplateOrDocument_ReportsTheMissingFields()
    {
        await using var rig = await TemplateRig.StartAsync(db);

        var reply = await rig.PostEntryAsync(Guid.NewGuid(), """{"day":"2026-09-20"}""");

        Assert.Equal(400, reply.Code);
        Assert.Equal(["title=required", "sport=required", "document=required"], reply.FieldErrors);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"testo\"")]
    [InlineData("not json")]
    [InlineData("")]
    public async Task Create_WithABodyThatIsNotAJsonObject_Is400InvalidBody(string body)
    {
        await using var rig = await TemplateRig.StartAsync(db);

        var reply = await rig.PostEntryAsync(Guid.NewGuid(), body);

        Assert.Equal(400, reply.Code);
        Assert.Equal("invalid-body", reply.ProblemCode);
    }

    [Fact]
    public async Task Create_WithABodyOver256KiB_Is400InvalidBody()
    {
        await using var rig = await TemplateRig.StartAsync(db);

        var reply = await rig.PostEntryAsync(Guid.NewGuid(), CalendarSamples.Run(Day, new string('x', 300 * 1024)));

        Assert.Equal(400, reply.Code);
        Assert.Equal("invalid-body", reply.ProblemCode);
    }

    [Fact]
    public async Task Create_WithADocumentNestedTooDeep_IsAValidationError_NotAnInvalidBody()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var deep = """{"type":"step","kind":"work","duration":{"kind":"time","value":60}}""";
        for (var i = 0; i < 3; i++)
        {
            deep = $$"""{"type":"repeat","repetitions":2,"children":[{{deep}}]}""";
        }

        var reply = await rig.PostEntryAsync(Guid.NewGuid(), CalendarSamples.NewEntry(Day, "Troppo", "run", $$"""{"schemaVersion":1,"sport":"run","nodes":[{{deep}}]}"""));

        Assert.Equal(400, reply.Code);
        Assert.Equal("validation-failed", reply.ProblemCode);
        Assert.Contains(reply.FieldErrors, e => e.EndsWith("=nesting-too-deep", StringComparison.Ordinal));
    }

    // ---------- caratteri non ammessi (NUL, surrogate non accoppiate) ----------

    private static string WithLabel(string labelJson) =>
        $$"""{"schemaVersion":1,"sport":"run","nodes":[{"type":"step","kind":"work","duration":{"kind":"time","value":60},"label":{{labelJson}}}]}""";

    public static TheoryData<string, string, string> InvalidTextCases()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var (kind, escape) in new[] { ("nul", "\\u0000"), ("high", "\\ud800"), ("low", "\\udc00") })
        {
            var text = $"\"a{escape}b\"";
            data.Add($"title-{kind}", $$"""{"day":"2026-09-20","title":{{text}},"sport":"run","document":{{TemplateSamples.MinimalDocument}}}""", "title=invalid-type");
            data.Add(
                $"label-{kind}",
                $$"""{"day":"2026-09-20","title":"T","sport":"run","document":{{WithLabel(text)}}}""",
                kind == "nul" ? "document.nodes[0].label=invalid-type" : "document=invalid-document");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(InvalidTextCases))]
    public async Task InvalidCharacters_AreRejectedWith400_OnPost_AndNothingIsStored(string caseName, string body, string expected)
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var reply = await rig.PostEntryAsync(user, body);

        Assert.Equal(400, reply.Code);
        Assert.Equal([expected], reply.FieldErrors);
        Assert.Equal(0L, await CalendarSql.CountEntriesAsync(db, user));
        Assert.NotEmpty(caseName);
    }

    [Fact]
    public async Task InvalidCharacters_AreRejectedWith400_OnPut_AndTheEntryIsUnchanged()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day, "Intatta"));

        foreach (var (title, document) in new[] { ("a\\u0000b", TemplateSamples.MinimalDocument), ("ok", WithLabel("\"a\\u0000b\"")), ("ok", WithLabel("\"a\\ud800b\"")) })
        {
            var reply = await rig.PutEntryAsync(user, created.Id, $$"""{"title":"{{title}}","sport":"run","document":{{document}}}""", created.ETag);
            Assert.Equal(400, reply.Code);
            Assert.Equal("validation-failed", reply.ProblemCode);
        }

        var read = await rig.GetEntryAsync(user, created.Id);
        Assert.Equal("\"1\"", read.ETag);
        Assert.Equal("Intatta", read.Json.GetProperty("title").GetString());
        Assert.False(read.Json.GetProperty("editedByUser").GetBoolean());
    }

    // ---------- sostituzione (PUT) ----------

    [Fact]
    public async Task Put_ReplacesTitleSportAndDocument_BumpsTheVersion_SetsEditedByUser_AndKeepsTheDay()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day, "Prima"));
        rig.Clock.Advance(TimeSpan.FromHours(2));

        var put = await rig.PutEntryAsync(user, created.Id, CalendarSamples.Replace("Dopo", "ride", TemplateSamples.RideDocument), created.ETag);

        Assert.Equal(200, put.Code);
        Assert.Equal("\"2\"", put.ETag);
        var json = put.Json;
        Assert.Equal(created.Id, json.GetProperty("id").GetGuid());
        Assert.Equal("Dopo", json.GetProperty("title").GetString());
        Assert.Equal("ride", json.GetProperty("sport").GetString());
        Assert.Equal(Day, json.GetProperty("day").GetString());
        Assert.Equal(2, json.GetProperty("version").GetInt32());
        Assert.True(json.GetProperty("editedByUser").GetBoolean());
        Assert.Equal(TemplateRig.DefaultNow, json.GetProperty("createdAt").GetDateTimeOffset());
        Assert.Equal(TemplateRig.DefaultNow.AddHours(2), json.GetProperty("updatedAt").GetDateTimeOffset());
        var read = await rig.GetEntryAsync(user, created.Id);
        Assert.Equal("\"2\"", read.ETag);
        Assert.True(read.Json.GetProperty("editedByUser").GetBoolean());
        Assert.Equal("ride", read.Json.GetProperty("document").GetProperty("sport").GetString());
    }

    [Fact]
    public async Task Put_WithTheSameContent_StillBumpsTheVersion_AndSetsEditedByUser()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day, "Uguale"));

        var put = await rig.PutEntryAsync(user, created.Id, CalendarSamples.Replace("Uguale", "run", TemplateSamples.MinimalDocument), created.ETag);

        Assert.Equal(200, put.Code);
        Assert.Equal("\"2\"", put.ETag);
        Assert.True(put.Json.GetProperty("editedByUser").GetBoolean());
    }

    [Fact]
    public async Task Put_WithADayInTheBody_IsRejected_BecauseTheDayChangesOnlyWithMove()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day));

        var put = await rig.PutEntryAsync(user, created.Id, CalendarSamples.NewEntry(OtherDay, "x", "run", TemplateSamples.MinimalDocument), created.ETag);

        Assert.Equal(400, put.Code);
        Assert.Equal(["body=unknown-field"], put.FieldErrors);
        Assert.Equal(Day, (await rig.GetEntryAsync(user, created.Id)).Json.GetProperty("day").GetString());
    }

    [Fact]
    public async Task Put_WithAStaleIfMatch_Is409VersionConflict_AndTheStoredEntryIsUntouched()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day, "Originale"));
        var winner = await rig.PutEntryAsync(user, created.Id, CalendarSamples.Replace("Vincitore", "run", TemplateSamples.MinimalDocument), created.ETag);
        Assert.Equal(200, winner.Code);

        var stale = await rig.PutEntryAsync(user, created.Id, CalendarSamples.Replace("Perdente", "run", TemplateSamples.MinimalDocument), created.ETag);

        Assert.Equal(409, stale.Code);
        Assert.Equal("application/problem+json", stale.ContentType);
        Assert.Equal("version-conflict", stale.ProblemCode);
        Assert.DoesNotContain("Perdente", stale.Body, StringComparison.Ordinal);
        var read = await rig.GetEntryAsync(user, created.Id);
        Assert.Equal("Vincitore", read.Json.GetProperty("title").GetString());
        Assert.Equal("\"2\"", read.ETag);
    }

    [Fact]
    public async Task EveryWrite_WithoutIfMatch_Is428PreconditionRequired_AndChangesNothing()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day, "Intatta"));

        var replies = new[]
        {
            await rig.PutEntryAsync(user, created.Id, CalendarSamples.Replace("Cambiata", "run", TemplateSamples.MinimalDocument), ifMatch: null),
            await rig.DeleteEntryAsync(user, created.Id, ifMatch: null),
            await rig.MoveAsync(user, created.Id, CalendarSamples.DayBody(OtherDay), ifMatch: null),
            await rig.CopyAsync(user, created.Id, CalendarSamples.DayBody(OtherDay), ifMatch: null),
        };

        foreach (var reply in replies)
        {
            Assert.Equal(428, reply.Code);
            Assert.Equal("precondition-required", reply.ProblemCode);
        }

        var read = await rig.GetEntryAsync(user, created.Id);
        Assert.Equal("Intatta", read.Json.GetProperty("title").GetString());
        Assert.Equal(Day, read.Json.GetProperty("day").GetString());
        Assert.Equal("\"1\"", read.ETag);
        Assert.Equal(1L, await CalendarSql.CountEntriesAsync(db, user));
    }

    [Theory]
    [InlineData("*")]
    [InlineData("1")]
    [InlineData("W/\"1\"")]
    [InlineData("\"abc\"")]
    [InlineData("\"0\"")]
    [InlineData("\"01\"")]
    [InlineData("\"1\", \"2\"")]
    [InlineData("\"99999999999\"")]
    [InlineData("\"\"")]
    public async Task EveryWrite_WithAMalformedIfMatch_Is400InvalidIfMatch(string ifMatch)
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day, "Intatta"));

        var replies = new[]
        {
            await rig.PutEntryAsync(user, created.Id, CalendarSamples.Replace("Cambiata", "run", TemplateSamples.MinimalDocument), ifMatch),
            await rig.DeleteEntryAsync(user, created.Id, ifMatch),
            await rig.MoveAsync(user, created.Id, CalendarSamples.DayBody(OtherDay), ifMatch),
            await rig.CopyAsync(user, created.Id, CalendarSamples.DayBody(OtherDay), ifMatch),
        };

        foreach (var reply in replies)
        {
            Assert.Equal(400, reply.Code);
            Assert.Equal("invalid-if-match", reply.ProblemCode);
        }

        Assert.Equal("\"1\"", (await rig.GetEntryAsync(user, created.Id)).ETag);
    }

    [Fact]
    public async Task Put_ValidationIsCheckedBeforeTheVersion_AndInvalidDataNeverChangesTheEntry()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day, "Valida"));

        var bad = await rig.PutEntryAsync(user, created.Id, CalendarSamples.Replace("", "run", TemplateSamples.MinimalDocument), "\"7\"");

        Assert.Equal(400, bad.Code);
        Assert.Equal(["title=required"], bad.FieldErrors);
        Assert.Equal("\"1\"", (await rig.GetEntryAsync(user, created.Id)).ETag);
    }

    // ---------- spostamento ----------

    [Fact]
    public async Task Move_ChangesTheDay_BumpsTheVersion_SetsEditedByUser_AndKeepsTheRest()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day, "Da spostare"));
        rig.Clock.Advance(TimeSpan.FromMinutes(5));

        var moved = await rig.MoveAsync(user, created.Id, CalendarSamples.DayBody(OtherDay), created.ETag);

        Assert.Equal(200, moved.Code);
        Assert.Equal("\"2\"", moved.ETag);
        var json = moved.Json;
        Assert.Equal(created.Id, json.GetProperty("id").GetGuid());
        Assert.Equal(OtherDay, json.GetProperty("day").GetString());
        Assert.Equal("Da spostare", json.GetProperty("title").GetString());
        Assert.Equal(2, json.GetProperty("version").GetInt32());
        Assert.True(json.GetProperty("editedByUser").GetBoolean());
        Assert.Equal(TemplateRig.DefaultNow.AddMinutes(5), json.GetProperty("updatedAt").GetDateTimeOffset());
        Assert.Equal(created.Json.GetProperty("document").GetRawText(), json.GetProperty("document").GetRawText());
        var read = await rig.GetEntryAsync(user, created.Id);
        Assert.Equal(OtherDay, read.Json.GetProperty("day").GetString());
        Assert.Equal("\"2\"", read.ETag);
        Assert.Equal(1L, await CalendarSql.CountEntriesAsync(db, user));
    }

    [Fact]
    public async Task Move_ToTheSameDay_IsAnIdempotent200_WithoutBumpingTheVersionOrSettingEditedByUser()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day));
        rig.Clock.Advance(TimeSpan.FromMinutes(5));

        var moved = await rig.MoveAsync(user, created.Id, CalendarSamples.DayBody(Day), created.ETag);

        Assert.Equal(200, moved.Code);
        Assert.Equal("\"1\"", moved.ETag);
        Assert.Equal(1, moved.Json.GetProperty("version").GetInt32());
        Assert.False(moved.Json.GetProperty("editedByUser").GetBoolean());
        Assert.Equal(TemplateRig.DefaultNow, moved.Json.GetProperty("updatedAt").GetDateTimeOffset());

        // Con una versione superata anche il no-op e' un conflitto: la precondizione vale sempre.
        var stale = await rig.MoveAsync(user, created.Id, CalendarSamples.DayBody(Day), "\"9\"");
        Assert.Equal(409, stale.Code);
    }

    [Fact]
    public async Task Move_WithAStaleIfMatch_Is409_AndTheDayIsUnchanged()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day));
        var first = await rig.MoveAsync(user, created.Id, CalendarSamples.DayBody(OtherDay), created.ETag);
        Assert.Equal(200, first.Code);

        var stale = await rig.MoveAsync(user, created.Id, CalendarSamples.DayBody("2026-10-01"), created.ETag);

        Assert.Equal(409, stale.Code);
        Assert.Equal("version-conflict", stale.ProblemCode);
        Assert.Equal(OtherDay, (await rig.GetEntryAsync(user, created.Id)).Json.GetProperty("day").GetString());
    }

    public static TheoryData<string, string, string> InvalidDayBodies() => new()
    {
        { "missing", "{}", "day=required" },
        { "null", """{"day":null}""", "day=required" },
        { "number", """{"day":5}""", "day=invalid-type" },
        { "short", """{"day":"2026-9-5"}""", "day=invalid-format" },
        { "datetime", """{"day":"2026-09-20T10:00:00Z"}""", "day=invalid-format" },
        { "before-2000", """{"day":"1999-12-31"}""", "day=out-of-range" },
        { "after-2100", """{"day":"2101-01-01"}""", "day=out-of-range" },
        { "unknown-field", """{"day":"2026-09-21","title":"x"}""", "body=unknown-field" },
    };

    [Theory]
    [MemberData(nameof(InvalidDayBodies))]
    public async Task MoveAndCopy_WithAnInvalidBody_Are400_AndChangeNothing(string caseName, string body, string expected)
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day));

        var move = await rig.MoveAsync(user, created.Id, body, created.ETag);
        var copy = await rig.CopyAsync(user, created.Id, body, created.ETag);

        foreach (var reply in new[] { move, copy })
        {
            Assert.Equal(400, reply.Code);
            Assert.Equal("validation-failed", reply.ProblemCode);
            Assert.Contains(expected, reply.FieldErrors);
        }

        Assert.Equal("\"1\"", (await rig.GetEntryAsync(user, created.Id)).ETag);
        Assert.Equal(1L, await CalendarSql.CountEntriesAsync(db, user));
        Assert.NotEmpty(caseName);
    }

    [Fact]
    public async Task MoveAndCopy_WithABodyThatIsNotAnObject_Are400InvalidBody()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day));

        Assert.Equal("invalid-body", (await rig.MoveAsync(user, created.Id, "[]", created.ETag)).ProblemCode);
        Assert.Equal("invalid-body", (await rig.CopyAsync(user, created.Id, "", created.ETag)).ProblemCode);
    }

    // ---------- copia ----------

    [Fact]
    public async Task Copy_CreatesANewEntry_WithANewId_Version1_NotEdited_AndTheSourceIsUntouched()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(Day, "Originale", "run", TemplateSamples.Ac001Document));
        var edited = await rig.PutEntryAsync(user, created.Id, CalendarSamples.Replace("Originale", "run", TemplateSamples.Ac001Document), created.ETag);   // versione 2, modificata a mano
        rig.Clock.Advance(TimeSpan.FromHours(1));

        var copy = await rig.CopyAsync(user, created.Id, CalendarSamples.DayBody(OtherDay), edited.ETag);

        Assert.Equal(201, copy.Code);
        var json = copy.Json;
        var copyId = json.GetProperty("id").GetGuid();
        Assert.NotEqual(created.Id, copyId);
        Assert.Equal($"/calendar/entries/{copyId}", copy.Location);
        Assert.Equal("\"1\"", copy.ETag);
        Assert.Equal(1, json.GetProperty("version").GetInt32());
        Assert.Equal(OtherDay, json.GetProperty("day").GetString());
        Assert.Equal("Originale", json.GetProperty("title").GetString());
        Assert.Equal("run", json.GetProperty("sport").GetString());
        Assert.False(json.GetProperty("editedByUser").GetBoolean());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("planId").ValueKind);
        Assert.Equal(TemplateRig.DefaultNow.AddHours(1), json.GetProperty("createdAt").GetDateTimeOffset());
        Assert.Equal(created.Json.GetProperty("document").GetRawText(), json.GetProperty("document").GetRawText());

        var source = await rig.GetEntryAsync(user, created.Id);
        Assert.Equal("\"2\"", source.ETag);
        Assert.Equal(Day, source.Json.GetProperty("day").GetString());
        Assert.True(source.Json.GetProperty("editedByUser").GetBoolean());
        Assert.Equal(2L, await CalendarSql.CountEntriesAsync(db, user));
    }

    [Fact]
    public async Task Copy_IsIndependentFromTheSource_AndCanLandOnTheSameDay()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day, "Doppia"));

        var copy = await rig.CopyAsync(user, created.Id, CalendarSamples.DayBody(Day), created.ETag);
        Assert.Equal(201, copy.Code);
        var edit = await rig.PutEntryAsync(user, copy.Id, CalendarSamples.Replace("Solo la copia", "ride", TemplateSamples.RideDocument), copy.ETag);
        Assert.Equal(200, edit.Code);

        var source = await rig.GetEntryAsync(user, created.Id);
        Assert.Equal("Doppia", source.Json.GetProperty("title").GetString());
        Assert.Equal("run", source.Json.GetProperty("sport").GetString());
        Assert.Equal("\"1\"", source.ETag);
    }

    [Fact]
    public async Task Copy_WithAStaleIfMatch_Is409_AndNothingIsCreated()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day));
        await rig.MoveAsync(user, created.Id, CalendarSamples.DayBody(OtherDay), created.ETag);

        var stale = await rig.CopyAsync(user, created.Id, CalendarSamples.DayBody("2026-10-01"), created.ETag);

        Assert.Equal(409, stale.Code);
        Assert.Equal("version-conflict", stale.ProblemCode);
        Assert.Equal(1L, await CalendarSql.CountEntriesAsync(db, user));
    }

    // ---------- cancellazione ----------

    [Fact]
    public async Task Delete_Returns204_ThenGetIs404_AndAStaleIfMatchIs409()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day, "Da cancellare"));
        var bumped = await rig.PutEntryAsync(user, created.Id, CalendarSamples.Replace("Da cancellare 2", "run", TemplateSamples.MinimalDocument), created.ETag);

        var stale = await rig.DeleteEntryAsync(user, created.Id, created.ETag);
        Assert.Equal(409, stale.Code);
        Assert.Equal("version-conflict", stale.ProblemCode);
        Assert.Equal(200, (await rig.GetEntryAsync(user, created.Id)).Code);

        var deleted = await rig.DeleteEntryAsync(user, created.Id, bumped.ETag);

        Assert.Equal(204, deleted.Code);
        Assert.Equal(string.Empty, deleted.Body);
        var gone = await rig.GetEntryAsync(user, created.Id);
        Assert.Equal(404, gone.Code);
        Assert.Equal("entry-not-found", gone.ProblemCode);
        Assert.Equal(404, (await rig.DeleteEntryAsync(user, created.Id, bumped.ETag)).Code);
    }

    [Fact]
    public async Task Delete_RemovesTheMatches_ButNotTheActivityFact()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day));
        var (factId, _) = await CalendarSql.SeedFactAsync(db, user, DateOnly.Parse(Day));
        await CalendarSql.SeedMatchAsync(db, user, created.Id, factId, "automatic", 0.9);
        Assert.Equal(1L, await CalendarSql.CountMatchesAsync(db, created.Id));

        var deleted = await rig.DeleteEntryAsync(user, created.Id, created.ETag);

        Assert.Equal(204, deleted.Code);
        Assert.Equal(0L, await CalendarSql.CountMatchesAsync(db, created.Id));
        Assert.Equal(1L, await TrainingPlanSql.ScalarAsync(db, "SELECT count(*) FROM training_plan.activity_facts WHERE id = @f", ("f", factId)));
    }

    // ---------- concorrenza (REQ-043, AC-023) ----------

    [Fact]
    public async Task ConcurrentPuts_WithTheSameETag_ExactlyOneSucceeds_TheOtherIs409()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        for (var round = 0; round < 6; round++)
        {
            var created = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day, $"Gara {round}"));

            var results = await Task.WhenAll(
                rig.PutEntryAsync(user, created.Id, CalendarSamples.Replace($"A {round}", "run", TemplateSamples.MinimalDocument), created.ETag),
                rig.PutEntryAsync(user, created.Id, CalendarSamples.Replace($"B {round}", "run", TemplateSamples.MinimalDocument), created.ETag));

            Assert.Equal([200, 409], results.Select(r => r.Code).Order());
            Assert.Equal("version-conflict", results.Single(r => r.Code == 409).ProblemCode);
            var read = await rig.GetEntryAsync(user, created.Id);
            Assert.Equal("\"2\"", read.ETag);
            Assert.Equal(results.Single(r => r.Code == 200).Json.GetProperty("title").GetString(), read.Json.GetProperty("title").GetString());
        }
    }

    [Fact]
    public async Task ConcurrentMoveAndDelete_WithTheSameETag_ExactlyOneSucceeds()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        for (var round = 0; round < 4; round++)
        {
            var created = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day, $"Corsa {round}"));

            var results = await Task.WhenAll(
                rig.MoveAsync(user, created.Id, CalendarSamples.DayBody(OtherDay), created.ETag),
                rig.DeleteEntryAsync(user, created.Id, created.ETag));

            Assert.Single(results, r => r.Code is 200 or 204);
            Assert.Single(results, r => r.Code is 404 or 409);
        }
    }

    // ---------- limite di 5000 voci (REQ-042, AC-023) ----------

    [Fact]
    public async Task At5000Entries_PostAndCopyAreRejectedWith409LimitExceeded_AfterADeleteTheyWork_AndOtherUsersAreNotAffected()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var first = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day, "Prima"));
        await CalendarSql.SeedManyAsync(db, user, 4998);   // 1 + 4998 = 4999
        var last = await rig.PostEntryAsync(user, CalendarSamples.Run(Day, "La 5000"));
        Assert.Equal(201, last.Code);
        Assert.Equal(5000L, await CalendarSql.CountEntriesAsync(db, user));

        var over = await rig.PostEntryAsync(user, CalendarSamples.Run(Day, "La 5001"));
        var overCopy = await rig.CopyAsync(user, first.Id, CalendarSamples.DayBody(OtherDay), first.ETag);
        var template = await rig.CreateAsync(user, TemplateSamples.Ac001());
        var overTemplate = await rig.PostEntryAsync(user, CalendarSamples.FromTemplate(Day, template.Id));

        foreach (var reply in new[] { over, overCopy, overTemplate })
        {
            Assert.Equal(409, reply.Code);
            Assert.Equal("application/problem+json", reply.ContentType);
            Assert.Equal("limit-exceeded", reply.ProblemCode);
            Assert.DoesNotContain("5001", reply.Body, StringComparison.Ordinal);
        }

        Assert.Equal(5000L, await CalendarSql.CountEntriesAsync(db, user));

        // Gli altri utenti non risentono del limite; una modifica, uno spostamento e una lettura restano possibili a 5000.
        Assert.Equal(201, (await rig.PostEntryAsync(Guid.NewGuid(), CalendarSamples.Run(Day, "Altro utente"))).Code);
        Assert.Equal(200, (await rig.PutEntryAsync(user, last.Id, CalendarSamples.Replace("La 5000 bis", "run", TemplateSamples.MinimalDocument), last.ETag)).Code);
        Assert.Equal(200, (await rig.MoveAsync(user, first.Id, CalendarSamples.DayBody(OtherDay), first.ETag)).Code);

        var deleted = await rig.DeleteEntryAsync(user, last.Id, "\"2\"");
        Assert.Equal(204, deleted.Code);
        Assert.Equal(201, (await rig.PostEntryAsync(user, CalendarSamples.Run(Day, "Di nuovo"))).Code);
        Assert.Equal(409, (await rig.PostEntryAsync(user, CalendarSamples.Run(Day, "Ancora troppe"))).Code);
    }

    [Fact]
    public async Task ConcurrentCreates_AtThe4999th_ExactlyOneGetsTheLastSlot()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var source = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day, "Sorgente"));
        await CalendarSql.SeedManyAsync(db, user, 4998);   // 4999 in tutto

        var results = await Task.WhenAll(
            Enumerable.Range(0, 3).Select(i => rig.PostEntryAsync(user, CalendarSamples.Run(Day, $"Corsa {i}")))
                .Concat(Enumerable.Range(0, 3).Select(_ => rig.CopyAsync(user, source.Id, CalendarSamples.DayBody(OtherDay), source.ETag))));

        Assert.Single(results, r => r.Code == 201);
        Assert.Equal(5, results.Count(r => r.Code == 409));
        Assert.Equal(5000L, await CalendarSql.CountEntriesAsync(db, user));
    }

    // ---------- isolamento tra utenti (REQ-039, AC-022) ----------

    [Fact]
    public async Task AnotherUsersEntry_IsA404_WithTheSameBytesAsAnUnknownId_ForEveryVerb_AndNothingChanges()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var owner = Guid.NewGuid();
        var intruder = Guid.NewGuid();
        var created = await rig.CreateEntryAsync(owner, CalendarSamples.Run(Day, "Riservata"));
        var unknown = Guid.NewGuid();
        var etag = created.ETag!;

        var pairs = new (ApiReply Other, ApiReply Missing)[]
        {
            (await rig.GetEntryAsync(intruder, created.Id), await rig.GetEntryAsync(intruder, unknown)),
            (await rig.PutEntryAsync(intruder, created.Id, CalendarSamples.Replace("Rubata", "run", TemplateSamples.MinimalDocument), etag),
                await rig.PutEntryAsync(intruder, unknown, CalendarSamples.Replace("Rubata", "run", TemplateSamples.MinimalDocument), etag)),
            (await rig.DeleteEntryAsync(intruder, created.Id, etag), await rig.DeleteEntryAsync(intruder, unknown, etag)),
            (await rig.MoveAsync(intruder, created.Id, CalendarSamples.DayBody(OtherDay), etag), await rig.MoveAsync(intruder, unknown, CalendarSamples.DayBody(OtherDay), etag)),
            (await rig.CopyAsync(intruder, created.Id, CalendarSamples.DayBody(OtherDay), etag), await rig.CopyAsync(intruder, unknown, CalendarSamples.DayBody(OtherDay), etag)),
            // Anche con una versione sbagliata il 404 non lascia capire che la voce esiste.
            (await rig.DeleteEntryAsync(intruder, created.Id, "\"9\""), await rig.DeleteEntryAsync(intruder, unknown, "\"9\"")),
            (await rig.MoveAsync(intruder, created.Id, CalendarSamples.DayBody(OtherDay), "\"9\""), await rig.MoveAsync(intruder, unknown, CalendarSamples.DayBody(OtherDay), "\"9\"")),
        };

        foreach (var (other, missing) in pairs)
        {
            Assert.Equal(404, other.Code);
            Assert.Equal(404, missing.Code);
            Assert.Equal("entry-not-found", other.ProblemCode);
            Assert.Equal(missing.Stable, other.Stable);   // stessi byte, tolto il solo traceId
            Assert.Equal(missing.ContentType, other.ContentType);
            Assert.DoesNotContain("Riservata", other.Body, StringComparison.Ordinal);
        }

        var ownerRead = await rig.GetEntryAsync(owner, created.Id);
        Assert.Equal(200, ownerRead.Code);
        Assert.Equal("Riservata", ownerRead.Json.GetProperty("title").GetString());
        Assert.Equal(Day, ownerRead.Json.GetProperty("day").GetString());
        Assert.Equal(etag, ownerRead.ETag);
        Assert.Equal(1L, await CalendarSql.CountEntriesAsync(db, owner));
        Assert.Equal(0L, await CalendarSql.CountEntriesAsync(db, intruder));

        var calendar = await rig.CalendarAsync(intruder, Day, Day);
        Assert.Empty(calendar.Json.GetProperty("entries").EnumerateArray());
        Assert.DoesNotContain("Riservata", calendar.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheUserComesOnlyFromTheToken_NotFromQueryHeadersOrBody()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var owner = Guid.NewGuid();
        var intruder = Guid.NewGuid();
        var created = await rig.CreateEntryAsync(owner, CalendarSamples.Run(Day, "Mia"));

        var viaQuery = await rig.GetAsync(intruder, $"/calendar?from={Day}&to={Day}&userId={owner}&sub={owner}");
        var viaHeader = await rig.SendAsync(intruder, HttpMethod.Get, $"/calendar?from={Day}&to={Day}", headers: [("X-User-Id", owner.ToString())]);
        Assert.Empty(viaQuery.Json.GetProperty("entries").EnumerateArray());
        Assert.Empty(viaHeader.Json.GetProperty("entries").EnumerateArray());

        var withUser = await rig.PostEntryAsync(intruder, $$"""{"day":"{{Day}}","title":"x","sport":"run","userId":"{{owner}}","document":{{TemplateSamples.MinimalDocument}}}""");
        Assert.Equal(400, withUser.Code);
        Assert.Equal(["body=unknown-field"], withUser.FieldErrors);
        Assert.Equal(200, (await rig.GetEntryAsync(owner, created.Id)).Code);
    }

    // ---------- sicurezza ----------

    private static IEnumerable<(HttpMethod Method, string Path, string? Body)> AllOperations()
    {
        var id = Guid.NewGuid();
        yield return (HttpMethod.Get, $"/calendar?from={Day}&to={Day}", null);
        yield return (HttpMethod.Post, "/calendar/entries", CalendarSamples.Run(Day));
        yield return (HttpMethod.Get, $"/calendar/entries/{id}", null);
        yield return (HttpMethod.Put, $"/calendar/entries/{id}", CalendarSamples.Replace("x", "run", TemplateSamples.MinimalDocument));
        yield return (HttpMethod.Delete, $"/calendar/entries/{id}", null);
        yield return (HttpMethod.Post, $"/calendar/entries/{id}/move", CalendarSamples.DayBody(Day));
        yield return (HttpMethod.Post, $"/calendar/entries/{id}/copy", CalendarSamples.DayBody(Day));
    }

    [Fact]
    public async Task EveryOperation_WithoutToken_OrWithAnotherAudience_Is401WithNoBody()
    {
        await using var rig = await TemplateRig.StartAsync(db);

        foreach (var (method, path, body) in AllOperations())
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
    public async Task ANonGuidId_IsA404_AndAWrongMethodOnACollectionIsA404_NotA405()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        Assert.Equal(404, (await rig.GetAsync(user, "/calendar/entries/not-a-guid")).Code);
        Assert.Equal(404, (await rig.SendAsync(user, HttpMethod.Post, "/calendar/entries/not-a-guid/move", CalendarSamples.DayBody(Day))).Code);
        Assert.Equal(404, (await rig.SendAsync(user, HttpMethod.Delete, "/calendar/entries")).Code);
    }
}
