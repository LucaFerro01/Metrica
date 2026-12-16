using System.Text.Json;
using System.Text.RegularExpressions;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Documento OpenAPI di <c>training-plan</c> per i piani: operazioni con nome stabile, riassunto, descrizione e tag, risposte e schemi degli errori,
/// <c>If-Match</c> obbligatorio in sostituzione, cancellazione e apply, intestazioni <c>ETag</c> e <c>Location</c>, schemi di risposta con tutti i campi obbligatori
/// e quelli assenti tipizzati come <c>null</c>, documento del piano come oggetto con nome proprio, giorni disponibili della bozza come testo o intero.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Plans")]
public sealed partial class PlanOpenApiTests(TimescaleFixture db)
{
    internal static readonly (string Path, string Method, string OperationId, string[] Statuses)[] Operations =
    [
        ("/plans", "get", "ListPlans", ["200", "401", "500"]),
        ("/plans", "post", "CreatePlan", ["201", "400", "401", "409", "500"]),
        ("/plans/draft", "post", "DraftPlan", ["200", "400", "401", "500"]),
        ("/plans/{id}", "get", "GetPlan", ["200", "401", "404", "500"]),
        ("/plans/{id}", "put", "ReplacePlan", ["200", "400", "401", "404", "409", "428", "500"]),
        ("/plans/{id}", "delete", "DeletePlan", ["204", "400", "401", "404", "409", "428"]),
        ("/plans/{id}/apply", "post", "ApplyPlan", ["200", "400", "401", "404", "409", "428", "500"]),
        ("/plans/{id}/comparison", "get", "GetPlanComparison", ["200", "400", "401", "404", "500"]),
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

    private static bool IsNullable(JsonElement property) =>
        TypeNames(property).Contains("null")
        || (property.TryGetProperty("oneOf", out var oneOf) && oneOf.EnumerateArray().Any(o => TypeNames(o).Contains("null")))
        || (property.TryGetProperty("anyOf", out var anyOf) && anyOf.EnumerateArray().Any(o => TypeNames(o).Contains("null")));

    [Fact]
    public async Task EveryPlanOperation_HasAStableNameSummaryDescriptionTagAndTheDocumentedResponses()
    {
        var (root, _) = await LoadAsync();

        foreach (var (path, method, operationId, statuses) in Operations)
        {
            var operation = root.GetProperty("paths").GetProperty(path).GetProperty(method);
            Assert.Equal(operationId, operation.GetProperty("operationId").GetString());
            Assert.False(string.IsNullOrWhiteSpace(operation.GetProperty("summary").GetString()), $"{operationId}: manca il riassunto");
            Assert.False(string.IsNullOrWhiteSpace(operation.GetProperty("description").GetString()), $"{operationId}: manca la descrizione");
            Assert.Equal(["Plans"], operation.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
            var responses = operation.GetProperty("responses");
            foreach (var status in statuses)
            {
                Assert.True(responses.TryGetProperty(status, out var response), $"{operationId}: manca la risposta {status}");
                if (status is not ("204" or "401"))
                {
                    Assert.False(string.IsNullOrWhiteSpace(response.GetProperty("description").GetString()), $"{operationId} {status}: manca la descrizione");
                }
            }

            // Le operazioni con un corpo documentano gli errori per campo con lo schema dedicato.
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
    }

    [Fact]
    public async Task ReplaceDeleteAndApply_RequireIfMatch_AndResponsesDeclareETagAndLocation()
    {
        var (root, _) = await LoadAsync();
        var paths = root.GetProperty("paths");

        foreach (var (path, method) in new[] { ("/plans/{id}", "put"), ("/plans/{id}", "delete"), ("/plans/{id}/apply", "post") })
        {
            var operation = paths.GetProperty(path).GetProperty(method);
            var ifMatch = operation.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "If-Match");
            Assert.Equal("header", ifMatch.GetProperty("in").GetString());
            Assert.True(ifMatch.GetProperty("required").GetBoolean());
            Assert.Contains("428", operation.GetProperty("responses").GetRawText());
        }

        foreach (var (path, method, status) in new[]
        {
            ("/plans", "post", "201"), ("/plans/{id}", "get", "200"), ("/plans/{id}", "put", "200"), ("/plans/{id}/apply", "post", "200"),
        })
        {
            var headers = paths.GetProperty(path).GetProperty(method).GetProperty("responses").GetProperty(status).GetProperty("headers");
            Assert.True(headers.TryGetProperty("ETag", out var etag), $"{method} {path}: manca ETag");
            Assert.Equal(["string"], TypeNames(etag.GetProperty("schema")));
        }

        Assert.True(paths.GetProperty("/plans").GetProperty("post").GetProperty("responses").GetProperty("201").GetProperty("headers").TryGetProperty("Location", out _));

        // Letture, bozza e confronto non hanno If-Match.
        foreach (var (path, method) in new[] { ("/plans", "get"), ("/plans/draft", "post"), ("/plans/{id}/comparison", "get"), ("/plans/{id}", "get") })
        {
            Assert.DoesNotContain("If-Match", paths.GetProperty(path).GetProperty(method).GetRawText(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task PathParametersAreUuids_AndNoOperationTakesAUserIdentity_NorAnExample()
    {
        var (root, raw) = await LoadAsync();
        var paths = root.GetProperty("paths");

        foreach (var (path, method, _, _) in Operations.Where(o => o.Path.Contains("{id}", StringComparison.Ordinal)))
        {
            var id = paths.GetProperty(path).GetProperty(method).GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "id");
            Assert.Equal(("path", "uuid"), (id.GetProperty("in").GetString(), id.GetProperty("schema").GetProperty("format").GetString()));
        }

        foreach (var (path, _, _, _) in Operations)
        {
            foreach (var operation in paths.GetProperty(path).EnumerateObject())
            {
                if (!operation.Value.TryGetProperty("parameters", out var all))
                {
                    continue;
                }

                foreach (var parameter in all.EnumerateArray())
                {
                    Assert.DoesNotContain("user", parameter.GetProperty("name").GetString()!, StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        Assert.DoesNotContain("\"example\"", raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Schemas_HaveStableNames_EveryResponseFieldIsRequired_AndAbsentOnesAreTypedAsNull()
    {
        var (root, _) = await LoadAsync();
        var schemas = root.GetProperty("components").GetProperty("schemas");
        var names = schemas.EnumerateObject().Select(p => p.Name).ToList();

        string[] responseSchemas =
        [
            "PlanResponse", "PlanSummary", "PlanListResponse", "PlanDraftResponse", "PlanApplyResponse", "PlanPreservedEntry", "PlanComparisonResponse",
            "PlanWeekComparison", "PlanWarning", "DraftAssumption", "AnalyticsStatus",
        ];
        foreach (var name in responseSchemas.Append("PlanRequest").Append("PlanApplyRequest").Append("PlanDraftRequest").Append("PlanDocument"))
        {
            Assert.Contains(name, names);
        }

        Assert.DoesNotContain(names, n => TrailingDigits().IsMatch(n) || n.EndsWith("Dto", StringComparison.OrdinalIgnoreCase));
        foreach (var name in responseSchemas)
        {
            var node = schemas.GetProperty(name);
            var properties = node.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToList();
            Assert.True(node.TryGetProperty("required", out var required), $"{name}: manca 'required'");
            Assert.Equal(properties, required.EnumerateArray().Select(r => r.GetString()!).Order(StringComparer.Ordinal));
        }

        foreach (var (schema, field) in new[]
        {
            ("PlanResponse", "goalName"), ("PlanResponse", "goalDate"), ("PlanResponse", "startDate"),
            ("PlanSummary", "goalName"), ("PlanSummary", "goalDate"), ("PlanSummary", "startDate"),
            ("PlanWeekComparison", "plannedTargetTss"), ("PlanWeekComparison", "plannedTargetHours"), ("PlanWeekComparison", "plannedEntriesTss"),
            ("PlanWeekComparison", "plannedEntriesHours"), ("PlanWeekComparison", "plannedTss"), ("PlanWeekComparison", "plannedTssSource"),
            ("PlanWeekComparison", "plannedHours"), ("PlanWeekComparison", "plannedHoursSource"), ("PlanWeekComparison", "performedTss"),
            ("PlanWeekComparison", "performedHours"), ("PlanWeekComparison", "tssDeviation"), ("PlanWeekComparison", "tssDeviationPercent"),
            ("PlanWeekComparison", "hoursDeviation"), ("PlanWeekComparison", "hoursDeviationPercent"), ("PlanWeekComparison", "tssAdherence"),
            ("PlanWeekComparison", "hoursAdherence"),
        })
        {
            Assert.True(IsNullable(schemas.GetProperty(schema).GetProperty("properties").GetProperty(field)), $"{schema}.{field} deve ammettere null");
        }

        // Richieste: i nomi dei campi sono quelli letti dal servizio.
        Assert.Equal(["document", "name", "sport"], schemas.GetProperty("PlanRequest").GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["startDate"], schemas.GetProperty("PlanApplyRequest").GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.Equal(
            ["availableDays", "raceDate", "raceName", "raceType", "sport", "startDate", "weeklyHours"],
            schemas.GetProperty("PlanDraftRequest").GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));

        // Il documento del piano e' un oggetto con nome proprio, distinto da quello degli step; i giorni della bozza sono testo o intero.
        Assert.Equal(["object"], TypeNames(schemas.GetProperty("PlanDocument")));
        Assert.Equal(["object"], TypeNames(schemas.GetProperty("WorkoutDocument")));
        foreach (var owner in new[] { "PlanResponse", "PlanRequest" })
        {
            Assert.Contains("#/components/schemas/PlanDocument", schemas.GetProperty(owner).GetProperty("properties").GetProperty(owner == "PlanResponse" ? "document" : "document").GetRawText());
        }

        Assert.Contains("#/components/schemas/PlanDocument", schemas.GetProperty("PlanDraftResponse").GetProperty("properties").GetProperty("plan").GetRawText());
        var day = schemas.GetProperty("PlanDraftRequest").GetProperty("properties").GetProperty("availableDays").GetProperty("items");
        if (day.TryGetProperty("$ref", out var reference))
        {
            day = schemas.GetProperty(reference.GetString()!.Split('/')[^1]);   // il giorno puo' essere inline o con nome proprio
        }

        Assert.Equal(["integer", "string"], TypeNames(day).Order(StringComparer.Ordinal));
        Assert.Equal("date", schemas.GetProperty("PlanResponse").GetProperty("properties").GetProperty("goalDate").GetRawText().Contains("\"date\"", StringComparison.Ordinal) ? "date" : "?");
        Assert.Equal("uuid", schemas.GetProperty("PlanResponse").GetProperty("properties").GetProperty("id").GetProperty("format").GetString());
        Assert.Equal("date", schemas.GetProperty("PlanApplyRequest").GetProperty("properties").GetProperty("startDate").GetProperty("format").GetString());
        Assert.Equal("date", schemas.GetProperty("PlanComparisonResponse").GetProperty("properties").GetProperty("today").GetProperty("format").GetString());
    }

    [GeneratedRegex(@"\d+$")]
    private static partial Regex TrailingDigits();
}
