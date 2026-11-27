extern alias IdentityApp;

namespace Metrica.IntegrationTests.Hosting;

internal sealed class IdentityService(IReadOnlyDictionary<string, string> settings, Microsoft.Extensions.Logging.ILoggerProvider logs)
    : ServiceHost<IdentityApp::Program>(settings, logs);
