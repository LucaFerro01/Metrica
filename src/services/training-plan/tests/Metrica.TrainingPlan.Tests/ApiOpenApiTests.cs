using System.Text.Json;
using System.Text.RegularExpressions;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Documento OpenAPI di <c>training-plan</c> per i template: operazioni con nome stabile, riassunto, descrizione e tag, codici di risposta
/// e schemi degli errori documentati, <c>If-Match</c> obbligatorio nelle modifiche, intestazioni <c>ETag</c> e <c>Location</c> nelle risposte,
/// schema di sicurezza Bearer, nessun parametro di identita' e nessun esempio con dati.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Templates")]
public sealed partial class ApiOpenApiTests(TimescaleFixture db)
{
    private static readonly (string Path, string Method, string OperationId, string[] Statuses)[] Operations =
    [
        ("/templates", "get", "ListTemplates", ["200", "400", "401", "500"]),
        ("/templates", "post", "CreateTemplate", ["201", "400", "401", "409", "500"]),
        ("/templates/{id}", "get", "GetTemplate", ["200", "401", "404", "500"]),
        ("/templates/{id}", "put", "ReplaceTemplate", ["200", "400", "401", "404", "409", "428"]),
        ("/templates/{id}", "delete", "DeleteTemplate", ["204", "400", "401", "404", "409", "428"]),
    ];

    private async Task<(JsonElement Root, string Raw)> LoadAsync()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var raw = await rig.Http.GetStringAsync("/openapi/v1.json");
        return (JsonDocument.Parse(raw).RootElement.Clone(), raw);
    }

    private static List<string> TypeNames(JsonElement schema) =>
        !schema.TryGetProperty("type", out var type)
            ? []
            : type.ValueKind == JsonValueKind.Array ? [.. type.EnumerateArray().Select(t => t.GetString()!)] : [type.GetString()!];

    private static void AssertAllRequired(JsonElement schemas, string name)
    {
        var node = schemas.GetProperty(name);
        var properties = node.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToList();
        Assert.True(node.TryGetProperty("required", out var required), $"{name}: manca 'required'");
        Assert.Equal(properties, required.EnumerateArray().Select(r => r.GetString()!).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task EveryOperation_HasAStableNameSummaryDescriptionTagAndTheDocumentedResponses()
    {
        var (root, _) = await LoadAsync();

        foreach (var (path, method, operationId, statuses) in Operations)
        {
            var operation = root.GetProperty("paths").GetProperty(path).GetProperty(method);
            Assert.Equal(operationId, operation.GetProperty("operationId").GetString());
            Assert.False(string.IsNullOrWhiteSpace(operation.GetProperty("summary").GetString()), $"{operationId}: manca il riassunto");
            Assert.False(string.IsNullOrWhiteSpace(operation.GetProperty("description").GetString()), $"{operationId}: manca la descrizione");
            Assert.NotEmpty(operation.GetProperty("tags").EnumerateArray());
            var responses = operation.GetProperty("responses");
            foreach (var status in statuses)
            {
                Assert.True(responses.TryGetProperty(status, out var response), $"{operationId}: manca la risposta {status}");
                if (status is not ("204" or "401"))
                {
                    Assert.False(string.IsNullOrWhiteSpace(response.GetProperty("description").GetString()), $"{operationId} {status}: manca la descrizione");
                }
            }

            // Gli errori per campo puntano allo schema dedicato; gli altri al ProblemDetails.
            if (method is "post" or "put")
            {
                Assert.Contains("ValidationProblem", responses.GetProperty("400").GetRawText());
            }

            foreach (var status in new[] { "404", "409", "428", "500" }.Where(s => responses.TryGetProperty(s, out _)))
            {
                Assert.Contains("ProblemDetails", responses.GetProperty(status).GetRawText());
            }

            Assert.Contains("bearer", operation.GetProperty("security").GetRawText(), StringComparison.OrdinalIgnoreCase);
        }

        // Nessuna operazione oltre a quelle dei template, del calendario, dei piani, dell'abbinamento e dell'esportazione FIT (le altre aree arrivano nei task successivi).
        Assert.Equal(Operations.Length + CalendarOpenApiTests.Operations.Length + PlanOpenApiTests.Operations.Length + MatchOpenApiTests.Operations.Length + FitExportOpenApiTests.Operations.Length + DashboardOpenApiTests.Operations.Length + IcsOpenApiTests.Operations.Length, root.GetProperty("paths").EnumerateObject().Sum(p => p.Value.EnumerateObject().Count()));
        var scheme = root.GetProperty("components").GetProperty("securitySchemes").EnumerateObject().Single();
        Assert.Equal("http", scheme.Value.GetProperty("type").GetString());
        Assert.Equal("bearer", scheme.Value.GetProperty("scheme").GetString());
    }

    [Fact]
    public async Task WritesRequireIfMatch_AndResponsesDeclareETagAndLocation()
    {
        var (root, _) = await LoadAsync();
        var paths = root.GetProperty("paths");

        foreach (var method in new[] { "put", "delete" })
        {
            var parameters = paths.GetProperty("/templates/{id}").GetProperty(method).GetProperty("parameters").EnumerateArray().ToList();
            var ifMatch = parameters.Single(p => p.GetProperty("name").GetString() == "If-Match");
            Assert.Equal("header", ifMatch.GetProperty("in").GetString());
            Assert.True(ifMatch.GetProperty("required").GetBoolean());
            Assert.Contains("428", paths.GetProperty("/templates/{id}").GetProperty(method).GetProperty("responses").GetRawText());
        }

        foreach (var (path, method, status) in new[] { ("/templates", "post", "201"), ("/templates/{id}", "get", "200"), ("/templates/{id}", "put", "200") })
        {
            var headers = paths.GetProperty(path).GetProperty(method).GetProperty("responses").GetProperty(status).GetProperty("headers");
            Assert.True(headers.TryGetProperty("ETag", out var etag), $"{method} {path}: manca ETag");
            Assert.Equal(["string"], TypeNames(etag.GetProperty("schema")));
        }

        Assert.True(paths.GetProperty("/templates").GetProperty("post").GetProperty("responses").GetProperty("201").GetProperty("headers").TryGetProperty("Location", out _));
    }

    [Fact]
    public async Task Schemas_HaveStableNames_AndEveryResponseFieldIsRequired_WithNullableOnesTypedAsNull()
    {
        var (root, _) = await LoadAsync();
        var schemas = root.GetProperty("components").GetProperty("schemas");
        var names = schemas.EnumerateObject().Select(p => p.Name).ToList();

        string[] responseSchemas =
        [
            "TemplateResponse", "TemplateSummary", "TemplateListResponse", "TemplateDetailResponse", "AnalyticsStatus", "ResolvedTemplate",
            "ResolvedSegmentEntry", "ResolvedStepEntry", "ResolvedTargetEntry", "StepLoadEntry", "PlannedTotalsEntry", "PartialReasonEntry",
            "ValidationProblem", "FieldError",
        ];
        foreach (var name in responseSchemas.Append("TemplateRequest").Append("ProblemDetails"))
        {
            Assert.Contains(name, names);
        }

        Assert.DoesNotContain(names, n => TrailingDigits().IsMatch(n) || n.EndsWith("Dto", StringComparison.OrdinalIgnoreCase));
        foreach (var name in responseSchemas)
        {
            AssertAllRequired(schemas, name);
        }

        foreach (var (schema, field) in new[]
        {
            ("TemplateResponse", "description"), ("TemplateSummary", "description"), ("TemplateSummary", "durationSeconds"), ("TemplateSummary", "distanceMeters"),
            ("TemplateDetailResponse", "description"), ("AnalyticsStatus", "reason"), ("PlannedTotalsEntry", "durationSeconds"), ("PlannedTotalsEntry", "distanceMeters"),
            ("PlannedTotalsEntry", "loadTss"), ("ResolvedStepEntry", "target"), ("ResolvedStepEntry", "unresolvedReason"), ("ResolvedStepEntry", "load"),
            ("ResolvedStepEntry", "basis"), ("ResolvedTargetEntry", "min"), ("ResolvedTargetEntry", "max"), ("StepLoadEntry", "tss"), ("ResolvedSegmentEntry", "sport"),
            ("ResolvedSegmentEntry", "transitionSeconds"),
        })
        {
            var property = schemas.GetProperty(schema).GetProperty("properties").GetProperty(field);
            var nullable = TypeNames(property).Contains("null")
                || (property.TryGetProperty("oneOf", out var oneOf) && oneOf.EnumerateArray().Any(o => TypeNames(o).Contains("null")))
                || (property.TryGetProperty("anyOf", out var anyOf) && anyOf.EnumerateArray().Any(o => TypeNames(o).Contains("null")));
            Assert.True(nullable, $"{schema}.{field} deve ammettere null");
        }

        // Richiesta: i nomi dei campi sono quelli letti dal servizio, e il documento e' un oggetto.
        Assert.Equal(["description", "document", "name", "sport"], schemas.GetProperty("TemplateRequest").GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["object"], TypeNames(schemas.GetProperty("WorkoutDocument")));
        foreach (var owner in new[] { "TemplateRequest", "TemplateResponse", "TemplateDetailResponse" })
        {
            Assert.Equal("#/components/schemas/WorkoutDocument", schemas.GetProperty(owner).GetProperty("properties").GetProperty("document").GetProperty("$ref").GetString());
        }

        Assert.Contains("#/components/schemas/FieldError", schemas.GetProperty("ValidationProblem").GetProperty("properties").GetProperty("errors").GetRawText());
        Assert.Equal("date-time", schemas.GetProperty("TemplateResponse").GetProperty("properties").GetProperty("createdAt").GetProperty("format").GetString());
        Assert.Equal("uuid", schemas.GetProperty("TemplateResponse").GetProperty("properties").GetProperty("id").GetProperty("format").GetString());
    }

    [Fact]
    public async Task Parameters_AreTyped_AndNoOperationTakesAUserIdentity()
    {
        var (root, raw) = await LoadAsync();
        var paths = root.GetProperty("paths");

        var sport = paths.GetProperty("/templates").GetProperty("get").GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "sport");
        Assert.Equal("query", sport.GetProperty("in").GetString());
        Assert.True(!sport.TryGetProperty("required", out var required) || !required.GetBoolean());
        Assert.Equal(["run", "ride", "swim", "multisport"], sport.GetProperty("schema").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));

        foreach (var method in new[] { "get", "put", "delete" })
        {
            var id = paths.GetProperty("/templates/{id}").GetProperty(method).GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "id");
            Assert.Equal(("path", "uuid"), (id.GetProperty("in").GetString(), id.GetProperty("schema").GetProperty("format").GetString()));
        }

        foreach (var operation in paths.EnumerateObject().SelectMany(p => p.Value.EnumerateObject()))
        {
            if (!operation.Value.TryGetProperty("parameters", out var parameters))
            {
                continue;
            }

            foreach (var parameter in parameters.EnumerateArray())
            {
                Assert.DoesNotContain("user", parameter.GetProperty("name").GetString()!, StringComparison.OrdinalIgnoreCase);
                if (parameter.GetProperty("in").GetString() == "header")
                {
                    Assert.Equal("If-Match", parameter.GetProperty("name").GetString());
                }
            }
        }

        Assert.DoesNotContain("userid", paths.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"example\"", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("\"examples\"", raw, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\d+$")]
    private static partial Regex TrailingDigits();
}
