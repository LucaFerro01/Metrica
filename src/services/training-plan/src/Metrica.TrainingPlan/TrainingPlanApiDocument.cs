using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.OpenApi;

namespace Metrica.TrainingPlan;

/// <summary>
/// Documento OpenAPI del servizio. Intestazione, schema di sicurezza Bearer (JWT con audience <c>metrica-training-plan</c>) su ogni operazione,
/// e per i template: il filtro <c>sport</c> come enumerazione, <c>If-Match</c> obbligatorio nelle modifiche, le intestazioni <c>ETag</c> e
/// <c>Location</c> nelle risposte e il documento degli step come oggetto. Nessun esempio: il documento descrive la forma, mai dati del piano.
/// </summary>
public static class TrainingPlanApiDocument
{
    private const string BearerScheme = "Bearer";

    private static readonly string[] ETagResponses = [TemplateEndpoints.CreateOperation + ":201", TemplateEndpoints.GetOperation + ":200", TemplateEndpoints.ReplaceOperation + ":200"];

    private static readonly string[] IfMatchOperations = [TemplateEndpoints.ReplaceOperation, TemplateEndpoints.DeleteOperation];

    public static OpenApiOptions AddTrainingPlanApiDocument(this OpenApiOptions options)
    {
        // Il documento degli step e' l'unico JsonElement delle API: nome stabile e leggibile nel client generato.
        options.CreateSchemaReferenceId = type => type.Type == typeof(JsonElement) ? "WorkoutDocument" : OpenApiOptions.CreateDefaultSchemaReferenceId(type);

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
            if (context.JsonTypeInfo.Type == typeof(JsonElement))
            {
                schema.Type = JsonSchemaType.Object;
                schema.Description = "Documento degli step: schemaVersion, sport e nodes (sport singolo) oppure segments (multisport).";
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
            }

            if (IfMatchOperations.Contains(name))
            {
                operation.Parameters ??= [];
                operation.Parameters.Add(new OpenApiParameter
                {
                    Name = "If-Match",
                    In = ParameterLocation.Header,
                    Required = true,
                    Description = "ETag forte letto con il template (un intero tra virgolette, ad esempio \"3\"); '*' non e' accettato.",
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
                        Description = "Versione del template come ETag forte (un intero tra virgolette).",
                        Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                    };
                    if (name == TemplateEndpoints.CreateOperation)
                    {
                        concrete.Headers["Location"] = new OpenApiHeader
                        {
                            Description = "Percorso del template creato, relativo al servizio.",
                            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                        };
                    }
                }
            }

            return Task.CompletedTask;
        });
    }
}
