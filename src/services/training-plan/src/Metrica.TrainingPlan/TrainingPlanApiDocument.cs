using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.OpenApi;

namespace Metrica.TrainingPlan;

/// <summary>
/// Documento OpenAPI del servizio. Intestazione, schema di sicurezza Bearer (JWT con audience <c>metrica-training-plan</c>) su ogni operazione,
/// e per template, calendario e piani: il filtro <c>sport</c> come enumerazione, <c>If-Match</c> obbligatorio nelle modifiche, le intestazioni <c>ETag</c> e
/// <c>Location</c> nelle risposte e il documento degli step come oggetto. Nessun esempio: il documento descrive la forma, mai dati del piano.
/// </summary>
public static class TrainingPlanApiDocument
{
    private const string BearerScheme = "Bearer";

    private static readonly string[] ETagResponses =
    [
        TemplateEndpoints.CreateOperation + ":201", TemplateEndpoints.GetOperation + ":200", TemplateEndpoints.ReplaceOperation + ":200",
        CalendarEndpoints.CreateOperation + ":201", CalendarEndpoints.GetOperation + ":200", CalendarEndpoints.ReplaceOperation + ":200",
        CalendarEndpoints.MoveOperation + ":200", CalendarEndpoints.CopyOperation + ":201",
        PlanEndpoints.CreateOperation + ":201", PlanEndpoints.GetOperation + ":200", PlanEndpoints.ReplaceOperation + ":200", PlanEndpoints.ApplyOperation + ":200",
        MatchEndpoints.GetOperation + ":200", MatchEndpoints.PutOperation + ":200", MatchEndpoints.DeleteOperation + ":200",
    ];

    private static readonly string[] LocationResponses = [TemplateEndpoints.CreateOperation, CalendarEndpoints.CreateOperation, CalendarEndpoints.CopyOperation, PlanEndpoints.CreateOperation];

    private static readonly string[] IfMatchOperations =
    [
        TemplateEndpoints.ReplaceOperation, TemplateEndpoints.DeleteOperation,
        CalendarEndpoints.ReplaceOperation, CalendarEndpoints.DeleteOperation, CalendarEndpoints.MoveOperation, CalendarEndpoints.CopyOperation,
        PlanEndpoints.ReplaceOperation, PlanEndpoints.DeleteOperation, PlanEndpoints.ApplyOperation,
        MatchEndpoints.PutOperation, MatchEndpoints.DeleteOperation,
    ];

    private static readonly string[] DateQueryParameters = ["from", "to"];

    /// <summary>Il documento degli step, anche come proprieta' facoltativa (<c>JsonElement?</c>).</summary>
    private static bool IsDocumentType(Type type) => (Nullable.GetUnderlyingType(type) ?? type) == typeof(JsonElement);

    public static OpenApiOptions AddTrainingPlanApiDocument(this OpenApiOptions options)
    {
        // Il documento degli step e' l'unico JsonElement delle API: nome stabile e leggibile nel client generato.
        // Il documento del piano e il giorno disponibile della bozza hanno tipi propri (stesso motivo: nome stabile nel client generato).
        options.CreateSchemaReferenceId = type =>
            IsDocumentType(type.Type) ? "WorkoutDocument"
            : type.Type == typeof(PlanDocumentPayload) ? "PlanDocument"
            : type.Type == typeof(DraftDay) ? "DraftDay"
            : OpenApiOptions.CreateDefaultSchemaReferenceId(type);

        options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info = new OpenApiInfo
            {
                Title = "Metrica training-plan API",
                Version = "v1",
                Description = "Piano di allenamento: allenamenti pianificati, carico pianificato e confronto con il realizzato.",
            };
            document.Components ??= new OpenApiComponents();
            document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
            document.Components.SecuritySchemes[BearerScheme] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "JWT",
                Description = "Token di accesso firmato da identity con audience metrica-training-plan; l'utente e' il claim 'sub'.",
            };
            return Task.CompletedTask;
        });

        options.AddSchemaTransformer((schema, context, _) =>
        {
            // Il documento degli step e' un oggetto libero per OpenAPI (la sua forma e' quella di WorkoutDocumentJson, validata dal servizio).
            if (IsDocumentType(context.JsonTypeInfo.Type))
            {
                schema.Type = JsonSchemaType.Object;
                schema.Description = "Documento degli step: schemaVersion, sport e nodes (sport singolo) oppure segments (multisport).";
            }

            if (context.JsonTypeInfo.Type == typeof(PlanDocumentPayload))
            {
                schema.Type = JsonSchemaType.Object;
                schema.Description = "Documento del piano: schemaVersion, sport, goal (name, date, raceType), startDate e mesocycles (phase, microcycles con targetTss, targetHours, isRecovery e workouts).";
            }

            if (context.JsonTypeInfo.Type == typeof(DraftDay))
            {
                schema.Type = JsonSchemaType.String | JsonSchemaType.Integer;
                schema.Description = "Giorno della settimana: nome inglese (monday..sunday) oppure numero 0..6 con 0 = domenica (come DayOfWeek).";
            }

            // I giorni disponibili della bozza: l'elemento dell'array e' un testo o un intero (il tipo avvolgente non lo descrive da solo).
            if (context.JsonTypeInfo.Type == typeof(PlanDraftRequest) && schema.Properties is not null && schema.Properties.TryGetValue("availableDays", out var days))
            {
                if (days is OpenApiSchema concrete)
                {
                    concrete.Items = new OpenApiSchema
                    {
                        Type = JsonSchemaType.String | JsonSchemaType.Integer,
                        Description = "Giorno della settimana: nome inglese (monday..sunday) oppure numero 0..6 con 0 = domenica (come DayOfWeek).",
                    };
                }
            }

            return Task.CompletedTask;
        });

        return options.AddOperationTransformer((operation, context, _) =>
        {
            var name = context.Description.ActionDescriptor.EndpointMetadata.OfType<IEndpointNameMetadata>().FirstOrDefault()?.EndpointName;
            if (name is null)
            {
                return Task.CompletedTask;
            }

            operation.Security ??= [];
            operation.Security.Add(new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(BearerScheme, context.Document)] = [] });

            foreach (var parameter in (operation.Parameters ?? []).OfType<OpenApiParameter>())
            {
                if (parameter.Name == "sport" && name == TemplateEndpoints.ListOperation)
                {
                    parameter.Schema = new OpenApiSchema
                    {
                        Type = JsonSchemaType.String,
                        Enum = [.. TemplateRequestParser.Sports.Select(s => (JsonNode)JsonValue.Create(s)!)],
                    };
                    parameter.Required = false;
                }

                if (name is CalendarEndpoints.ListOperation or IcsExportEndpoints.Operation && DateQueryParameters.Contains(parameter.Name))
                {
                    parameter.Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "date" };
                    parameter.Required = true;
                    parameter.Description = "Giorno UTC nel formato yyyy-MM-dd, estremo incluso; indicato una sola volta.";
                }
            }

            if (name == DashboardEndpoints.GetOperation && operation.Responses is not null && operation.Responses.TryGetValue("200", out var dashboardOk) && dashboardOk is OpenApiResponse dashboardResponse)
            {
                dashboardResponse.Headers ??= new Dictionary<string, IOpenApiHeader>();
                dashboardResponse.Headers["Cache-Control"] = new OpenApiHeader
                {
                    Description = "no-store: dati personali, mai in una cache.",
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                };
            }

            if (name is FitExportEndpoints.TemplateOperation or FitExportEndpoints.EntryOperation)
            {
                DescribeFitExport(operation);
            }

            if (name == IcsExportEndpoints.Operation)
            {
                DescribeIcsExport(operation);
            }

            if (IfMatchOperations.Contains(name))
            {
                operation.Parameters ??= [];
                operation.Parameters.Add(new OpenApiParameter
                {
                    Name = "If-Match",
                    In = ParameterLocation.Header,
                    Required = true,
                    Description = "ETag forte letto con la risorsa (un intero tra virgolette, ad esempio \"3\"); '*' non e' accettato.",
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                });
            }

            foreach (var entry in ETagResponses.Where(e => e.StartsWith(name + ":", StringComparison.Ordinal)))
            {
                var status = entry[(name.Length + 1)..];
                if (operation.Responses is not null && operation.Responses.TryGetValue(status, out var response) && response is OpenApiResponse concrete)
                {
                    concrete.Headers ??= new Dictionary<string, IOpenApiHeader>();
                    concrete.Headers["ETag"] = new OpenApiHeader
                    {
                        Description = "Versione della risorsa come ETag forte (un intero tra virgolette).",
                        Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                    };
                    if (LocationResponses.Contains(name))
                    {
                        concrete.Headers["Location"] = new OpenApiHeader
                        {
                            Description = "Percorso della risorsa creata, relativo al servizio.",
                            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                        };
                    }
                }
            }

            return Task.CompletedTask;
        });
    }

    /// <summary>Esportazione ICS: corpo <c>text/calendar</c> e intestazioni di risposta (nome del file fisso, mai testo dell'utente).</summary>
    private static void DescribeIcsExport(OpenApiOperation operation)
    {
        if (operation.Responses is null || !operation.Responses.TryGetValue("200", out var response) || response is not OpenApiResponse ok)
        {
            return;
        }

        ok.Description = "File ICS del calendario dell'intervallo.";
        ok.Content = new Dictionary<string, OpenApiMediaType>
        {
            ["text/calendar"] = new() { Schema = new OpenApiSchema { Type = JsonSchemaType.String } },
        };
        ok.Headers ??= new Dictionary<string, IOpenApiHeader>();
        ok.Headers["Content-Disposition"] = new OpenApiHeader
        {
            Description = "attachment; filename=\"metrica-calendario.ics\" (nome fisso: nessun testo dell'utente).",
            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
        };
        ok.Headers["Cache-Control"] = new OpenApiHeader
        {
            Description = "no-store: dati personali, mai in una cache.",
            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
        };
        ok.Headers["X-Content-Type-Options"] = new OpenApiHeader
        {
            Description = "nosniff.",
            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
        };
    }

    /// <summary>Esportazione FIT: corpo binario, intestazioni di risposta e il parametro <c>segment</c> (intero da zero, facoltativo).</summary>
    private static void DescribeFitExport(OpenApiOperation operation)
    {
        foreach (var parameter in (operation.Parameters ?? []).OfType<OpenApiParameter>().Where(p => p.Name == "segment"))
        {
            parameter.Required = false;
            parameter.Schema = new OpenApiSchema { Type = JsonSchemaType.Integer, Minimum = "0" };
            parameter.Description = "Indice da zero del segmento di sport (le transizioni non contano). Obbligatorio per un multisport, non ammesso per lo sport singolo; indicato una sola volta.";
        }

        if (operation.Responses is null || !operation.Responses.TryGetValue("200", out var response) || response is not OpenApiResponse ok)
        {
            return;
        }

        ok.Description = "File FIT workout.";
        ok.Content = new Dictionary<string, OpenApiMediaType>
        {
            ["application/octet-stream"] = new() { Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" } },
        };
        ok.Headers ??= new Dictionary<string, IOpenApiHeader>();
        ok.Headers["Content-Disposition"] = new OpenApiHeader
        {
            Description = "attachment con il nome del file ripulito (filename ASCII e filename* UTF-8); mai testo dell'utente grezzo.",
            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
        };
        ok.Headers["X-Metrica-Export-Warnings"] = new OpenApiHeader
        {
            Description = "Presente solo se serve: codici separati da virgola (unresolved-target, thresholds-missing, analytics-unavailable), mai valori.",
            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
        };
        ok.Headers["Cache-Control"] = new OpenApiHeader
        {
            Description = "no-store: il file dipende dalle soglie di oggi.",
            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
        };
        ok.Headers["ETag"] = new OpenApiHeader
        {
            Description = "Versione della risorsa sorgente come ETag forte (un intero tra virgolette).",
            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
        };
    }
}
