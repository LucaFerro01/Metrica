using Npgsql;
using Xunit;

namespace Metrica.TestInfrastructure;

/// <summary>
/// Sottocomandi <c>migrate</c> e <c>healthcheck</c> di un servizio con database, provati sul processo vero (REQ-017, AC-003,
/// DEC-006, DEC-015). Ogni classe derivata ha un proprio PostgreSQL, quindi parte da un database senza migrazioni.
/// </summary>
public abstract class MigrateCommandTests(TimescaleFixture database) : IClassFixture<TimescaleFixture>
{
    /// <summary>Nome del dll del servizio, per esempio <c>Metrica.Identity</c>.</summary>
    protected abstract string AssemblyName { get; }

    /// <summary>Nome in <c>ConnectionStrings</c>.</summary>
    protected abstract string ConnectionName { get; }

    /// <summary>Schema del servizio, che è anche il nome del ruolo senza <c>_svc</c>.</summary>
    protected abstract string Schema { get; }

    /// <summary>Migrazioni presenti nel repository per il contesto del servizio.</summary>
    protected abstract IReadOnlyList<string> Migrations(string connectionString);

    private string Key => $"ConnectionStrings:{ConnectionName}";

    private string Variable => $"ConnectionStrings__{ConnectionName}";

    [Fact]
    public async Task Migrate_applica_lo_schema_da_file_di_segreto_senza_porte_ne_NATS_e_si_puo_ripetere()
    {
        var connectionString = database.ConnectionStringFor(Schema);
        var expected = Migrations(connectionString);
        Assert.NotEmpty(expected);
        Assert.Empty(await AppliedAsync());

        // Come in produzione: la stringa arriva da un file di segreto, l'unico montato per `migrate`.
        var secrets = Directory.CreateTempSubdirectory("metrica-segreti-");
        using var http = ServiceProcess.OccupyPort();
        using var nats = ServiceProcess.OccupyPort();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(secrets.FullName, Variable), connectionString);
            var settings = Settings(http.LocalEndpoint.ToString()!, ServiceProcess.PortOf(nats));
            settings["METRICA_SECRETS_DIR"] = secrets.FullName;

            var first = await RunAsync("Production", settings, "migrate");

            Assert.True(first.ExitCode == 0, first.Output);
            Assert.Equal(expected, await AppliedAsync());
            Assert.DoesNotContain($"dev_only_{Schema}", first.Output, StringComparison.Ordinal);

            var second = await RunAsync("Production", settings, "migrate");

            Assert.True(second.ExitCode == 0, second.Output);
            Assert.Equal(expected, await AppliedAsync());
            Assert.False(nats.Pending(), "migrate non deve collegarsi a NATS.");
        }
        finally
        {
            secrets.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Migrate_con_database_irraggiungibile_o_password_errata_fallisce_senza_scrivere_la_password(bool reachable)
    {
        var password = $"sintetica-{Guid.NewGuid():N}";
        var builder = new NpgsqlConnectionStringBuilder(database.ConnectionStringFor(Schema)) { Password = password };
        if (!reachable)
        {
            builder.Host = "127.0.0.1";
            builder.Port = ServiceProcess.ClosedPort();
        }

        var run = await RunWithConnectionAsync(builder.ConnectionString);

        Assert.True(run.ExitCode == 1, $"Uscita {run.ExitCode}:\n{run.Output}");
        Assert.DoesNotContain(password, run.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Migrate_con_stringa_malformata_non_ne_scrive_i_pezzi()
    {
        // Una password con ';' non protetta: il resto diventa una "chiave" sconosciuta, che Npgsql riporta nel messaggio.
        var fragment = $"sintetica{Guid.NewGuid():N}";

        var run = await RunWithConnectionAsync($"Host=127.0.0.1;Username=u;Password=abc;{fragment}=1");

        Assert.True(run.ExitCode == 1, $"Uscita {run.ExitCode}:\n{run.Output}");
        Assert.DoesNotContain(fragment, run.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Production", "migrate")]
    [InlineData("Development", "migrate")]
    [InlineData("Production", null)]
    public async Task Senza_stringa_di_connessione_migrate_e_avvio_falliscono_nominando_la_chiave(string environment, string? command)
    {
        using var nats = ServiceProcess.OccupyPort();
        var settings = Settings($"127.0.0.1:{ServiceProcess.ClosedPort()}", ServiceProcess.PortOf(nats));
        settings[Variable] = " ";   // vince anche su appsettings.Development.json

        var run = await RunAsync(environment, settings, command is null ? [] : [command]);

        Assert.True(run.ExitCode != 0, run.Output);
        Assert.Contains(Key, run.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(200, 0)]
    [InlineData(503, 1)]
    public async Task Healthcheck_esce_secondo_la_risposta_di_health_ready(int status, int exitCode)
    {
        await using var stub = await HealthStub.StartAsync(status);
        var settings = Settings($"127.0.0.1:{ServiceProcess.ClosedPort()}", ServiceProcess.ClosedPort());
        settings["Kestrel__Endpoints__Http__Url"] = stub.Url;
        settings[Variable] = database.ConnectionStringFor(Schema);

        Assert.DoesNotContain(new Uri(stub.Url).Port, Enumerable.Range(5080, 6));   // non sulle porte dei servizi

        var run = await RunAsync("Production", settings, "healthcheck");

        Assert.True(run.ExitCode == exitCode, $"Uscita {run.ExitCode}:\n{run.Output}");
    }

    private Task<ServiceRun> RunWithConnectionAsync(string connectionString)
    {
        var settings = Settings($"127.0.0.1:{ServiceProcess.ClosedPort()}", ServiceProcess.ClosedPort());
        settings[Variable] = connectionString;
        return RunAsync("Production", settings, "migrate");
    }

    private static Dictionary<string, string> Settings(string http, int natsPort) => new()
    {
        ["Kestrel__Endpoints__Http__Url"] = $"http://{http}",
        ["Nats__Url"] = $"nats://127.0.0.1:{natsPort}",
    };

    private Task<ServiceRun> RunAsync(string environment, Dictionary<string, string> settings, params string[] args) =>
        ServiceProcess.RunAsync(AssemblyName, environment, settings, args);

    private async Task<List<string>> AppliedAsync()
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var exists = new NpgsqlCommand("SELECT to_regclass(@table) IS NOT NULL", connection);
        exists.Parameters.AddWithValue("table", $"{Schema}.\"__EFMigrationsHistory\"");
        if (!(bool)(await exists.ExecuteScalarAsync())!)
        {
            return [];
        }

        // La prima colonna è l'identificativo, qualunque sia la convenzione dei nomi del contesto.
        await using var command = new NpgsqlCommand($"SELECT * FROM {Schema}.\"__EFMigrationsHistory\" ORDER BY 1", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var applied = new List<string>();
        while (await reader.ReadAsync())
        {
            applied.Add(reader.GetString(0));
        }

        return applied;
    }
}
