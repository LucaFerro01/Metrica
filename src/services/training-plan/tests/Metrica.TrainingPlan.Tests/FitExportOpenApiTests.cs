using System.Text.Json;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>Documento OpenAPI delle esportazioni FIT: operazioni con nome stabile, risposta binaria, intestazioni e codici di errore documentati.</summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "FitExport")]
public sealed class FitExportOpenApiTests(TimescaleFixture db)
{
    internal static readonly (string Path, string Method, string OperationId, string[] Statuses)[] Operations =
    [
        ("/templates/{id}/export.fit", "get", "ExportTemplateFit", ["200", "400", "401", "404", "422", "500"]),
        ("/calendar/entries/{id}/export.fit", "get", "ExportCalendarEntryFit", ["200", "400", "401", "404", "422", "500"]),
    ];

    private static readonly string[] Codes = ["segment-required", "invalid-segment", "segment-not-applicable", "too-many-steps", "unresolved-target", "thresholds-missing", "analytics-unavailable"];

    private async Task<JsonElement> LoadAsync()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        return JsonDocument.Parse(await rig.Http.GetStringAsync("/openapi/v1.json")).RootElement.Clone();
    }

    [Fact]
    public async Task BothExportOperations_AreDocumented_WithABinaryResponseTheHeadersAndTheProblemCodes()
    {
        var root = await LoadAsync();

        foreach (var (path, method, operationId, statuses) in Operations)
        {
            var operation = root.GetProperty("paths").GetProperty(path).GetProperty(method);
            Assert.Equal(operationId, operation.GetProperty("operationId").GetString());
            Assert.Equal(["Export"], operation.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
            Assert.False(string.IsNullOrWhiteSpace(operation.GetProperty("summary").GetString()));
            var description = operation.GetProperty("description").GetString()!;
            foreach (var code in Codes)
            {
                Assert.Contains(code, description, StringComparison.Ordinal);
            }

            Assert.Contains("bearer", operation.GetProperty("security").GetRawText(), StringComparison.OrdinalIgnoreCase);
            var responses = operation.GetProperty("responses");
            foreach (var status in statuses)
            {
                Assert.True(responses.TryGetProperty(status, out var response), $"{operationId}: manca la risposta {status}");
                if (status != "401")
                {
                    Assert.False(string.IsNullOrWhiteSpace(response.GetProperty("description").GetString()), $"{operationId} {status}: manca la descrizione");
                }
            }

            foreach (var status in new[] { "400", "404", "422", "500" })
            {
                Assert.Contains("ProblemDetails", responses.GetProperty(status).GetRawText());
            }

            var ok = responses.GetProperty("200");
            var schema = ok.GetProperty("content").GetProperty("application/octet-stream").GetProperty("schema");
            Assert.Equal("string", schema.GetProperty("type").GetString());
            Assert.Equal("binary", schema.GetProperty("format").GetString());
            var headers = ok.GetProperty("headers");
            foreach (var header in new[] { "Content-Disposition", "X-Metrica-Export-Warnings", "Cache-Control", "ETag" })
            {
                Assert.True(headers.TryGetProperty(header, out var h), $"{operationId}: manca l'intestazione {header}");
                Assert.False(string.IsNullOrWhiteSpace(h.GetProperty("description").GetString()));
            }

            Assert.Contains("250", description, StringComparison.Ordinal);
            Assert.Contains("soglie attuali", description, StringComparison.Ordinal);
            Assert.Contains("no-store", description, StringComparison.Ordinal);
            var segment = operation.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "segment");
            Assert.Equal("query", segment.GetProperty("in").GetString());
            Assert.False(segment.TryGetProperty("required", out var required) && required.GetBoolean());
            Assert.Equal("integer", segment.GetProperty("schema").GetProperty("type").GetString());
            Assert.Equal(0, segment.GetProperty("schema").GetProperty("minimum").GetInt32());
        }
    }
}
