using System.Text.Json;
using System.Text.RegularExpressions;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Documento OpenAPI di <c>training-plan</c> per il calendario: operazioni con nome stabile, riassunto, descrizione e tag, risposte e schemi degli
/// errori, <c>If-Match</c> obbligatorio nelle modifiche, intestazioni <c>ETag</c> e <c>Location</c>, parametri <c>from</c> e <c>to</c> come date,
/// schemi di risposta con tutti i campi obbligatori e quelli assenti tipizzati come <c>null</c>.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Calendar")]
public sealed partial class CalendarOpenApiTests(TimescaleFixture db)
{
    internal static readonly (string Path, string Method, string OperationId, string[] Statuses)[] Operations =
    [
        ("/calendar", "get", "ListCalendar", ["200", "400", "401", "500"]),
        ("/calendar/entries", "post", "CreateCalendarEntry", ["201", "400", "401", "404", "409", "500"]),
        ("/calendar/entries/{id}", "get", "GetCalendarEntry", ["200", "401", "404", "500"]),
        ("/calendar/entries/{id}", "put", "ReplaceCalendarEntry", ["200", "400", "401", "404", "409", "428"]),
        ("/calendar/entries/{id}", "delete", "DeleteCalendarEntry", ["204", "400", "401", "404", "409", "428"]),
        ("/calendar/entries/{id}/move", "post", "MoveCalendarEntry", ["200", "400", "401", "404", "409", "428", "500"]),
        ("/calendar/entries/{id}/copy", "post", "CopyCalendarEntry", ["201", "400", "401", "404", "409", "428", "500"]),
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
    public async Task EveryCalendarOperation_HasAStableNameSummaryDescriptionTagAndTheDocumentedResponses()
    {
        var (root, _) = await LoadAsync();

        foreach (var (path, method, operationId, statuses) in Operations)
        {
            var operation = root.GetProperty("paths").GetProperty(path).GetProperty(method);
            Assert.Equal(operationId, operation.GetProperty("operationId").GetString());
            Assert.False(string.IsNullOrWhiteSpace(operation.GetProperty("summary").GetString()), $"{operationId}: manca il riassunto");
            Assert.False(string.IsNullOrWhiteSpace(operation.GetProperty("description").GetString()), $"{operationId}: manca la descrizione");
            Assert.Equal(["Calendar"], operation.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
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
    public async Task EveryModificationOfAnEntryRequiresIfMatch_AndResponsesDeclareETagAndLocation()
    {
        var (root, _) = await LoadAsync();
        var paths = root.GetProperty("paths");

        foreach (var (path, method) in new[] { ("/calendar/entries/{id}", "put"), ("/calendar/entries/{id}", "delete"), ("/calendar/entries/{id}/move", "post"), ("/calendar/entries/{id}/copy", "post") })
        {
            var operation = paths.GetProperty(path).GetProperty(method);
            var ifMatch = operation.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "If-Match");
            Assert.Equal("header", ifMatch.GetProperty("in").GetString());
            Assert.True(ifMatch.GetProperty("required").GetBoolean());
            Assert.Contains("428", operation.GetProperty("responses").GetRawText());
        }

        foreach (var (path, method, status) in new[]
        {
            ("/calendar/entries", "post", "201"), ("/calendar/entries/{id}", "get", "200"), ("/calendar/entries/{id}", "put", "200"),
            ("/calendar/entries/{id}/move", "post", "200"), ("/calendar/entries/{id}/copy", "post", "201"),
        })
        {
            var headers = paths.GetProperty(path).GetProperty(method).GetProperty("responses").GetProperty(status).GetProperty("headers");
            Assert.True(headers.TryGetProperty("ETag", out var etag), $"{method} {path}: manca ETag");
            Assert.Equal(["string"], TypeNames(etag.GetProperty("schema")));
        }

        foreach (var (path, method) in new[] { ("/calendar/entries", "post"), ("/calendar/entries/{id}/copy", "post") })
        {
            Assert.True(paths.GetProperty(path).GetProperty(method).GetProperty("responses").GetProperty("201").GetProperty("headers").TryGetProperty("Location", out _));
        }

        // Il calendario in lettura non ha If-Match.
        Assert.DoesNotContain("If-Match", paths.GetProperty("/calendar").GetProperty("get").GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Parameters_AreTyped_FromAndToAreRequiredDates_AndNoOperationTakesAUserIdentity()
    {
        var (root, raw) = await LoadAsync();
        var paths = root.GetProperty("paths");

        var parameters = paths.GetProperty("/calendar").GetProperty("get").GetProperty("parameters").EnumerateArray().ToList();
        foreach (var name in new[] { "from", "to" })
        {
            var parameter = parameters.Single(p => p.GetProperty("name").GetString() == name);
            Assert.Equal("query", parameter.GetProperty("in").GetString());
            Assert.True(parameter.GetProperty("required").GetBoolean());
            Assert.Equal(["string"], TypeNames(parameter.GetProperty("schema")));
            Assert.Equal("date", parameter.GetProperty("schema").GetProperty("format").GetString());
        }

        foreach (var (path, method) in new[]
        {
            ("/calendar/entries/{id}", "get"), ("/calendar/entries/{id}", "put"), ("/calendar/entries/{id}", "delete"),
            ("/calendar/entries/{id}/move", "post"), ("/calendar/entries/{id}/copy", "post"),
        })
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
            "CalendarEntryResponse", "CalendarEntryDetailResponse", "CalendarListResponse", "CalendarEntryItem", "EntryMatchInfo", "PlannedLoad",
            "SegmentLoad", "CalendarDayTotals", "CalendarWeekTotals", "AnalyticsStatus", "ResolvedTemplate",
        ];
        foreach (var name in responseSchemas.Append("CalendarEntryCreateRequest").Append("CalendarEntryReplaceRequest").Append("CalendarDayRequest"))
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
            ("CalendarEntryResponse", "planId"), ("CalendarEntryResponse", "phase"), ("CalendarEntryItem", "planId"), ("CalendarEntryItem", "phase"),
            ("CalendarEntryItem", "match"), ("CalendarEntryItem", "notMatchableReason"), ("EntryMatchInfo", "score"), ("PlannedLoad", "durationSeconds"),
            ("PlannedLoad", "distanceMeters"), ("PlannedLoad", "loadTss"), ("SegmentLoad", "sport"), ("SegmentLoad", "loadTss"),
            ("CalendarEntryDetailResponse", "match"), ("CalendarEntryDetailResponse", "notMatchableReason"), ("CalendarEntryDetailResponse", "planId"),
        })
        {
            Assert.True(IsNullable(schemas.GetProperty(schema).GetProperty("properties").GetProperty(field)), $"{schema}.{field} deve ammettere null");
        }

        // Richieste: i nomi dei campi sono quelli letti dal servizio, e il documento e' l'oggetto degli step.
        Assert.Equal(["day", "document", "sport", "templateId", "title"], schemas.GetProperty("CalendarEntryCreateRequest").GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["document", "sport", "title"], schemas.GetProperty("CalendarEntryReplaceRequest").GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["day"], schemas.GetProperty("CalendarDayRequest").GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.Equal(["object"], TypeNames(schemas.GetProperty("WorkoutDocument")));
        foreach (var owner in new[] { "CalendarEntryResponse", "CalendarEntryDetailResponse" })
        {
            Assert.Equal("#/components/schemas/WorkoutDocument", schemas.GetProperty(owner).GetProperty("properties").GetProperty("document").GetProperty("$ref").GetString());
        }

        Assert.Contains("WorkoutDocument", schemas.GetProperty("CalendarEntryCreateRequest").GetProperty("properties").GetProperty("document").GetRawText());
        Assert.Equal("date", schemas.GetProperty("CalendarEntryResponse").GetProperty("properties").GetProperty("day").GetProperty("format").GetString());
        Assert.Equal("date", schemas.GetProperty("CalendarListResponse").GetProperty("properties").GetProperty("today").GetProperty("format").GetString());
        Assert.Equal("uuid", schemas.GetProperty("CalendarEntryResponse").GetProperty("properties").GetProperty("id").GetProperty("format").GetString());
    }

    [GeneratedRegex(@"\d+$")]
    private static partial Regex TrailingDigits();
}
