extern alias TrainingPlanApp;

namespace Metrica.IntegrationTests.Hosting;

internal sealed class TrainingPlanService(IReadOnlyDictionary<string, string> settings, Microsoft.Extensions.Logging.ILoggerProvider logs)
    : ServiceHost<TrainingPlanApp::Program>(settings, logs);
