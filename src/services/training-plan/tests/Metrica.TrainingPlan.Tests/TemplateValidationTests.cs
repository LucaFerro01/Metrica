using System.Text;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Richieste non valide (REQ-008, REQ-042; AC-004): <c>400 application/problem+json</c> <c>validation-failed</c> con un errore per campo
/// (<c>field</c>, <c>type</c>) e testi fissi (mai il valore ricevuto), oppure <c>invalid-body</c> per un corpo che non e' un oggetto JSON di
/// dimensione contenuta. I campi del documento portano il prefisso <c>document.</c> sui percorsi del Core.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Templates")]
public sealed class TemplateValidationTests(TimescaleFixture db)
{
    /// <summary>Limite del corpo delle scritture (256 KiB): lo stesso valore documentato dall'API.</summary>
    private const int BodyLimit = 256 * 1024;

    private static string Run(string nodes) => $$"""{"schemaVersion":1,"sport":"run","nodes":[{{nodes}}]}""";

    private static string Step(string extra = "") =>
        $$"""{"type":"step","kind":"work","duration":{"kind":"time","value":600}{{extra}}}""";

    private static string Request(string name, string sport, string document) => TemplateSamples.Body(name, sport, document);

    private async Task<ApiReply> PostInvalidAsync(TemplateRig rig, Guid user, string body)
    {
        var reply = await rig.PostAsync(user, body);
        Assert.Equal(400, reply.Code);
        Assert.Equal("application/problem+json", reply.ContentType);
        return reply;
    }

    // ---------- AC-004 ----------

    [Fact]
    public async Task Ac004_RepetitionsOf100_AreOutOfRange_WithTheExactFieldPath()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var document = Run($$"""{"type":"repeat","repetitions":100,"children":[{{Step()}}]}""");

        var reply = await PostInvalidAsync(rig, Guid.NewGuid(), Request("Troppe", "run", document));

        Assert.Equal("validation-failed", reply.ProblemCode);
        Assert.Equal(400, reply.Json.GetProperty("status").GetInt32());
        Assert.Equal(["document.nodes[0].repetitions=out-of-range"], reply.FieldErrors);
    }

    [Fact]
    public async Task Ac004_MinGreaterThanMax_IsReported_OnTheMinField()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var document = Run(Step(""","absolute":{"unit":"s/km","min":300,"max":250}"""));

        var reply = await PostInvalidAsync(rig, Guid.NewGuid(), Request("Intervallo", "run", document));

        Assert.Equal(["document.nodes[0].absolute.min=min-greater-than-max"], reply.FieldErrors);
    }

    [Fact]
    public async Task Ac004_ThreeLevelsOfNesting_AreReported_OnTheFirstBlockTooDeep()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var document = Run($$"""{"type":"repeat","repetitions":2,"children":[{"type":"repeat","repetitions":2,"children":[{"type":"repeat","repetitions":2,"children":[{{Step()}}]}]}]}""");

        var reply = await PostInvalidAsync(rig, Guid.NewGuid(), Request("Annidato", "run", document));

        Assert.Equal(["document.nodes[0].children[0].children[0]=nesting-too-deep"], reply.FieldErrors);
    }

    [Fact]
    public async Task Ac004_TwoLevelsOfNesting_AreAccepted()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var document = Run($$"""{"type":"repeat","repetitions":2,"children":[{"type":"repeat","repetitions":99,"children":[{{Step()}}]}]}""");

        var reply = await rig.PostAsync(Guid.NewGuid(), Request("Annidato 2", "run", document));

        Assert.Equal(201, reply.Code);
    }

    [Fact]
    public async Task Ac004_IncompatibleUnit_StepWithoutDuration_AndTooManySteps_UseTheCoreCodes()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var unit = await PostInvalidAsync(rig, user, Request("Unita", "run", Run(Step(""","absolute":{"unit":"watt","min":100,"max":200}"""))));
        Assert.Equal(["document.nodes[0].absolute.unit=incompatible-unit"], unit.FieldErrors);

        var noDuration = await PostInvalidAsync(rig, user, Request("Durata", "run", Run("""{"type":"step","kind":"work"}""")));
        Assert.Equal(["document.nodes[0].duration=required"], noDuration.FieldErrors);

        var many = await PostInvalidAsync(rig, user, Request("Molti", "run", Run(string.Join(",", Enumerable.Repeat(Step(), 201)))));
        Assert.Equal(["document.nodes=too-many-steps"], many.FieldErrors);

        // 200 step (il limite incluso) e' accettato: REQ-042.
        var limit = await rig.PostAsync(user, Request("Duecento", "run", Run(string.Join(",", Enumerable.Repeat(Step(), 200)))));
        Assert.Equal(201, limit.Code);
    }

    [Fact]
    public async Task Ac005_MultisportErrors_AreReportedOnTheSegmentPaths()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        // Un segmento non puo' essere a sua volta multisport e servono almeno due segmenti di sport.
        var document = """{"schemaVersion":1,"sport":"multisport","segments":[{"type":"sport","sport":"multisport","nodes":[{"type":"step","kind":"work","duration":{"kind":"time","value":60}}]},{"type":"transition","durationSeconds":0}]}""";

        var reply = await PostInvalidAsync(rig, Guid.NewGuid(), Request("Tri rotto", "multisport", document));

        Assert.Contains("document.segments[0].sport=invalid-type", reply.FieldErrors);
        Assert.Contains("document.segments[1].durationSeconds=out-of-range", reply.FieldErrors);
        Assert.Contains("document.segments=required", reply.FieldErrors);
    }

    [Fact]
    public async Task SeveralErrors_AreAllReported_InOrder_NameSportDescriptionDocument()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var body = $$"""{"name":"","sport":"run","description":"{{new string('d', 2001)}}","document":{{Run("""{"type":"step","kind":"work"}""")}}}""";

        var reply = await PostInvalidAsync(rig, Guid.NewGuid(), body);

        Assert.Equal(["name=required", "description=out-of-range", "document.nodes[0].duration=required"], reply.FieldErrors);
    }

    [Fact]
    public async Task TheReportedErrors_AreCappedAt100()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var broken = string.Join(",", Enumerable.Repeat("""{"type":"step","kind":"work"}""", 150));

        var reply = await PostInvalidAsync(rig, Guid.NewGuid(), Request("Rotto", "run", Run(broken)));

        Assert.Equal(100, reply.FieldErrors.Count);
    }

    // ---------- campi del template ----------

    [Theory]
    [InlineData("\"\"", "name=required")]
    [InlineData("\"   \"", "name=required")]
    [InlineData("null", "name=required")]
    [InlineData("5", "name=invalid-type")]
    [InlineData("[\"x\"]", "name=invalid-type")]
    public async Task Name_MustBeANonBlankString(string nameJson, string expected)
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var body = $$"""{"name":{{nameJson}},"sport":"run","document":{{TemplateSamples.MinimalDocument}}}""";

        var reply = await PostInvalidAsync(rig, Guid.NewGuid(), body);

        Assert.Equal([expected], reply.FieldErrors);
    }

    [Fact]
    public async Task Name_MissingIsRequired_AndTheLimitIs120CharactersAfterTheTrim()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var missing = await PostInvalidAsync(rig, user, $$"""{"sport":"run","document":{{TemplateSamples.MinimalDocument}}}""");
        Assert.Equal(["name=required"], missing.FieldErrors);

        var tooLong = await PostInvalidAsync(rig, user, Request(new string('Z', 121), "run", TemplateSamples.MinimalDocument));
        Assert.Equal(["name=out-of-range"], tooLong.FieldErrors);
        Assert.DoesNotContain("ZZZZ", tooLong.Body, StringComparison.Ordinal);   // mai il valore ricevuto

        Assert.Equal(201, (await rig.PostAsync(user, Request(new string('Z', 120), "run", TemplateSamples.MinimalDocument))).Code);
        Assert.Equal(201, (await rig.PostAsync(user, Request("  " + new string('Y', 120) + "  ", "run", TemplateSamples.MinimalDocument))).Code);
    }

    private static string WithDescription(string descriptionJson) =>
        $$"""{"name":"D","sport":"run","description":{{descriptionJson}},"document":{{TemplateSamples.MinimalDocument}}}""";

    [Fact]
    public async Task Description_IsOptional_LimitedTo2000Characters_AndMustBeAString()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var tooLong = await PostInvalidAsync(rig, user, WithDescription($"\"{new string('q', 2001)}\""));
        Assert.Equal(["description=out-of-range"], tooLong.FieldErrors);

        var notString = await PostInvalidAsync(rig, user, WithDescription("5"));
        Assert.Equal(["description=invalid-type"], notString.FieldErrors);

        Assert.Equal(201, (await rig.PostAsync(user, WithDescription($"\"{new string('q', 2000)}\""))).Code);
        Assert.Equal(201, (await rig.PostAsync(user, WithDescription("null"))).Code);
    }

    [Fact]
    public async Task ANumberTooLargeForADouble_IsReportedAsNotFinite_NotA500()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var document = TemplateSamples.MinimalDocument.Replace("\"value\":600", "\"value\":1e999");

        var reply = await PostInvalidAsync(rig, Guid.NewGuid(), Request("Enorme", "run", document));

        Assert.Equal(["document.nodes[0].duration.value=not-finite"], reply.FieldErrors);
    }

    [Theory]
    [InlineData("null", "sport=required")]
    [InlineData("\"bike\"", "sport=unknown-value")]
    [InlineData("\"RUN\"", "sport=unknown-value")]
    [InlineData("1", "sport=invalid-type")]
    [InlineData("\"swim\"", "sport=sport-mismatch")]
    [InlineData("\"multisport\"", "sport=sport-mismatch")]
    public async Task Sport_MustBeAKnownValue_EqualToTheDocumentSport(string sportJson, string expected)
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var body = $$"""{"name":"S","sport":{{sportJson}},"document":{{TemplateSamples.MinimalDocument}}}""";

        var reply = await PostInvalidAsync(rig, Guid.NewGuid(), body);

        Assert.Equal([expected], reply.FieldErrors);
    }

    [Fact]
    public async Task Sport_Missing_IsRequired()
    {
        await using var rig = await TemplateRig.StartAsync(db);

        var reply = await PostInvalidAsync(rig, Guid.NewGuid(), $$"""{"name":"S","document":{{TemplateSamples.MinimalDocument}}}""");

        Assert.Equal(["sport=required"], reply.FieldErrors);
    }

    [Theory]
    [InlineData("", "document=required")]
    [InlineData(",\"document\":null", "document=required")]
    [InlineData(",\"document\":\"x\"", "document=invalid-type")]
    [InlineData(",\"document\":[]", "document=invalid-type")]
    [InlineData(",\"document\":5", "document=invalid-type")]
    public async Task Document_MustBeAnObject(string documentPart, string expected)
    {
        await using var rig = await TemplateRig.StartAsync(db);

        var reply = await PostInvalidAsync(rig, Guid.NewGuid(), $$"""{"name":"S","sport":"run"{{documentPart}}}""");

        Assert.Equal([expected], reply.FieldErrors);
    }

    // ---------- documento: lettura stretta del Core ----------

    [Theory]
    [InlineData("""{"schemaVersion":1,"sport":"run","nodes":[{"type":"step","kind":"work","duration":{"kind":"time","value":60}}],"extra":1}""")]
    [InlineData("""{"schemaVersion":1,"sport":"run","nodes":[{"type":"step","kind":"work","colour":"red","duration":{"kind":"time","value":60}}]}""")]
    [InlineData("""{"schemaVersion":1,"sport":"run","nodes":[{"type":"loop","children":[]}]}""")]
    [InlineData("""{"schemaVersion":1,"sport":"run","nodes":[{"type":"step","kind":"sprint","duration":{"kind":"time","value":60}}]}""")]
    [InlineData("""{"schemaVersion":1,"sport":"run","nodes":[{"type":"step","kind":"work","duration":{"kind":"time","value":"60"}}]}""")]
    [InlineData("""{"sport":"run","nodes":[{"type":"step","kind":"work","duration":{"kind":"time","value":60}}]}""")]
    [InlineData("""{"schemaVersion":1.5,"sport":"run","nodes":[]}""")]
    [InlineData("""{"schemaVersion":1,"sport":"run","nodes":[{"type":"step","kind":"work","duration":{"kind":"time","value":60},"absolute":{"unit":"furlong","min":1,"max":2}}]}""")]
    public async Task AnInvalidDocumentShape_IsRejectedByTheStrictReader_With_InvalidDocument(string document)
    {
        await using var rig = await TemplateRig.StartAsync(db);

        var reply = await PostInvalidAsync(rig, Guid.NewGuid(), Request("Strano", "run", document));

        Assert.Equal("validation-failed", reply.ProblemCode);
        Assert.Equal(["document=invalid-document"], reply.FieldErrors);
        Assert.DoesNotContain("colour", reply.Body, StringComparison.Ordinal);   // nomi e valori ricevuti non si ripetono
        Assert.DoesNotContain("furlong", reply.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASchemaVersionOtherThan1_IsOutOfRange_OnTheDocumentField()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var document = TemplateSamples.MinimalDocument.Replace("\"schemaVersion\":1", "\"schemaVersion\":2");

        var reply = await PostInvalidAsync(rig, Guid.NewGuid(), Request("V2", "run", document));

        Assert.Equal(["document.schemaVersion=out-of-range"], reply.FieldErrors);
    }

    [Fact]
    public async Task InvalidRequests_NeverStoreAnything()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        await PostInvalidAsync(rig, user, Request("", "run", TemplateSamples.MinimalDocument));
        await PostInvalidAsync(rig, user, "{ not json");
        await PostInvalidAsync(rig, user, Request("Strano", "run", """{"schemaVersion":1,"sport":"run","nodes":[],"x":1}"""));

        Assert.Equal(0L, await TrainingPlanSql.ScalarAsync(db, "SELECT count(*) FROM training_plan.workout_templates WHERE user_id = @u", ("u", user)));
    }

    // ---------- corpo ----------

    [Theory]
    [InlineData("")]
    [InlineData("{ not json")]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("null")]
    [InlineData("42")]
    public async Task ABodyThatIsNotAJsonObject_Is400InvalidBody(string body)
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var reply = await rig.SendAsync(user, HttpMethod.Post, "/templates", body);

        Assert.Equal(400, reply.Code);
        Assert.Equal("application/problem+json", reply.ContentType);
        Assert.Equal("invalid-body", reply.ProblemCode);
    }

    [Fact]
    public async Task ATooLargeBody_Is400InvalidBody_AndNothingIsRead_ForPostAndPut()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateAsync(user, TemplateSamples.Ac001("Piccolo"));
        var huge = $$"""{"name":"Grande","sport":"run","description":"{{new string('x', BodyLimit)}}","document":{{TemplateSamples.MinimalDocument}}}""";
        Assert.True(Encoding.UTF8.GetByteCount(huge) > BodyLimit);

        var post = await rig.PostAsync(user, huge);
        var put = await rig.PutAsync(user, created.Id, huge, created.ETag);

        Assert.Equal(400, post.Code);
        Assert.Equal("invalid-body", post.ProblemCode);
        Assert.Equal(400, put.Code);
        Assert.Equal("invalid-body", put.ProblemCode);
        Assert.Equal("\"1\"", (await rig.GetAsync(user, $"/templates/{created.Id}")).ETag);
    }

    [Fact]
    public async Task ABodyJustUnderTheLimit_IsAccepted_ByTheBodyReader()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        // Un documento di 200 step con etichette lunghe (circa 60 KB) sta ampiamente nel limite.
        var label = new string('e', 200);
        var steps = string.Join(",", Enumerable.Repeat($$"""{"type":"step","kind":"work","duration":{"kind":"time","value":60},"label":"{{label}}"}""", 200));

        var reply = await rig.PostAsync(Guid.NewGuid(), Request("Grande ma valido", "run", Run(steps)));

        Assert.Equal(201, reply.Code);
    }

    [Fact]
    public async Task AVeryDeeplyNestedBody_Is400InvalidBody_NotA500()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var deep = new StringBuilder();
        for (var i = 0; i < 500; i++)
        {
            deep.Append("{\"children\":[");
        }

        deep.Append("[]");
        for (var i = 0; i < 500; i++)
        {
            deep.Append("]}");
        }

        var reply = await rig.PostAsync(Guid.NewGuid(), $$"""{"name":"x","sport":"run","document":{{deep}}}""");

        Assert.Equal(400, reply.Code);
        Assert.Equal("invalid-body", reply.ProblemCode);
    }

    [Fact]
    public async Task PutValidation_UsesTheSameRules_AndMalformedBodiesAre400BeforeAnyWrite()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateAsync(user, TemplateSamples.Ac001("Base"));
        var document = Run($$"""{"type":"repeat","repetitions":100,"children":[{{Step()}}]}""");

        var invalid = await rig.PutAsync(user, created.Id, Request("Base", "run", document), created.ETag);
        var malformed = await rig.PutAsync(user, created.Id, "{ nope", created.ETag);
        var mismatch = await rig.PutAsync(user, created.Id, Request("Base", "ride", TemplateSamples.MinimalDocument), created.ETag);

        Assert.Equal(["document.nodes[0].repetitions=out-of-range"], invalid.FieldErrors);
        Assert.Equal("invalid-body", malformed.ProblemCode);
        Assert.Equal(["sport=sport-mismatch"], mismatch.FieldErrors);
        Assert.Equal("\"1\"", (await rig.GetAsync(user, $"/templates/{created.Id}")).ETag);
    }

    // ---------- caratteri non ammessi (NUL, surrogate non accoppiate) ----------

    private static string WithLabel(string labelJson) =>
        $$"""{"schemaVersion":1,"sport":"run","nodes":[{"type":"step","kind":"work","duration":{"kind":"time","value":60},"label":{{labelJson}}}]}""";

    /// <summary>Casi: (campo atteso nel corpo, corpo). Il NUL e' rifiutato dal validatore; una surrogata isolata dal lettore del documento.</summary>
    public static TheoryData<string, string, string> InvalidTextCases()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var (kind, escape) in new[] { ("nul", "\\u0000"), ("high", "\\ud800"), ("low", "\\udc00") })
        {
            var text = $"\"a{escape}b\"";
            data.Add($"name-{kind}", $$"""{"name":{{text}},"sport":"run","document":{{TemplateSamples.MinimalDocument}}}""", "name=invalid-type");
            data.Add($"description-{kind}", $$"""{"name":"N","sport":"run","description":{{text}},"document":{{TemplateSamples.MinimalDocument}}}""", "description=invalid-type");
            data.Add(
                $"label-{kind}",
                $$"""{"name":"N","sport":"run","document":{{WithLabel(text)}}}""",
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

        var reply = await PostInvalidAsync(rig, user, body);

        Assert.Equal("validation-failed", reply.ProblemCode);
        Assert.Equal([expected], reply.FieldErrors);
        Assert.Equal(0L, await TrainingPlanSql.ScalarAsync(db, "SELECT count(*) FROM training_plan.workout_templates WHERE user_id = @u", ("u", user)));
        Assert.NotEmpty(caseName);
    }

    [Theory]
    [MemberData(nameof(InvalidTextCases))]
    public async Task InvalidCharacters_AreRejectedWith400_OnPut_AndTheRowAndVersionAreUnchanged(string caseName, string body, string expected)
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateAsync(user, TemplateSamples.Ac001("Intatto"));

        var reply = await rig.PutAsync(user, created.Id, body, created.ETag);

        Assert.Equal(400, reply.Code);
        Assert.Equal([expected], reply.FieldErrors);
        var read = await rig.GetAsync(user, $"/templates/{created.Id}");
        Assert.Equal("\"1\"", read.ETag);
        Assert.Equal("Intatto", read.Json.GetProperty("name").GetString());
        Assert.NotEmpty(caseName);
    }

    [Fact]
    public async Task InvalidCharacters_InTheSportOrAPropertyName_Are400_NotA500()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var sport = await PostInvalidAsync(rig, user, $$"""{"name":"N","sport":"r\ud800n","document":{{TemplateSamples.MinimalDocument}}}""");
        Assert.Equal(["sport=invalid-type"], sport.FieldErrors);

        var property = await PostInvalidAsync(rig, user, $$"""{"name":"N","sport":"run","x\ud800":1,"document":{{TemplateSamples.MinimalDocument}}}""");
        Assert.Equal(["body=unknown-field"], property.FieldErrors);
    }

    [Fact]
    public async Task AnEmoji_ASurrogatePair_IsAcceptedInNameDescriptionAndLabel_AndRoundTrips()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        const string emoji = "\uD83C\uDFC3";
        var document = TemplateSamples.MinimalDocument.Replace("\"kind\":\"work\",", "\"kind\":\"work\",\"label\":" + TemplateSamples.Name("via " + emoji) + ",");

        var created = await rig.CreateAsync(user, TemplateSamples.Body("Corsa " + emoji, "run", document, "veloce " + emoji));
        var read = await rig.GetAsync(user, $"/templates/{created.Id}");

        Assert.Equal("Corsa " + emoji, read.Json.GetProperty("name").GetString());
        Assert.Equal("veloce " + emoji, read.Json.GetProperty("description").GetString());
        Assert.Equal("via " + emoji, read.Json.GetProperty("document").GetProperty("nodes")[0].GetProperty("label").GetString());
        var put = await rig.PutAsync(user, created.Id, TemplateSamples.Body("Ancora " + emoji, "run", document), created.ETag);
        Assert.Equal(200, put.Code);
    }
}
