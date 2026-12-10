using System.Text.Json.Nodes;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.OpenApi;

namespace Metrica.Analytics;

/// <summary>
/// Completa il documento OpenAPI per il client generato: la data del parametro <c>on</c> (che gli handler leggono come testo per rispondere con
/// i propri errori), l'elenco delle metriche nel parametro di percorso <c>metric</c> e il tipo del campo <c>value</c> della richiesta di
/// scrittura del profilo (numero o stringa). Nessun esempio: il documento descrive la forma, mai dati del profilo.
/// </summary>
public static class AnalyticsApiDocument
{
    private static readonly string[] OnOperations = [ProfileEndpoints.GetProfileOperation, ZoneEndpoints.GetZonesOperation];

    private static readonly string[] MetricOperations = [ZoneEndpoints.PutZonesOperation, ZoneEndpoints.DeleteZonesOperation];

    public static OpenApiOptions AddAnalyticsApiDocument(this OpenApiOptions options)
    {
        options.AddSchemaTransformer((schema, context, _) =>
        {
            if (context.JsonTypeInfo.Type == typeof(object) && context.JsonPropertyInfo?.DeclaringType == typeof(ProfileValueRequest))
            {
                schema.Type = null;
                schema.OneOf =
                [
                    new OpenApiSchema { Type = JsonSchemaType.Number },
                    new OpenApiSchema { Type = JsonSchemaType.String },
                ];
            }

            return Task.CompletedTask;
        });

        return options.AddOperationTransformer((operation, context, _) =>
        {
            var name = context.Description.ActionDescriptor.EndpointMetadata.OfType<IEndpointNameMetadata>().FirstOrDefault()?.EndpointName;
            if (name is null || operation.Parameters is null)
            {
                return Task.CompletedTask;
            }

            foreach (var parameter in operation.Parameters.OfType<OpenApiParameter>())
            {
                if (parameter.Name == "on" && OnOperations.Contains(name))
                {
                    parameter.Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "date" };
                }
                else if (parameter.Name == "metric" && MetricOperations.Contains(name))
                {
                    parameter.Schema = new OpenApiSchema
                    {
                        Type = JsonSchemaType.String,
                        Enum = [.. ZoneMetricCatalog.All.Select(m => (JsonNode)JsonValue.Create(m.Metric)!)],
                    };
                }
            }

            return Task.CompletedTask;
        });
    }
}
