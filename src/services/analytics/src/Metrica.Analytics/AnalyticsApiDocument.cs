using System.Text.Json.Nodes;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.OpenApi;

namespace Metrica.Analytics;

/// <summary>
/// Completa il documento OpenAPI per il client generato: le date dei parametri di query (<c>on</c>, <c>from</c>, <c>to</c>, <c>aFrom</c>, ...:
/// gli handler le leggono come testo per rispondere con i propri errori) con il formato <c>date</c> e l'obbligatorieta' dove la richiesta la esige,
/// le enumerazioni di <c>period</c> e <c>sport</c>, l'elenco <c>ids</c> (testo obbligatorio) del carico di piu' attivita', l'elenco delle metriche nel parametro di percorso <c>metric</c> e il tipo del campo
/// <c>value</c> della richiesta di scrittura del profilo (numero o stringa) e dei valori della spiegazione di una proposta (numero o stringa). Nessun esempio: il documento descrive la forma, mai dati del profilo.
/// </summary>
public static class AnalyticsApiDocument
{
    private static readonly string[] OnOperations = [ProfileEndpoints.GetProfileOperation, ZoneEndpoints.GetZonesOperation];

    private static readonly string[] MetricOperations = [ZoneEndpoints.PutZonesOperation, ZoneEndpoints.DeleteZonesOperation];

    // Parametri di data delle letture per operazione; l'elenco dice quali sono obbligatori (gli altri sono facoltativi).
    private static readonly Dictionary<string, (string[] Required, string[] Optional)> DateParameters = new()
    {
        [ReadEndpoints.GetLoadOperation] = (["from", "to"], []),
        [ReadEndpoints.GetSummariesOperation] = (["from", "to"], []),
        [ReadEndpoints.GetEstimatesOperation] = ([], ["from", "to"]),
        [ReadEndpoints.GetComparisonOperation] = (["aFrom", "aTo", "bFrom", "bTo"], []),
    };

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

            // La spiegazione di una proposta e' un oggetto libero di codici: ogni valore e' un numero o un testo.
            if (context.JsonPropertyInfo?.DeclaringType == typeof(ProposalEntry) && context.JsonPropertyInfo.Name == "explanation")
            {
                schema.AdditionalProperties = new OpenApiSchema
                {
                    OneOf =
                    [
                        new OpenApiSchema { Type = JsonSchemaType.Number },
                        new OpenApiSchema { Type = JsonSchemaType.String },
                    ],
                };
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
                else if (DateParameters.TryGetValue(name, out var dates) && (dates.Required.Contains(parameter.Name) || dates.Optional.Contains(parameter.Name)))
                {
                    parameter.Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "date" };
                    parameter.Required = dates.Required.Contains(parameter.Name);
                }
                else if (parameter.Name == "period" && name == ReadEndpoints.GetSummariesOperation)
                {
                    parameter.Schema = EnumSchema(ReadQuery.Periods);
                    parameter.Required = true;
                }
                else if (parameter.Name == "sport" && name == ReadEndpoints.GetLoadOperation)
                {
                    parameter.Schema = EnumSchema(ReadQuery.Sports);
                    parameter.Required = false;
                }
                else if (parameter.Name == "ids" && name == ReadEndpoints.GetActivityLoadBatchOperation)
                {
                    parameter.Schema = new OpenApiSchema { Type = JsonSchemaType.String };
                    parameter.Required = true;
                    parameter.Description = "Da 1 a 100 identificativi di attivita' (GUID canonici) separati da virgola, senza spazi.";
                }
                else if (parameter.Name == "metric" && MetricOperations.Contains(name))
                {
                    parameter.Schema = EnumSchema(ZoneMetricCatalog.All.Select(m => m.Metric));
                }
            }

            return Task.CompletedTask;
        });
    }

    private static OpenApiSchema EnumSchema(IEnumerable<string> values) => new()
    {
        Type = JsonSchemaType.String,
        Enum = [.. values.Select(v => (JsonNode)JsonValue.Create(v)!)],
    };
}
