using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Metrica.TestInfrastructure;

/// <summary>Esito di un processo di servizio: codice di uscita e tutto ciò che ha scritto (stdout e stderr).</summary>
public sealed record ServiceRun(int ExitCode, string Output);

/// <summary>
/// Avvia il dll vero di un servizio, copiato accanto ai test dal riferimento al progetto, con <c>dotnet &lt;dll&gt;</c>.
/// L'ambiente del processo è ripulito dalla configurazione ereditata: vale solo quella passata dal test.
/// </summary>
public static class ServiceProcess
{
    private static readonly string[] InheritedPrefixes =
        ["ASPNETCORE_", "DOTNET_ENVIRONMENT", "METRICA_", "OTEL_", "Auth", "Bff", "ConnectionStrings", "Dev__", "Identity", "Kestrel", "Nats", "Sync", "Strava", "Logging", "Gateway",
         "ReverseProxy", "Analytics", "Otlp"];

    /// <summary>Se il processo non esce entro <paramref name="timeout"/> lo si termina e il test fallisce con ciò che ha scritto.</summary>
    public static async Task<ServiceRun> RunAsync(
        string assemblyName,
        string environment,
        IReadOnlyDictionary<string, string> settings,
        string[] args,
        TimeSpan? timeout = null)
    {
        var dll = Path.Combine(AppContext.BaseDirectory, $"{assemblyName}.dll");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(dll);
        foreach (var argument in args)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var key in start.Environment.Keys.ToList())
        {
            if (InheritedPrefixes.Any(prefix => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                start.Environment.Remove(key);
            }
        }

        start.Environment["DOTNET_ENVIRONMENT"] = environment;
        // Cartella che non esiste: nessun segreto della macchina di prova entra nel processo.
        start.Environment["METRICA_SECRETS_DIR"] = Path.Combine(Path.GetTempPath(), $"metrica-nessun-segreto-{Guid.NewGuid():N}");
        foreach (var (key, value) in settings)
        {
            start.Environment[key] = value;
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Processo non avviato.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        var limit = timeout ?? TimeSpan.FromSeconds(60);
        using var cancellation = new CancellationTokenSource(limit);
        try
        {
            await process.WaitForExitAsync(cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw new TimeoutException(
                $"'{assemblyName} {string.Join(' ', args)}' non è uscito entro {limit.TotalSeconds:0} s. Uscita:\n{await output}{await error}");
        }

        return new ServiceRun(process.ExitCode, await output + await error);
    }

    /// <summary>Listener su loopback che occupa una porta: chi prova ad ascoltarci fallisce e le connessioni restano in coda.</summary>
    public static TcpListener OccupyPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    public static int PortOf(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    /// <summary>Porta di loopback su cui (in questo momento) non ascolta nessuno.</summary>
    public static int ClosedPort()
    {
        using var listener = OccupyPort();
        return PortOf(listener);
    }
}
