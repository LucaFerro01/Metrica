using System.Text.Json;
using System.Text.RegularExpressions;
using Metrica.TestInfrastructure;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Documento OpenAPI di <c>analytics</c> (REQ-023): operazioni con nome stabile, riassunto e descrizione, codici di risposta e schemi degli
/// errori documentati, schemi con tutti i campi obbligatori (come li legge il client generato), nessun esempio con dati e nessun
/// parametro di identita'.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Api")]
public sealed partial class ApiOpenApiTests(TimescaleFixture db, NatsFixture nats)
{
    private static readonly (string Path, string Method, string OperationId, string[] Statuses)[] Operations =
    [
        ("/profile", "get", "GetProfile", ["200", "400", "401"]),
        ("/profile/values", "put", "PutProfileValue", ["200", "201", "400", "401"]),
        ("/profile/values/{id}", "delete", "DeleteProfileValue", ["204", "401", "404", "409"]),
        ("/profile/proposals", "get", "ListProposals", ["200", "401"]),
        ("/profile/proposals/{id}/confirm", "post", "ConfirmProposal", ["200", "401", "404", "409"]),
        ("/profile/proposals/{id}/reject", "post", "RejectProposal", ["200", "401", "404", "409"]),
        ("/zones", "get", "GetZones", ["200", "400", "401"]),
        ("/zones/{metric}", "put", "PutZones", ["200", "400", "401"]),
        ("/zones/{metric}", "delete", "DeleteZones", ["204", "400", "401"]),
        ("/load/settings", "get", "GetLoadSettings", ["200", "401"]),
        ("/load/settings", "put", "PutLoadSettings", ["200", "400", "401"]),
        ("/status", "get", "GetStatus", ["200", "401"]),
        ("/activities/{activityId}/metrics", "get", "GetActivityMetrics", ["200", "401", "404"]),
        ("/activities/load", "get", "GetActivityLoadBatch", ["200", "400", "401", "500"]),
        ("/load", "get", "GetLoad", ["200", "400", "401", "500"]),
        ("/summaries", "get", "GetSummaries", ["200", "400", "401", "500"]),
        ("/records", "get", "GetRecords", ["200", "401"]),
        ("/estimates", "get", "GetEstimates", ["200", "400", "401"]),
        ("/compare", "get", "GetComparison", ["200", "400", "401", "500"]),
    ];

    private async Task<(JsonElement Root, string Raw)> LoadAsync()
    {
        await using var rig = await ApiRig.StartAsync(db, nats);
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
            foreach (var status in statuses)
            {
                Assert.True(operation.GetProperty("responses").TryGetProperty(status, out var response), $"{operationId}: manca la risposta {status}");
                if (status is not ("204" or "401"))
                {
                    Assert.False(string.IsNullOrWhiteSpace(response.GetProperty("description").GetString()), $"{operationId} {status}: manca la descrizione");
                }
            }

            // Le risposte che portano errori per campo puntano allo schema dedicato, le altre al ProblemDetails.
            var responses = operation.GetProperty("responses");
            if (responses.TryGetProperty("400", out var bad))
            {
                Assert.Contains(method == "get" ? "ProblemDetails" : "ValidationProblem", bad.GetRawText());
            }

            foreach (var status in new[] { "404", "409", "500" }.Where(s => responses.TryGetProperty(s, out _)))
            {
                Assert.Contains("ProblemDetails", responses.GetProperty(status).GetRawText());
            }
        }

        Assert.Equal(Operations.Length, root.GetProperty("paths").EnumerateObject().Sum(p => p.Value.EnumerateObject().Count()));
    }

    [Fact]
    public async Task Schemas_HaveStableNames_AndEveryResponseFieldIsRequired_WithNullableOnesTypedAsNull()
    {
        var (root, _) = await LoadAsync();
        var schemas = root.GetProperty("components").GetProperty("schemas");
        var names = schemas.EnumerateObject().Select(p => p.Name).ToList();

        foreach (var name in new[]
        {
            "ProfileResponse", "ProfileKindState", "ProfileValueEntry", "ProposalEntry", "ProposalList", "ProposalConfirmation",
            "ZonesResponse", "ZoneSet", "ZoneBandEntry", "LoadSettingsResponse", "ProfileValueRequest", "ZoneLimitsRequest",
            "LoadSettingsRequest", "ValidationProblem", "FieldError", "ProblemDetails", "StatusResponse",
            "ActivityMetricsResponse", "ActivityLoadEntry", "ActivityLoadBatchEntry", "ActivityZoneEntry", "ActivityRecordEntry", "ActivitySampleEntry", "OmissionEntry",
            "AnomalyReportEntry", "LoadResponse", "LoadDayEntry", "SummariesResponse", "PeriodSummaryEntry", "SummaryTotalsEntry",
            "SportSummaryEntry", "CompareResponse", "DateRangeEntry", "TotalsComparisonEntry", "MetricComparisonEntry", "SportComparisonEntry",
            "RecordsResponse", "RecordEntry", "EstimatesResponse", "Vo2maxEstimateEntry", "Vo2maxPointEntry", "FtpEstimateEntry",
            "TdeeEstimateEntry", "TdeeDayEntry", "FormulaSport", "SummaryPeriod",
        })
        {
            Assert.Contains(name, names);
        }

        Assert.DoesNotContain(names, n => TrailingDigits().IsMatch(n) || n.EndsWith("Dto", StringComparison.OrdinalIgnoreCase));
        foreach (var name in new[]
        {
            "ProfileResponse", "ProfileKindState", "ProfileValueEntry", "ProposalEntry", "ProposalList", "ProposalConfirmation",
            "ZonesResponse", "ZoneSet", "ZoneBandEntry", "LoadSettingsResponse", "ValidationProblem", "FieldError", "StatusResponse",
            "ActivityMetricsResponse", "ActivityLoadEntry", "ActivityLoadBatchEntry", "ActivityZoneEntry", "ActivityRecordEntry", "ActivitySampleEntry", "OmissionEntry",
            "AnomalyReportEntry", "LoadResponse", "LoadDayEntry", "SummariesResponse", "PeriodSummaryEntry", "SummaryTotalsEntry",
            "SportSummaryEntry", "CompareResponse", "DateRangeEntry", "TotalsComparisonEntry", "MetricComparisonEntry", "SportComparisonEntry",
            "RecordsResponse", "RecordEntry", "EstimatesResponse", "Vo2maxEstimateEntry", "Vo2maxPointEntry", "FtpEstimateEntry",
            "TdeeEstimateEntry", "TdeeDayEntry",
        })
        {
            AssertAllRequired(schemas, name);
        }

        foreach (var (schema, field) in new[]
        {
            ("ProfileKindState", "inForce"), ("ProfileKindState", "unit"), ("ProfileValueEntry", "valueNumber"), ("ProfileValueEntry", "valueText"),
            ("ProposalEntry", "decidedAt"), ("ZoneSet", "method"), ("ZoneSet", "omittedReason"), ("ZoneSet", "zones"),
            ("ZoneBandEntry", "lowerBound"), ("ZoneBandEntry", "upperBound"),
            ("ActivityMetricsResponse", "load"), ("ActivityMetricsResponse", "normalizedPower"), ("ActivityMetricsResponse", "intensityFactor"),
            ("ActivityMetricsResponse", "pacePer100m"), ("ActivityMetricsResponse", "vo2maxSample"), ("ActivityMetricsResponse", "energySample"),
            ("LoadResponse", "sport"), ("LoadResponse", "seriesStart"), ("MetricComparisonEntry", "percentChange"),
            ("RecordEntry", "value"), ("RecordEntry", "activityId"), ("RecordEntry", "day"), ("RecordEntry", "omittedReason"),
            ("Vo2maxEstimateEntry", "omittedReason"), ("Vo2maxEstimateEntry", "latest"), ("Vo2maxEstimateEntry", "confidence"),
            ("FtpEstimateEntry", "omittedReason"), ("FtpEstimateEntry", "watts"), ("FtpEstimateEntry", "sourceActivityId"), ("FtpEstimateEntry", "confidence"),
            ("TdeeEstimateEntry", "omittedReason"),
        })
        {
            var property = schemas.GetProperty(schema).GetProperty("properties").GetProperty(field);
            var nullable = TypeNames(property).Contains("null")
                || (property.TryGetProperty("oneOf", out var oneOf) && oneOf.EnumerateArray().Any(o => TypeNames(o).Contains("null")))
                || (property.TryGetProperty("anyOf", out var anyOf) && anyOf.EnumerateArray().Any(o => TypeNames(o).Contains("null")));
            Assert.True(nullable, $"{schema}.{field} deve ammettere null");
        }

        // GET /status: stato come enumerazione di stringhe (idle|recomputing), conteggio e versione come interi; nessun dato personale.
        var statusProperties = schemas.GetProperty("StatusResponse").GetProperty("properties");
        Assert.Equal(["algorithmVersion", "openJobs", "state"], statusProperties.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["integer"], TypeNames(statusProperties.GetProperty("openJobs")));
        Assert.Equal(["integer"], TypeNames(statusProperties.GetProperty("algorithmVersion")));
        var stateSchema = statusProperties.GetProperty("state");
        if (stateSchema.TryGetProperty("$ref", out var stateRef))
        {
            stateSchema = schemas.GetProperty(stateRef.GetString()![(stateRef.GetString()!.LastIndexOf('/') + 1)..]);
        }

        Assert.Equal(["idle", "recomputing"], stateSchema.GetProperty("enum").EnumerateArray().Select(e => e.GetString()!));

        Assert.Equal(["string"], TypeNames(schemas.GetProperty("ProfileValueEntry").GetProperty("properties").GetProperty("validFrom")));
        Assert.Equal("date", schemas.GetProperty("ProfileValueEntry").GetProperty("properties").GetProperty("validFrom").GetProperty("format").GetString());
        Assert.Equal("date", schemas.GetProperty("ProfileResponse").GetProperty("properties").GetProperty("asOf").GetProperty("format").GetString());
        Assert.Contains("#/components/schemas/FieldError", schemas.GetProperty("ValidationProblem").GetProperty("properties").GetProperty("errors").GetRawText());

        // Richieste: i nomi dei campi sono quelli letti dal servizio.
        Assert.Equal(["kind", "validFrom", "value"], schemas.GetProperty("ProfileValueRequest").GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["limits"], schemas.GetProperty("ZoneLimitsRequest").GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.Equal(["atlDays", "ctlDays"], schemas.GetProperty("LoadSettingsRequest").GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        var value = schemas.GetProperty("ProfileValueRequest").GetProperty("properties").GetProperty("value");
        Assert.True(value.TryGetProperty("oneOf", out _), value.GetRawText());
        Assert.Equal(["number", "string"], value.GetProperty("oneOf").EnumerateArray().Select(o => TypeNames(o).Single()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ProposalExplanation_IsAnObjectWhoseValuesAreNumbersOrStrings()
    {
        var (root, _) = await LoadAsync();
        var explanation = root.GetProperty("components").GetProperty("schemas").GetProperty("ProposalEntry").GetProperty("properties").GetProperty("explanation");

        Assert.Equal(["object"], TypeNames(explanation));
        var values = explanation.GetProperty("additionalProperties");
        Assert.Equal(["number", "string"], values.GetProperty("oneOf").EnumerateArray().Select(o => TypeNames(o).Single()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Parameters_AreTyped_AndNoOperationTakesAUserIdentity()
    {
        var (root, raw) = await LoadAsync();
        var paths = root.GetProperty("paths");

        var on = paths.GetProperty("/profile").GetProperty("get").GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "on");
        Assert.Equal("query", on.GetProperty("in").GetString());
        Assert.True(!on.TryGetProperty("required", out var required) || !required.GetBoolean());
        Assert.Equal("date", on.GetProperty("schema").GetProperty("format").GetString());
        var zonesOn = paths.GetProperty("/zones").GetProperty("get").GetProperty("parameters").EnumerateArray().Single();
        Assert.Equal("on", zonesOn.GetProperty("name").GetString());
        var metric = paths.GetProperty("/zones/{metric}").GetProperty("put").GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "metric");
        Assert.Equal("path", metric.GetProperty("in").GetString());
        Assert.Equal(["hr", "power", "run_pace", "swim_pace"], metric.GetProperty("schema").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
        // Letture: date come `date`, obbligatorie dove la richiesta le esige; periodo e sport come enumerazioni.
        foreach (var (path, names) in new[]
        {
            ("/load", new[] { "from", "to" }),
            ("/summaries", new[] { "from", "to" }),
            ("/compare", new[] { "aFrom", "aTo", "bFrom", "bTo" }),
        })
        {
            var parameters = paths.GetProperty(path).GetProperty("get").GetProperty("parameters").EnumerateArray().ToList();
            foreach (var name in names)
            {
                var parameter = parameters.Single(p => p.GetProperty("name").GetString() == name);
                Assert.Equal("query", parameter.GetProperty("in").GetString());
                Assert.True(parameter.TryGetProperty("required", out var isRequired) && isRequired.GetBoolean(), $"{path}?{name} deve essere obbligatorio");
                Assert.Equal("date", parameter.GetProperty("schema").GetProperty("format").GetString());
            }
        }

        var estimates = paths.GetProperty("/estimates").GetProperty("get").GetProperty("parameters").EnumerateArray().ToList();
        Assert.Equal(["from", "to"], estimates.Select(p => p.GetProperty("name").GetString()!).Order(StringComparer.Ordinal));
        Assert.All(estimates, p =>
        {
            Assert.True(!p.TryGetProperty("required", out var optional) || !optional.GetBoolean());
            Assert.Equal("date", p.GetProperty("schema").GetProperty("format").GetString());
        });
        var period = paths.GetProperty("/summaries").GetProperty("get").GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "period");
        Assert.True(period.GetProperty("required").GetBoolean());
        Assert.Equal(["week", "month"], period.GetProperty("schema").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
        var sport = paths.GetProperty("/load").GetProperty("get").GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "sport");
        Assert.True(!sport.TryGetProperty("required", out var sportRequired) || !sportRequired.GetBoolean());
        Assert.Equal(["run", "ride", "swim", "other"], sport.GetProperty("schema").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
        var activity = paths.GetProperty("/activities/{activityId}/metrics").GetProperty("get").GetProperty("parameters").EnumerateArray().Single();
        Assert.Equal(("activityId", "path", "uuid"), (activity.GetProperty("name").GetString(), activity.GetProperty("in").GetString(), activity.GetProperty("schema").GetProperty("format").GetString()));

        foreach (var path in new[] { "/profile/values/{id}", "/profile/proposals/{id}/confirm", "/profile/proposals/{id}/reject" })
        {
            var id = paths.GetProperty(path).EnumerateObject().Single().Value.GetProperty("parameters").EnumerateArray().Single();
            Assert.Equal(("id", "path"), (id.GetProperty("name").GetString(), id.GetProperty("in").GetString()));
            Assert.Equal("uuid", id.GetProperty("schema").GetProperty("format").GetString());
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
                Assert.NotEqual("header", parameter.GetProperty("in").GetString());
            }
        }

        Assert.DoesNotContain("userid", paths.GetRawText(), StringComparison.OrdinalIgnoreCase);

        // Nessun esempio, predefinito o valore reale: il documento descrive la forma, mai dati del profilo.
        Assert.DoesNotContain("\"example\"", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("\"examples\"", raw, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\d+$")]
    private static partial Regex TrailingDigits();
}
