using System.Text.Json;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>Documento OpenAPI dell'esportazione ICS: operazione con nome stabile, parametri dell'intervallo, risposta <c>text/calendar</c>, intestazioni e codici di errore documentati.</summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "IcsExport")]
public sealed class IcsOpenApiTests(TimescaleFixture db)
{
    internal static readonly (string Path, string Method, string OperationId, string[] Statuses)[] Operations =
    [
        ("/calendar/export.ics", "get", "ExportCalendarIcs", ["200", "400", "401", "500"]),
    ];

    private async Task<JsonElement> LoadAsync()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        return JsonDocument.Parse(await rig.Http.GetStringAsync("/openapi/v1.json")).RootElement.Clone();
    }

    [Fact]
    public async Task TheIcsOperation_IsDocumented_WithTheRangeParameters_TheCalendarResponseTheHeadersAndTheProblemCodes()
    {
        var root = await LoadAsync();

        foreach (var (path, method, operationId, statuses) in Operations)
        {
            var operation = root.GetProperty("paths").GetProperty(path).GetProperty(method);
            Assert.Equal(operationId, operation.GetProperty("operationId").GetString());
            Assert.Equal(["Export"], operation.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
            Assert.False(string.IsNullOrWhiteSpace(operation.GetProperty("summary").GetString()));
            var description = operation.GetProperty("description").GetString()!;
            foreach (var text in new[] { "invalid-query", "invalid-range", "range-too-large", "stored-document-invalid", "366", "no-store", "nosniff", "metrica-calendario.ics" })
            {
                Assert.Contains(text, description, StringComparison.Ordinal);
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

            foreach (var status in new[] { "400", "500" })
            {
                Assert.Contains("ProblemDetails", responses.GetProperty(status).GetRawText());
            }

            var ok = responses.GetProperty("200");
            Assert.Equal("string", ok.GetProperty("content").GetProperty("text/calendar").GetProperty("schema").GetProperty("type").GetString());
            var headers = ok.GetProperty("headers");
            foreach (var header in new[] { "Content-Disposition", "Cache-Control", "X-Content-Type-Options" })
            {
                Assert.True(headers.TryGetProperty(header, out var h), $"{operationId}: manca l'intestazione {header}");
                Assert.False(string.IsNullOrWhiteSpace(h.GetProperty("description").GetString()));
            }

            Assert.False(headers.TryGetProperty("ETag", out _));   // il file riunisce piu' voci: nessun ETag
            foreach (var name in new[] { "from", "to" })
            {
                var parameter = operation.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == name);
                Assert.Equal("query", parameter.GetProperty("in").GetString());
                Assert.True(parameter.GetProperty("required").GetBoolean());
                Assert.Equal("date", parameter.GetProperty("schema").GetProperty("format").GetString());
            }
        }
    }

    [Fact]
    public async Task TheDocument_CountsAllTheOperationsOfTheApi_IcsIncluded()
    {
        var root = await LoadAsync();

        var count = root.GetProperty("paths").EnumerateObject().Sum(p => p.Value.EnumerateObject().Count());

        Assert.Equal(ApiOps.All.Count, count);
        Assert.Equal(
            5 /* template */ + CalendarOpenApiTests.Operations.Length + PlanOpenApiTests.Operations.Length + MatchOpenApiTests.Operations.Length
            + FitExportOpenApiTests.Operations.Length + DashboardOpenApiTests.Operations.Length + Operations.Length,
            count);
    }
}
