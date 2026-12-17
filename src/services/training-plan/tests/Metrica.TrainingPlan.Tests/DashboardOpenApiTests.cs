using System.Text.Json;
using System.Text.RegularExpressions;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Documento OpenAPI di <c>training-plan</c> per la Dashboard: operazione con nome stabile, nessun parametro (l'utente e' solo nel token), risposte documentate,
/// <c>Cache-Control: no-store</c>, schemi con tutti i campi obbligatori e gli assenti tipizzati come <c>null</c>, motivi e regole descritti.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Dashboard")]
public sealed partial class DashboardOpenApiTests(TimescaleFixture db)
{
    internal static readonly (string Path, string Method, string OperationId, string[] Statuses)[] Operations =
    [
        ("/dashboard", "get", "GetDashboard", ["200", "401", "500"]),
    ];

    private async Task<JsonElement> LoadAsync()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        return JsonDocument.Parse(await rig.Http.GetStringAsync("/openapi/v1.json")).RootElement.Clone();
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
    public async Task TheDashboardOperation_HasAStableNameSummaryDescriptionTagResponsesAndNoParameters()
    {
        var root = await LoadAsync();

        foreach (var (path, method, operationId, statuses) in Operations)
        {
            var operation = root.GetProperty("paths").GetProperty(path).GetProperty(method);
            Assert.Equal(operationId, operation.GetProperty("operationId").GetString());
            Assert.False(string.IsNullOrWhiteSpace(operation.GetProperty("summary").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(operation.GetProperty("description").GetString()));
            Assert.Equal(["Dashboard"], operation.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
            var responses = operation.GetProperty("responses");
            foreach (var status in statuses)
            {
                Assert.True(responses.TryGetProperty(status, out var response), $"manca la risposta {status}");
                if (status != "401")
                {
                    Assert.False(string.IsNullOrWhiteSpace(response.GetProperty("description").GetString()), $"{status}: manca la descrizione");
                }
            }

            Assert.Contains("ProblemDetails", responses.GetProperty("500").GetRawText());
            Assert.Contains("DashboardResponse", responses.GetProperty("200").GetRawText());
            Assert.Contains("bearer", operation.GetProperty("security").GetRawText(), StringComparison.OrdinalIgnoreCase);

            // Nessun input: ne' percorso, ne' query, ne' corpo, ne' identita'.
            Assert.False(operation.TryGetProperty("parameters", out var parameters) && parameters.GetArrayLength() > 0, "la Dashboard non ha parametri");
            Assert.False(operation.TryGetProperty("requestBody", out _));
            Assert.DoesNotContain("userId", operation.GetRawText(), StringComparison.OrdinalIgnoreCase);
        }

        var cache = root.GetProperty("paths").GetProperty("/dashboard").GetProperty("get").GetProperty("responses").GetProperty("200").GetProperty("headers");
        Assert.True(cache.TryGetProperty("Cache-Control", out var header), "manca Cache-Control");
        Assert.Contains("no-store", header.GetProperty("description").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheDescription_DocumentsTheWeekThePlannedAndPerformedSourcesTheReasonsUpcomingAndTheActivePlanRule()
    {
        var root = await LoadAsync();
        var description = root.GetProperty("paths").GetProperty("/dashboard").GetProperty("get").GetProperty("description").GetString()!;

        foreach (var token in new[]
        {
            "UTC", "lunedi", "domenica", "no-store", "summaries", "performedLoadUnavailableReason", "loadUnavailableReason", "thresholds-missing", "planned-load-unavailable",
            "timeout", "network", "server-error", "unauthorized", "invalid-response", "upcoming", "90", "notMatchable", "activePlan", "start_date", "stored-document-invalid",
            "CTL", "loadPartial", "matchedEntryCount",
        })
        {
            Assert.Contains(token, description, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Schemas_HaveStableNames_EveryResponseFieldIsRequired_AndAbsentOnesAreTypedAsNull()
    {
        var root = await LoadAsync();
        var schemas = root.GetProperty("components").GetProperty("schemas");
        var names = schemas.EnumerateObject().Select(p => p.Name).ToList();

        string[] responseSchemas =
        [
            "DashboardResponse", "DashboardWeek", "DashboardPlannedLoad", "DashboardPerformedLoad", "DashboardAdherence", "DashboardUpcomingItem", "DashboardActivePlan",
        ];
        foreach (var name in responseSchemas)
        {
            Assert.Contains(name, names);
            var node = schemas.GetProperty(name);
            var properties = node.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToList();
            Assert.True(node.TryGetProperty("required", out var required), $"{name}: manca 'required'");
            Assert.Equal(properties, required.EnumerateArray().Select(r => r.GetString()!).Order(StringComparer.Ordinal));
        }

        Assert.DoesNotContain(names, n => TrailingDigits().IsMatch(n) || n.EndsWith("Dto", StringComparison.OrdinalIgnoreCase));
        foreach (var (schema, field) in new[]
        {
            ("DashboardResponse", "performedLoad"), ("DashboardResponse", "performedLoadUnavailableReason"), ("DashboardResponse", "activePlan"),
            ("DashboardAdherence", "load"), ("DashboardAdherence", "loadUnavailableReason"), ("DashboardActivePlan", "goalName"), ("DashboardActivePlan", "goalDate"),
        })
        {
            Assert.True(IsNullable(schemas.GetProperty(schema).GetProperty("properties").GetProperty(field)), $"{schema}.{field} deve ammettere null");
        }

        var response = schemas.GetProperty("DashboardResponse").GetProperty("properties");
        Assert.Equal(
            ["activePlan", "adherence", "analytics", "entries", "performedLoad", "performedLoadUnavailableReason", "plannedLoad", "today", "upcoming", "week"],
            response.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("date", response.GetProperty("today").GetProperty("format").GetString());
        Assert.Contains("CalendarEntryItem", response.GetProperty("entries").GetRawText(), StringComparison.Ordinal);   // la stessa forma del calendario
        Assert.Equal("date", schemas.GetProperty("DashboardActivePlan").GetProperty("properties").GetProperty("startDate").GetProperty("format").GetString());
    }

    [GeneratedRegex(@"\d+$")]
    private static partial Regex TrailingDigits();
}
