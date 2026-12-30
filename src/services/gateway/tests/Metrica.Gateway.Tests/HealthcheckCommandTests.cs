using Metrica.TestInfrastructure;

namespace Metrica.Gateway.Tests;

/// <summary><c>healthcheck</c> sul processo vero del gateway, che non ha database né migrazioni (DEC-015).</summary>
public sealed class HealthcheckCommandTests
{
    [Theory]
    [InlineData(200, 0)]
    [InlineData(503, 1)]
    public async Task Healthcheck_esce_secondo_la_risposta_di_health_ready(int status, int exitCode)
    {
        await using var stub = await HealthStub.StartAsync(status);

        var run = await RunAsync(stub.Url, "healthcheck");

        Assert.True(run.ExitCode == exitCode, $"Uscita {run.ExitCode}:\n{run.Output}");
    }

    [Fact]
    public async Task Migrate_nel_gateway_fallisce_senza_avviare_il_servizio()
    {
        using var port = ServiceProcess.OccupyPort();

        var run = await RunAsync($"http://127.0.0.1:{ServiceProcess.PortOf(port)}", "migrate");

        Assert.True(run.ExitCode == 1, $"Uscita {run.ExitCode}:\n{run.Output}");
    }

    private static Task<ServiceRun> RunAsync(string url, string command) =>
        ServiceProcess.RunAsync(
            "Metrica.Gateway",
            "Production",
            new Dictionary<string, string>
            {
                ["Kestrel__Endpoints__Http__Url"] = url,
                ["Auth__Issuer"] = "https://metrica.test/api/identity",
                ["Auth__BackchannelAddress"] = "https://identity.test:8443",
                ["Bff__PublicOrigin"] = "https://metrica.test",
                ["Bff__ClientId"] = "metrica-gateway",
                ["Bff__ClientSecret"] = "segreto-sintetico-del-client-del-gateway",
            },
            [command]);
}
