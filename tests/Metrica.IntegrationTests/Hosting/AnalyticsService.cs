extern alias AnalyticsApp;

namespace Metrica.IntegrationTests.Hosting;

internal sealed class AnalyticsService(IReadOnlyDictionary<string, string> settings, Microsoft.Extensions.Logging.ILoggerProvider logs)
    : ServiceHost<AnalyticsApp::Program>(settings, logs);
