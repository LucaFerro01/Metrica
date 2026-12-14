using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Metrica.TestInfrastructure;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Lo schema <c>analytics</c> creato dalla migrazione approvata (REQ-025; AC-021; DEC-007, DEC-010, DEC-016), confrontato con l'elenco
/// del piano: colonne, tipi, nullabilita', default, chiavi, indici univoci, chiavi esterne con ON DELETE CASCADE e <c>Down</c>.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Schema")]
[Trait("Category", "Consumers")]
public sealed class SchemaTests(TimescaleFixture db)
{
    private const string InitialMigration = "InitialAnalyticsSchema";

    /// <summary>Colonne attese: <c>nome tipo[(lunghezza)] [null] [default X]</c>, con il nome interno del tipo di PostgreSQL.</summary>
    private static readonly Dictionary<string, string[]> Columns = new()
    {
        ["activities"] =
        [
            "id uuid", "user_id uuid", "source varchar(32)", "external_id varchar(256)", "activity_id uuid", "sport text",
            "start_time timestamptz", "elapsed_seconds float8", "moving_seconds float8", "distance_meters float8",
            "elevation_gain_meters float8 null", "avg_heart_rate float8 null", "max_heart_rate float8 null", "avg_power_watts float8 null",
            "avg_cadence float8 null", "laps jsonb", "time_offset_seconds _float8", "heart_rate _float8 null", "power_watts _float8 null",
            "speed_mps _float8 null", "latitude _float8 null", "longitude _float8 null", "altitude_meters _float8 null",
            "source_updated_at timestamptz null", "last_event_at timestamptz",
        ],
        ["activity_tombstones"] = ["user_id uuid", "source varchar(32)", "external_id varchar(256)", "deleted_at timestamptz"],
        ["inbox"] = ["message_id uuid", "consumer text", "processed_at timestamptz"],
        ["profile_values"] =
        [
            "id uuid", "user_id uuid", "kind varchar(32)", "valid_from date", "value_number float8 null", "value_text varchar(16) null",
            "created_at timestamptz",
        ],
        ["zone_overrides"] = ["user_id uuid", "metric varchar(16)", "boundaries _float8", "updated_at timestamptz"],
        ["load_settings"] = ["user_id uuid", "ctl_days int4 default 42", "atl_days int4 default 7"],
        ["activity_metrics"] =
        [
            "activity_id uuid", "user_id uuid", "algorithm_version int4", "computed_at timestamptz", "day date", "sport text",
            "tss float8 null", "tss_method varchar(16) null", "normalized_power float8 null", "intensity_factor float8 null",
            "pace_per_100m float8 null", "vo2max_sample float8 null", "vo2max_method varchar(16) null", "energy_kj float8 null",
            "energy_method varchar(16) null", "zone_seconds jsonb", "omitted jsonb", "anomalies jsonb",
        ],
        ["best_efforts"] = ["activity_id uuid", "kind varchar(16)", "window_key varchar(16)", "user_id uuid", "sport text", "value float8"],
        ["threshold_proposals"] =
        [
            "id uuid", "user_id uuid", "kind varchar(32)", "value_number float8", "basis jsonb", "basis_hash varchar(64)",
            "confidence varchar(16)", "status varchar(12)", "created_at timestamptz", "decided_at timestamptz null",
        ],
        ["recompute_jobs"] =
        [
            "id uuid", "user_id uuid", "reason varchar(32)", "from_date date null", "to_date date null", "algorithm_version int4",
            "state varchar(16)", "cursor_start_time timestamptz null", "cursor_activity_id uuid null", "processed_count int4 default 0",
            "created_at timestamptz", "updated_at timestamptz",
        ],
    };

    /// <summary>Chiavi primarie attese: tabella, nome del vincolo (se dichiarato dal piano) e colonne in ordine.</summary>
    private static readonly (string Table, string? Name, string[] Columns)[] PrimaryKeys =
    [
        ("activities", "pk_activities", ["id"]),
        ("activity_tombstones", "pk_activity_tombstones", ["user_id", "source", "external_id"]),
        ("inbox", null, ["consumer", "message_id"]),
        ("profile_values", null, ["id"]),
        ("zone_overrides", null, ["user_id", "metric"]),
        ("load_settings", null, ["user_id"]),
        ("activity_metrics", null, ["activity_id"]),
        ("best_efforts", null, ["activity_id", "kind", "window_key"]),
        ("threshold_proposals", null, ["id"]),
        ("recompute_jobs", null, ["id"]),
    ];

    /// <summary>Indici non di chiave: tabella, nome, univoco, colonne in ordine (nessun altro indice oltre alle chiavi).</summary>
    private static readonly (string Table, string Name, bool Unique, string[] Columns)[] Indexes =
    [
        ("activities", "ux_activities_user_source_external", true, ["user_id", "source", "external_id"]),
        ("activities", "ix_activities_user_start", false, ["user_id", "start_time"]),
        ("activities", "ix_activities_user_activity", false, ["user_id", "activity_id"]),
        ("profile_values", "ux_profile_values_user_kind_from", true, ["user_id", "kind", "valid_from"]),
        ("activity_metrics", "ix_activity_metrics_user_day", false, ["user_id", "day"]),
        ("best_efforts", "ix_best_efforts_user_kind_window", false, ["user_id", "kind", "window_key"]),
        ("threshold_proposals", "ux_threshold_proposals_user_kind_basis", true, ["user_id", "kind", "basis_hash"]),
        ("recompute_jobs", "ix_recompute_jobs_user_state", false, ["user_id", "state"]),
    ];

    private async Task<List<string[]>> QueryAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await MigratedDatabase.EnsureAsync(db);
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var rows = new List<string[]>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add([.. Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)!)]);
        }

        return rows;
    }

    [Fact]
    public async Task Tables_AreExactlyTheApprovedOnes()
    {
        var tables = (await QueryAsync(
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'analytics' AND table_type = 'BASE TABLE' ORDER BY 1"))
            .Select(r => r[0]).ToArray();

        Assert.Equal(Columns.Keys.Append("__EFMigrationsHistory").Order(StringComparer.Ordinal), tables);
    }

    [Theory]
    [InlineData("activities")]
    [InlineData("activity_tombstones")]
    [InlineData("inbox")]
    [InlineData("profile_values")]
    [InlineData("zone_overrides")]
    [InlineData("load_settings")]
    [InlineData("activity_metrics")]
    [InlineData("best_efforts")]
    [InlineData("threshold_proposals")]
    [InlineData("recompute_jobs")]
    public async Task Columns_HaveTheApprovedTypesNullabilityAndDefaults(string table)
    {
        var actual = (await QueryAsync(
            """
            SELECT column_name, udt_name, character_maximum_length, is_nullable, column_default
            FROM information_schema.columns WHERE table_schema = 'analytics' AND table_name = @t
            """,
            ("t", table)))
            .Select(r => $"{r[0]} {r[1]}{(r[2].Length > 0 ? $"({r[2]})" : "")}{(r[3] == "YES" ? " null" : "")}{(r[4].Length > 0 ? $" default {r[4]}" : "")}")
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(Columns[table].Order(StringComparer.Ordinal), actual);
    }

    [Fact]
    public async Task PrimaryKeys_AreTheApprovedOnes()
    {
        foreach (var (table, name, columns) in PrimaryKeys)
        {
            var rows = await QueryAsync(
                """
                SELECT c.conname, a.attname
                FROM pg_constraint c
                JOIN pg_class t ON t.oid = c.conrelid JOIN pg_namespace n ON n.oid = t.relnamespace
                CROSS JOIN LATERAL unnest(c.conkey) WITH ORDINALITY AS k(attnum, ord)
                JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = k.attnum
                WHERE n.nspname = 'analytics' AND t.relname = @t AND c.contype = 'p' ORDER BY k.ord
                """,
                ("t", table));

            Assert.Equal(columns, rows.Select(r => r[1]).ToArray());
            if (name is not null)
            {
                Assert.All(rows, r => Assert.Equal(name, r[0]));
            }
        }
    }

    [Fact]
    public async Task Indexes_AreTheApprovedOnes_AndNoOtherNonKeyIndexExists()
    {
        var actual = (await QueryAsync(
            """
            SELECT t.relname, i.relname, ix.indisunique, string_agg(a.attname, ',' ORDER BY k.ord)
            FROM pg_index ix
            JOIN pg_class t ON t.oid = ix.indrelid JOIN pg_class i ON i.oid = ix.indexrelid JOIN pg_namespace n ON n.oid = t.relnamespace
            CROSS JOIN LATERAL unnest(ix.indkey) WITH ORDINALITY AS k(attnum, ord)
            JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = k.attnum
            WHERE n.nspname = 'analytics' AND NOT ix.indisprimary
            GROUP BY t.relname, i.relname, ix.indisunique ORDER BY 1, 2
            """))
            .Select(r => $"{r[0]}|{r[1]}|{r[2].ToLowerInvariant()}|{r[3]}")
            .ToArray();

        var expected = Indexes
            .Select(i => $"{i.Table}|{i.Name}|{i.Unique.ToString().ToLowerInvariant()}|{string.Join(',', i.Columns)}")
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(expected, actual.Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task ForeignKeys_AreTheTwoApprovedOnes_BothOnDeleteCascade()
    {
        var actual = (await QueryAsync(
            """
            SELECT c.conname, t.relname, rt.relname, a.attname, ra.attname, c.confdeltype
            FROM pg_constraint c
            JOIN pg_class t ON t.oid = c.conrelid JOIN pg_class rt ON rt.oid = c.confrelid JOIN pg_namespace n ON n.oid = t.relnamespace
            JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = c.conkey[1]
            JOIN pg_attribute ra ON ra.attrelid = rt.oid AND ra.attnum = c.confkey[1]
            WHERE n.nspname = 'analytics' AND c.contype = 'f' ORDER BY 1
            """))
            .Select(r => string.Join('|', r))
            .ToArray();

        Assert.Equal(
            [
                "fk_activity_metrics_activity|activity_metrics|activities|activity_id|id|c",
                "fk_best_efforts_activity|best_efforts|activities|activity_id|id|c",
            ],
            actual);   // 'c' = ON DELETE CASCADE
    }

    [Fact]
    public async Task TheUniqueIndexes_RejectDuplicates()
    {
        await MigratedDatabase.EnsureAsync(db);
        var userId = Guid.NewGuid();
        await AnalyticsData.ExecuteAsync(
            db,
            "INSERT INTO analytics.profile_values (id, user_id, kind, valid_from, value_number, created_at) VALUES (gen_random_uuid(), @u, 'weight', '2026-01-01', 70, now())",
            ("u", userId));

        var error = await Assert.ThrowsAsync<PostgresException>(() => AnalyticsData.ExecuteAsync(
            db,
            "INSERT INTO analytics.profile_values (id, user_id, kind, valid_from, value_number, created_at) VALUES (gen_random_uuid(), @u, 'weight', '2026-01-01', 71, now())",
            ("u", userId)));

        Assert.Equal("23505", error.SqlState);
    }

    [Fact]
    public async Task TheModelAndTheMigrationSnapshot_Agree()
    {
        await using var context = MigratedDatabase.NewContext(db);

        Assert.False(context.Database.HasPendingModelChanges());
        Assert.Equal(AnalyticsDbContext.SchemaName, context.Model.GetDefaultSchema());
    }

    [Fact]
    public void TheMigrations_AreExactlyTheOneApproved()
    {
        using var context = MigratedDatabase.NewContext(db);

        var migration = Assert.Single(context.Database.GetMigrations());
        Assert.EndsWith("_" + InitialMigration, migration, StringComparison.Ordinal);
    }

    [Fact]
    public void UpScript_CreatesTheSchemaAndTheTables_WithoutDropsOrData()
    {
        using var context = MigratedDatabase.NewContext(db);
        var script = context.GetService<IMigrator>().GenerateScript(fromMigration: null, toMigration: null);

        Assert.Contains("CREATE SCHEMA analytics;", script, StringComparison.Ordinal);
        foreach (var table in Columns.Keys)
        {
            Assert.Contains($"CREATE TABLE analytics.{table} ", script, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("DROP ", script, StringComparison.Ordinal);
        Assert.DoesNotContain("INSERT INTO analytics.", script.Replace("INSERT INTO analytics.\"__EFMigrationsHistory\"", string.Empty), StringComparison.Ordinal);
        Assert.DoesNotContain("ALTER TABLE", script, StringComparison.Ordinal);
    }

    [Fact]
    public void DownScript_DropsEveryTable_AndOnlyThose()
    {
        using var context = MigratedDatabase.NewContext(db);
        var migrations = context.Database.GetMigrations().ToArray();
        var script = context.GetService<IMigrator>().GenerateScript(fromMigration: migrations[0], toMigration: Migration.InitialDatabase);

        foreach (var table in Columns.Keys)
        {
            Assert.Contains($"DROP TABLE analytics.{table};", script, StringComparison.Ordinal);
        }

        Assert.Equal(Columns.Count, script.Split("DROP TABLE ").Length - 1);
        Assert.DoesNotContain("DROP SCHEMA", script, StringComparison.Ordinal);
        Assert.DoesNotContain("TRUNCATE", script, StringComparison.Ordinal);
    }
}
