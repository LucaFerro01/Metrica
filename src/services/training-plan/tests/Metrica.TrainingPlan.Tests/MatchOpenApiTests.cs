using System.Text.Json;
using System.Text.RegularExpressions;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Documento OpenAPI di <c>training-plan</c> per l'abbinamento: operazioni con nome stabile, <c>If-Match</c> obbligatorio nelle modifiche, <c>ETag</c> nelle risposte,
/// codici di errore e motivi dell'aderenza documentati, schemi con tutti i campi obbligatori e gli assenti tipizzati come <c>null</c>.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "MatchApi")]
public sealed partial class MatchOpenApiTests(TimescaleFixture db)
{
    internal static readonly (string Path, string Method, string OperationId, string[] Statuses)[] Operations =
    [
        ("/calendar/entries/{id}/match", "get", "GetEntryMatch", ["200", "401", "404", "500"]),
        ("/calendar/entries/{id}/match", "put", "PutEntryMatch", ["200", "400", "401", "404", "409", "422", "428", "500"]),
        ("/calendar/entries/{id}/match", "delete", "DeleteEntryMatch", ["200", "400", "401", "404", "409", "428", "500"]),
        ("/activities/{activityId}/match", "get", "GetActivityMatch", ["200", "401", "404"]),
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
    public async Task EveryMatchOperation_HasAStableNameSummaryDescriptionTagAndTheDocumentedResponses()
    {
        var (root, _) = await LoadAsync();

        foreach (var (path, method, operationId, statuses) in Operations)
        {
            var operation = root.GetProperty("paths").GetProperty(path).GetProperty(method);
            Assert.Equal(operationId, operation.GetProperty("operationId").GetString());
            Assert.False(string.IsNullOrWhiteSpace(operation.GetProperty("summary").GetString()), $"{operationId}: manca il riassunto");
            Assert.False(string.IsNullOrWhiteSpace(operation.GetProperty("description").GetString()), $"{operationId}: manca la descrizione");
            Assert.Equal(["Match"], operation.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
            var responses = operation.GetProperty("responses");
            foreach (var status in statuses)
            {
                Assert.True(responses.TryGetProperty(status, out var response), $"{operationId}: manca la risposta {status}");
                if (status != "401")
                {
                    Assert.False(string.IsNullOrWhiteSpace(response.GetProperty("description").GetString()), $"{operationId} {status}: manca la descrizione");
                }
            }

            if (method == "put")
            {
                Assert.Contains("ValidationProblem", responses.GetProperty("400").GetRawText());
            }

            foreach (var status in new[] { "404", "409", "422", "428", "500" }.Where(s => responses.TryGetProperty(s, out _)))
            {
                Assert.Contains("ProblemDetails", responses.GetProperty(status).GetRawText());
            }

            Assert.Contains("bearer", operation.GetProperty("security").GetRawText(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task TheModificationsRequireIfMatch_AndTheEntryResponsesDeclareTheETag()
    {
        var (root, _) = await LoadAsync();
        var paths = root.GetProperty("paths");

        foreach (var method in new[] { "put", "delete" })
        {
            var operation = paths.GetProperty("/calendar/entries/{id}/match").GetProperty(method);
            var ifMatch = operation.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "If-Match");
            Assert.Equal("header", ifMatch.GetProperty("in").GetString());
            Assert.True(ifMatch.GetProperty("required").GetBoolean());
        }

        foreach (var method in new[] { "get", "put", "delete" })
        {
            var headers = paths.GetProperty("/calendar/entries/{id}/match").GetProperty(method).GetProperty("responses").GetProperty("200").GetProperty("headers");
            Assert.True(headers.TryGetProperty("ETag", out var etag), $"{method}: manca ETag");
            Assert.Equal(["string"], TypeNames(etag.GetProperty("schema")));
        }

        Assert.DoesNotContain("If-Match", paths.GetProperty("/calendar/entries/{id}/match").GetProperty("get").GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("If-Match", paths.GetProperty("/activities/{activityId}/match").GetProperty("get").GetRawText(), StringComparison.Ordinal);

        var activityId = paths.GetProperty("/activities/{activityId}/match").GetProperty("get").GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "activityId");
        Assert.Equal(("path", "uuid"), (activityId.GetProperty("in").GetString(), activityId.GetProperty("schema").GetProperty("format").GetString()));
        foreach (var (path, _, _, _) in Operations)
        {
            Assert.DoesNotContain("userId", paths.GetProperty(path).GetRawText(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task TheErrorCodesAndTheAdherenceReasons_AreDocumentedInTheDescriptions()
    {
        var (root, _) = await LoadAsync();
        var paths = root.GetProperty("paths");

        string Description(string path, string method) => paths.GetProperty(path).GetProperty(method).GetProperty("description").GetString()!;
        var get = Description("/calendar/entries/{id}/match", "get");
        foreach (var token in new[]
        {
            "none", "automatic", "manual", "dissolved", "notMatchable", "auto-same-day-tolerance", "athlete-choice", "athlete-dissolved", "manual-replaced",
            "activity-reassigned", "entry-moved", "sport-changed", "multisport", "thresholds-missing", "not-computed", "planned-load-unavailable", "timeout",
            "server-error", "network", "invalid-response", "unauthorized", "durationRatio", "loadUnavailableReason",
        })
        {
            Assert.Contains(token, get, StringComparison.Ordinal);
        }

        var put = Description("/calendar/entries/{id}/match", "put");
        foreach (var token in new[] { "activity-not-candidate", "activity-not-found", "entry-not-found", "version-conflict", "invalid-if-match", "precondition-required", "sport-mismatch", "outside-window", "multisport", "36" })
        {
            Assert.Contains(token, put, StringComparison.Ordinal);
        }

        var delete = Description("/calendar/entries/{id}/match", "delete");
        foreach (var token in new[] { "no-active-match", "version-conflict", "athlete-dissolved" })
        {
            Assert.Contains(token, delete, StringComparison.Ordinal);
        }

        var activity = Description("/activities/{activityId}/match", "get");
        foreach (var token in new[] { "50", "activity-not-found", "isCurrent", "matchState" })
        {
            Assert.Contains(token, activity, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Schemas_HaveStableNames_EveryResponseFieldIsRequired_AndAbsentOnesAreTypedAsNull()
    {
        var (root, _) = await LoadAsync();
        var schemas = root.GetProperty("components").GetProperty("schemas");
        var names = schemas.EnumerateObject().Select(p => p.Name).ToList();

        string[] responseSchemas =
        [
            "EntryMatchResponse", "MatchExplanationInfo", "MatchAdherence", "VolumeAdherence", "LoadAdherence", "ActivityMatchResponse", "ActivityMatchCurrent",
            "ActivityMatchCandidate", "AdherenceSummary",
        ];
        foreach (var name in responseSchemas.Append("ActivityMatchRequest"))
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
            ("EntryMatchResponse", "notMatchableReason"), ("EntryMatchResponse", "dissolvedReason"), ("EntryMatchResponse", "activityId"), ("EntryMatchResponse", "adherence"),
            ("MatchExplanationInfo", "score"), ("MatchExplanationInfo", "criterion"), ("MatchAdherence", "load"), ("MatchAdherence", "loadUnavailableReason"),
            ("VolumeAdherence", "durationRatio"), ("VolumeAdherence", "distanceRatio"), ("LoadAdherence", "ratio"), ("ActivityMatchResponse", "match"),
            ("ActivityMatchCandidate", "score"),
        })
        {
            Assert.True(IsNullable(schemas.GetProperty(schema).GetProperty("properties").GetProperty(field)), $"{schema}.{field} deve ammettere null");
        }

        Assert.Equal(["activityId"], schemas.GetProperty("ActivityMatchRequest").GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.Equal("uuid", schemas.GetProperty("EntryMatchResponse").GetProperty("properties").GetProperty("entryId").GetProperty("format").GetString());
        Assert.Equal("date", schemas.GetProperty("ActivityMatchCandidate").GetProperty("properties").GetProperty("day").GetProperty("format").GetString());
        Assert.Equal(["adherence", "dissolvedReason"], new[] { "adherence", "dissolvedReason" }.Where(f => schemas.GetProperty("CalendarEntryItem").GetProperty("properties").TryGetProperty(f, out _)).Order(StringComparer.Ordinal));
        Assert.True(schemas.GetProperty("CalendarEntryItem").GetProperty("properties").TryGetProperty("matchState", out _));
    }

    [GeneratedRegex(@"\d+$")]
    private static partial Regex TrailingDigits();
}
