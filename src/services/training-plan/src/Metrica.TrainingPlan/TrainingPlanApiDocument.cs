using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Metrica.TrainingPlan;

/// <summary>Intestazione del documento OpenAPI del servizio. Nessun esempio: il documento descrive la forma, mai dati del piano.</summary>
public static class TrainingPlanApiDocument
{
    public static OpenApiOptions AddTrainingPlanApiDocument(this OpenApiOptions options) =>
        options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info = new OpenApiInfo
            {
                Title = "Metrica training-plan API",
                Version = "v1",
                Description = "Piano di allenamento: allenamenti pianificati, carico pianificato e confronto con il realizzato.",
            };
            return Task.CompletedTask;
        });
}
