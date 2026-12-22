using System.Net;
using Npgsql;
using Metrica.IntegrationTests.Files;
using Metrica.IntegrationTests.Support;
using Metrica.TestInfrastructure;

namespace Metrica.IntegrationTests.Scenarios;

/// <summary>
/// AC-008 (REQ-023): <c>activities_svc</c> non legge ne' scrive nello schema <c>ingestion</c> e <c>ingestion_svc</c> non legge ne'
/// scrive in <c>activities</c> (tabelle, hypertable, inbox, chunk), con i ruoli e i grant dello script di init REALE. Ogni ruolo
/// opera invece sul proprio schema (controllo positivo con le stesse istruzioni: senza, il test passerebbe a vuoto).
/// </summary>
[Collection(E2eCollection.Name)]
public sealed class SchemaIsolationTests(TimescaleFixture db, NatsFixture nats)
{
    private const string InsufficientPrivilege = "42501";

    [Fact]
    public async Task Ac008_EachRoleWorksOnItsOwnSchema_AndIsDeniedOnTheOther()
    {
        // I due schemi hanno tabelle e dati veri: si caricano un file e un evento.
        await using var system = await EndToEndSystem.StartAsync(db, nats);
        await DropProbeTablesAsync(system);   // residuo di una prova interrotta
        var file = new GpxTrack { Seed = Guid.NewGuid(), Points = 50, Start = new DateTimeOffset(2024, 5, 3, 7, 0, 0, TimeSpan.Zero) }.Build();
        Expect.Status(HttpStatusCode.Accepted, await system.UploadAsync(file));
        await system.Api.WaitForActivityAsync(file.Sha256);

        var ingestionTables = await TablesOfAsync(system, "ingestion");
        var activitiesTables = await TablesOfAsync(system, "activities");
        Assert.Superset(new HashSet<string>(["uploads", "outbox"]), ingestionTables.ToHashSet());
        Assert.Superset(new HashSet<string>(["activities", "activity_laps", "activity_stream", "inbox"]), activitiesTables.ToHashSet());

        // Positivo: ogni ruolo legge e scrive nel proprio schema.
        await AssertAllowedAsync("activities", "activities", activitiesTables);
        await AssertAllowedAsync("ingestion", "ingestion", ingestionTables);
        Assert.True(await CountAsync("activities", "activities.activities") >= 1);
        Assert.True(await CountAsync("ingestion", "ingestion.uploads") >= 1);

        // Negativo: stesse istruzioni, schema dell'altro servizio.
        await AssertDeniedAsync("activities", "ingestion", ingestionTables);
        await AssertDeniedAsync("ingestion", "activities", activitiesTables);
    }

    [Fact]
    public async Task Ac008_HypertableChunks_AreNotReadableByTheOtherRole()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats);
        var file = new GpxTrack { Seed = Guid.NewGuid(), Points = 50, Start = new DateTimeOffset(2024, 5, 3, 7, 0, 0, TimeSpan.Zero) }.Build();
        Expect.Status(HttpStatusCode.Accepted, await system.UploadAsync(file));
        await system.Api.WaitForActivityAsync(file.Sha256);

        // I punti stanno in un chunk fisico della hypertable (schema interno di TimescaleDB): anche quello non e' accessibile
        // all'altro ruolo, che altrimenti potrebbe leggere i dati di activities aggirando lo schema.
        await using var admin = await system.Db.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT format('%I.%I', chunk_schema, chunk_name) FROM timescaledb_information.chunks WHERE hypertable_schema = 'activities' AND hypertable_name = 'activity_stream'",
            admin);
        var chunks = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                chunks.Add(reader.GetString(0));
            }
        }

        Assert.NotEmpty(chunks);
        foreach (var chunk in chunks)
        {
            await AssertDeniedAsync("ingestion", $"SELECT count(*) FROM {chunk}");
            await AssertDeniedAsync("ingestion", $"INSERT INTO {chunk} SELECT * FROM {chunk} WHERE false");
            await AssertDeniedAsync("ingestion", $"DELETE FROM {chunk}");
        }
    }

    /// <summary>
    /// strava-sync T15, AC-016 (REQ-025): matrice completa dei ruoli reali. <c>ingestion_svc</c> non legge ne' scrive in <c>identity</c> ne' in
    /// <c>activities</c> (le tabelle nuove della feature comprese: token cifrati, aggiornamenti, segmenti) e <c>identity_svc</c> e
    /// <c>activities_svc</c> non toccano lo schema <c>ingestion</c> (coda, stato, eventi del webhook); ogni ruolo opera invece sul proprio schema.
    /// </summary>
    [Fact]
    [Trait("Category", StravaSyncSupport.Category)]
    public async Task Ac016_NoRoleReadsOrWritesTheSchemaOfAnotherService_IngestionCannotReachIdentityNorActivities()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, StravaSyncSupport.Options);
        await DropProbeTablesAsync(system);
        await system.Db.ExecuteAsync("DROP TABLE IF EXISTS identity.it_isolation_probe");

        string[] services = ["identity", "ingestion", "activities"];
        var tables = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var service in services)
        {
            tables[service] = await TablesOfAsync(system, service);
        }

        // Le tabelle della feature esistono davvero (altrimenti la matrice proverebbe il vuoto).
        Assert.Superset(new HashSet<string>(["sync_jobs", "strava_sync_state", "webhook_events", "strava_activity_state", "strava_rate_usage"]), tables["ingestion"].ToHashSet());
        Assert.Superset(new HashSet<string>(["activity_segment_efforts", "activity_source_revocations", "activity_tombstones"]), tables["activities"].ToHashSet());
        Assert.Contains(tables["identity"], t => t.Contains("strava", StringComparison.OrdinalIgnoreCase));
        Assert.All(services, service => Assert.Contains("__EFMigrationsHistory", tables[service]));

        var denied = 0;
        foreach (var role in services)
        {
            // Positivo: sullo schema proprio il ruolo legge e scrive (le stesse istruzioni del negativo), poi toglie la tabella di prova.
            await AssertAllowedAsync(role, role, tables[role]);

            foreach (var other in services.Where(s => s != role))
            {
                // Negativo: ogni istruzione, su ogni tabella dell'altro schema (compresa la cronologia delle migrazioni), da' 42501.
                await AssertDeniedOnOneConnectionAsync(role, await StatementsAsync(other, tables[other]));
                denied += tables[other].Count;
            }
        }

        Assert.True(denied >= 6 * 5, $"la matrice ha provato troppe poche tabelle: {denied}");

        // ingestion_svc non puo' nemmeno creare schemi o diventare un altro ruolo.
        await AssertDeniedAsync("ingestion", "CREATE SCHEMA it_isolation_escape");
        await AssertDeniedAsync("ingestion", "SET ROLE identity_svc");
        await AssertDeniedAsync("ingestion", "SET ROLE activities_svc");
    }

    /// <summary>
    /// analytics T07, AC-021 (REQ-025): <c>analytics_svc</c> non legge ne' scrive negli schemi <c>identity</c>, <c>ingestion</c> e
    /// <c>activities</c> (tabelle vere, cronologia delle migrazioni compresa) e gli altri tre ruoli non toccano lo schema <c>analytics</c>
    /// (nemmeno creandovi tabelle, e leggendo e scrivendo quelle che ci fossero); <c>analytics_svc</c> opera invece sul proprio schema (controllo
    /// positivo con le stesse istruzioni). Con analytics T16 il sistema avvia il servizio vero, che migra il proprio schema: le tabelle ci sono
    /// davvero e la matrice le prova tutte (anche la cronologia delle migrazioni di analytics).
    /// </summary>
    [Fact]
    [Trait("Category", AnalyticsSupport.Category)]
    public async Task Ac021_AnalyticsRoleIsIsolated_InBothDirections()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, AnalyticsSupport.Options);
        await DropProbeTablesAsync(system);

        string[] others = ["identity", "ingestion", "activities"];
        var tables = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var service in others.Append("analytics"))
        {
            tables[service] = await TablesOfAsync(system, service);
        }

        Assert.All(others, service => Assert.NotEmpty(tables[service]));   // gli schemi veri hanno tabelle: la matrice non prova il vuoto
        Assert.Superset(
            new HashSet<string>(["activities", "activity_metrics", "best_efforts", "profile_values", "recompute_jobs", "__EFMigrationsHistory"]),
            tables["analytics"].ToHashSet());   // analytics e' partito e ha migrato: anche il suo schema ha le tabelle vere

        // Positivo: sul proprio schema analytics_svc legge e scrive (e toglie la tabella di prova).
        await AssertAllowedAsync("analytics", "analytics", tables["analytics"]);

        // Negativo: analytics_svc, su ogni tabella degli altri schemi (e per crearvene una), e gli altri ruoli su analytics.
        foreach (var other in others)
        {
            await AssertDeniedOnOneConnectionAsync("analytics", await StatementsAsync(other, tables[other]));
            await AssertDeniedOnOneConnectionAsync(other, await StatementsAsync("analytics", tables["analytics"]));
        }

        await AssertDeniedAsync("analytics", "CREATE SCHEMA it_isolation_escape");
        await AssertDeniedAsync("analytics", "SET ROLE activities_svc");
        await AssertDeniedAsync("activities", "SET ROLE analytics_svc");
    }

    /// <summary>
    /// training-plan T19, AC-022 (REQ-046): <c>training_plan_svc</c> non legge ne' scrive negli schemi <c>identity</c>, <c>ingestion</c>,
    /// <c>activities</c> e <c>analytics</c> (tabelle vere, cronologia delle migrazioni compresa) e gli altri quattro ruoli non toccano lo schema
    /// <c>training_plan</c> (nemmeno creandovi tabelle); <c>training_plan_svc</c> opera invece sul proprio schema (controllo positivo con le stesse
    /// istruzioni). Il servizio vero ha migrato il proprio schema: le sei tabelle ci sono davvero e la matrice le prova tutte.
    /// </summary>
    [Fact]
    [Trait("Category", TrainingPlanSupport.Category)]
    public async Task Ac022_TrainingPlanRoleIsIsolated_InBothDirections()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, TrainingPlanSupport.Options);
        await DropProbeTablesAsync(system);

        string[] others = ["identity", "ingestion", "activities", "analytics"];
        var tables = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var service in others.Append("training_plan"))
        {
            tables[service] = await TablesOfAsync(system, service);
        }

        Assert.All(others, service => Assert.NotEmpty(tables[service]));   // gli schemi veri hanno tabelle: la matrice non prova il vuoto
        Assert.Superset(
            new HashSet<string>(["workout_templates", "plans", "calendar_entries", "activity_facts", "matches", "inbox", "__EFMigrationsHistory"]),
            tables["training_plan"].ToHashSet());   // training-plan e' partito e ha migrato: anche il suo schema ha le tabelle vere

        // Positivo: sul proprio schema training_plan_svc legge e scrive (e toglie la tabella di prova).
        await AssertAllowedAsync("training_plan", "training_plan", tables["training_plan"]);

        // Negativo: training_plan_svc, su ogni tabella degli altri schemi (e per crearvene una), e gli altri ruoli su training_plan.
        foreach (var other in others)
        {
            await AssertDeniedOnOneConnectionAsync("training_plan", await StatementsAsync(other, tables[other]));
            await AssertDeniedOnOneConnectionAsync(other, await StatementsAsync("training_plan", tables["training_plan"]));
        }

        await AssertDeniedAsync("training_plan", "CREATE SCHEMA it_isolation_escape");
        await AssertDeniedAsync("training_plan", "SET ROLE activities_svc");
        await AssertDeniedAsync("training_plan", "SET ROLE analytics_svc");
        await AssertDeniedAsync("activities", "SET ROLE training_plan_svc");
    }

    /// <summary>
    /// strava-sync T15, AC-016: le migrazioni della feature sono esattamente le tre approvate, e nessun'altra: i file nel repository e la
    /// cronologia applicata dai servizi veri nel database coincidono con l'elenco (le iniziali piu' le tre). Con la feature analytics
    /// l'elenco di <c>activities</c> comprende anche <c>AddOutboxAndRepublishState</c> (outbox, stato di ripubblicazione e orologio degli eventi).
    /// </summary>
    [Fact]
    [Trait("Category", StravaSyncSupport.Category)]
    [Trait("Category", AnalyticsSupport.Category)]
    public async Task Ac016_AppliedMigrationsAreExactlyTheApprovedOnes_OfAllFourServices_NoOtherMigrationExists()
    {
        var expected = new Dictionary<string, string[]>
        {
            ["identity"] = ["20261121080721_InitialIdentitySchema", "20261201082028_AddStravaConnectionStatus"],
            ["activities"] =
            [
                "20261115085102_InitialActivitiesSchema",
                "20261202134932_AddActivityUpdateAndSegments",
                "20261207150447_AddOutboxAndRepublishState",   // analytics T03: outbox, republish_state, event_clock
            ],
            ["ingestion"] = ["20261113123204_InitialIngestionSchema", "20261202153614_AddStravaSyncSchema"],
            // analytics (T07, integrata in T16): una sola migrazione approvata, applicata dal servizio vero.
            ["analytics"] = ["20261209112345_InitialAnalyticsSchema"],
            // training-plan (T10, integrata in T19): una sola migrazione approvata, applicata dal servizio vero nello schema training_plan.
            ["training_plan"] = ["20261214150158_InitialTrainingPlanSchema"],
        };
        var expectedFiles = expected;

        // File: ogni servizio ha nella sua cartella Migrations solo questi (esclusi i .Designer e lo snapshot, che non sono migrazioni).
        var root = RepositoryRoot();
        foreach (var (service, ids) in expectedFiles)
        {
            // Schema e ruolo usano il trattino basso (training_plan), la cartella e il progetto il nome del servizio (training-plan, Metrica.TrainingPlan).
            var words = service.Split('_').Select(w => char.ToUpperInvariant(w[0]) + w[1..]);
            var project = "Metrica." + string.Concat(words);
            var folder = Path.Combine(root, "src", "services", service.Replace('_', '-'), "src", project, "Migrations");
            Assert.True(Directory.Exists(folder), $"cartella delle migrazioni non trovata: {folder}");
            var found = Directory.GetFiles(folder, "*.cs")
                .Select(f => Path.GetFileNameWithoutExtension(f))
                .Where(n => !n.EndsWith(".Designer", StringComparison.Ordinal) && !n.EndsWith("ModelSnapshot", StringComparison.Ordinal))
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(ids.OrderBy(n => n, StringComparer.Ordinal), found);
        }

        // Database: la cronologia applicata dai servizi, per schema, e' la stessa (nessuna migrazione applicata in piu', nessuna in meno).
        await using var system = await EndToEndSystem.StartAsync(db, nats, StravaSyncSupport.Options with { Analytics = true, TrainingPlan = true });
        foreach (var (service, ids) in expected)
        {
            var applied = new List<string>();
            await using var connection = await system.Db.OpenAsync();
            await using var command = new NpgsqlCommand($"SELECT migration_id FROM {service}.\"__EFMigrationsHistory\" ORDER BY migration_id", connection);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                applied.Add(reader.GetString(0));
            }

            Assert.Equal(ids.OrderBy(n => n, StringComparer.Ordinal), applied.OrderBy(n => n, StringComparer.Ordinal));
        }
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Metrica.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Metrica.slnx non trovato risalendo da " + AppContext.BaseDirectory);
    }

    // Tutte le istruzioni su UNA connessione: un errore di permesso (fuori da una transazione) non rende inutilizzabile la sessione.
    private async Task AssertDeniedOnOneConnectionAsync(string role, IReadOnlyList<string> statements)
    {
        await using var connection = await OpenAsync(role);
        foreach (var statement in statements)
        {
            await using var command = new NpgsqlCommand(statement, connection);
            var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
            Assert.True(
                error.SqlState == InsufficientPrivilege,
                $"{role}: «{statement}» doveva dare 42501 (permesso negato), ha dato {error.SqlState}: {error.MessageText}");
        }
    }

    private static async Task DropProbeTablesAsync(EndToEndSystem system)
    {
        await system.Db.ExecuteAsync("DROP TABLE IF EXISTS ingestion.it_isolation_probe");
        await system.Db.ExecuteAsync("DROP TABLE IF EXISTS activities.it_isolation_probe");
        await system.Db.ExecuteAsync("DROP TABLE IF EXISTS analytics.it_isolation_probe");
        await system.Db.ExecuteAsync("DROP TABLE IF EXISTS training_plan.it_isolation_probe");
    }

    private async Task AssertAllowedAsync(string role, string schema, IReadOnlyList<string> tables)
    {
        foreach (var statement in await StatementsAsync(schema, tables))
        {
            await using var connection = await OpenAsync(role);
            await using var command = new NpgsqlCommand(statement, connection);
            await command.ExecuteNonQueryAsync();   // se il ruolo non avesse il permesso lancerebbe 42501
        }

        // La tabella creata come prova non resta nel database condiviso.
        await using var cleanup = await OpenAsync(role);
        await using var drop = new NpgsqlCommand($"DROP TABLE {schema}.it_isolation_probe", cleanup);
        await drop.ExecuteNonQueryAsync();
    }

    private async Task AssertDeniedAsync(string role, string schema, IReadOnlyList<string> tables)
    {
        foreach (var statement in await StatementsAsync(schema, tables))
        {
            await AssertDeniedAsync(role, statement);
        }
    }

    private async Task AssertDeniedAsync(string role, string statement)
    {
        await using var connection = await OpenAsync(role);
        await using var command = new NpgsqlCommand(statement, connection);
        var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
        Assert.True(
            error.SqlState == InsufficientPrivilege,
            $"{role}: «{statement}» doveva dare 42501 (permesso negato), ha dato {error.SqlState}: {error.MessageText}");
    }

    /// <summary>
    /// Per ogni tabella: lettura (SELECT), scrittura (INSERT, UPDATE, DELETE senza righe interessate: il permesso si verifica
    /// comunque) e, per lo schema, creazione di una tabella. Le stesse istruzioni servono per il controllo positivo e per quello negativo.
    /// </summary>
    private async Task<IReadOnlyList<string>> StatementsAsync(string schema, IReadOnlyList<string> tables)
    {
        var statements = new List<string>();
        foreach (var table in tables)
        {
            var name = $"{schema}.\"{table}\"";
            var column = await FirstColumnAsync(schema, table);
            statements.Add($"SELECT count(*) FROM {name}");
            statements.Add($"SELECT * FROM {name} LIMIT 1");
            statements.Add($"INSERT INTO {name} SELECT * FROM {name} WHERE false");
            statements.Add($"UPDATE {name} SET \"{column}\" = \"{column}\" WHERE false");
            statements.Add($"DELETE FROM {name} WHERE false");
        }

        statements.Add($"CREATE TABLE {schema}.it_isolation_probe (a int)");
        return statements;
    }

    private async Task<IReadOnlyList<string>> TablesOfAsync(EndToEndSystem system, string schema)
    {
        await using var connection = await system.Db.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT table_name FROM information_schema.tables WHERE table_schema = @s AND table_type = 'BASE TABLE' ORDER BY table_name",
            connection);
        command.Parameters.AddWithValue("s", schema);
        var tables = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            tables.Add(reader.GetString(0));
        }

        return tables;
    }

    private async Task<string> FirstColumnAsync(string schema, string table)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT column_name FROM information_schema.columns WHERE table_schema = @s AND table_name = @t ORDER BY ordinal_position LIMIT 1",
            connection);
        command.Parameters.AddWithValue("s", schema);
        command.Parameters.AddWithValue("t", table);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private async Task<long> CountAsync(string role, string qualifiedTable)
    {
        await using var connection = await OpenAsync(role);
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {qualifiedTable}", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<NpgsqlConnection> OpenAsync(string service)
    {
        var connection = new NpgsqlConnection(db.ConnectionStringFor(service));
        await connection.OpenAsync();
        return connection;
    }
}
