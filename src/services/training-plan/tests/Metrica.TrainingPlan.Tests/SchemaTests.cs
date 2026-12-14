using Microsoft.EntityFrameworkCore;
using Npgsql;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Lo schema <c>training_plan</c> creato dalla migrazione, confrontato con l'elenco di <c>Schema changes</c> del piano (T10): colonne, tipi,
/// nullabilita', default, chiavi, indici (anche parziali), chiavi esterne con le regole di cancellazione e vincoli CHECK.
/// Il database e' creato con <c>Database.MigrateAsync()</c>: finche' la migrazione non esiste, questi test sono rossi (previsto).
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Schema")]
[Trait("Needs", "Migration")]
public sealed class SchemaTests(TimescaleFixture db)
{
    private static readonly Dictionary<string, string[]> Columns = new()
    {
        ["workout_templates"] =
        [
            "id uuid", "user_id uuid", "name varchar(120)", "sport text", "description text null", "document jsonb", "schema_version int4",
            "version int4", "created_at timestamptz", "updated_at timestamptz",
        ],
        ["plans"] =
        [
            "id uuid", "user_id uuid", "name varchar(120)", "sport text", "goal_name varchar(120) null", "goal_date date null",
            "start_date date null", "document jsonb", "schema_version int4", "version int4", "created_at timestamptz", "updated_at timestamptz",
        ],
        ["calendar_entries"] =
        [
            "id uuid", "user_id uuid", "day date", "sport text", "title varchar(120)", "document jsonb", "schema_version int4",
            "plan_id uuid null", "phase text null", "edited_by_user bool default false", "version int4", "created_at timestamptz", "updated_at timestamptz",
        ],
        ["activity_facts"] =
        [
            "id uuid", "user_id uuid", "source text", "external_id text", "activity_id uuid", "sport text", "start_time timestamptz", "day date",
            "moving_seconds float8 null", "elapsed_seconds float8 null", "distance_meters float8 null", "last_event_at timestamptz", "deleted_at timestamptz null",
        ],
        ["matches"] =
        [
            "id uuid", "user_id uuid", "calendar_entry_id uuid", "activity_fact_id uuid", "state text", "dissolved_reason text null",
            "score float8 null", "created_at timestamptz", "updated_at timestamptz",
        ],
        ["inbox"] = ["message_id uuid", "consumer text", "processed_at timestamptz"],
    };

    private static readonly (string Table, string[] Columns)[] PrimaryKeys =
    [
        ("workout_templates", ["id"]),
        ("plans", ["id"]),
        ("calendar_entries", ["id"]),
        ("activity_facts", ["id"]),
        ("matches", ["id"]),
        ("inbox", ["consumer", "message_id"]),
    ];

    /// <summary>Indici non di chiave: tabella, nome, univoco, colonne in ordine, parti attese nel predicato (vuoto se non parziale).</summary>
    private static readonly (string Table, string Name, bool Unique, string[] Columns, string[] Filter)[] Indexes =
    [
        ("workout_templates", "ix_workout_templates_user_sport", false, ["user_id", "sport"], []),
        ("workout_templates", "ix_workout_templates_user_updated", false, ["user_id", "updated_at"], []),
        ("plans", "ix_plans_user", false, ["user_id"], []),
        ("calendar_entries", "ix_calendar_entries_user_day", false, ["user_id", "day"], []),
        ("calendar_entries", "ix_calendar_entries_plan", false, ["plan_id"], []),
        ("activity_facts", "ux_activity_facts_user_source_external", true, ["user_id", "source", "external_id"], []),
        ("activity_facts", "ix_activity_facts_user_day_sport", false, ["user_id", "day", "sport"], []),
        ("activity_facts", "ix_activity_facts_activity", false, ["activity_id"], []),
        ("matches", "ux_matches_entry_active", true, ["calendar_entry_id"], ["state", "automatic", "manual"]),
        ("matches", "ux_matches_activity_active", true, ["activity_fact_id"], ["state", "automatic", "manual"]),
        ("matches", "ux_matches_entry_activity", true, ["calendar_entry_id", "activity_fact_id"], []),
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
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'training_plan' AND table_type = 'BASE TABLE' ORDER BY 1"))
            .Select(r => r[0]).ToArray();

        Assert.Equal(Columns.Keys.Append("__EFMigrationsHistory").Order(StringComparer.Ordinal), tables);
    }

    [Theory]
    [InlineData("workout_templates")]
    [InlineData("plans")]
    [InlineData("calendar_entries")]
    [InlineData("activity_facts")]
    [InlineData("matches")]
    [InlineData("inbox")]
    public async Task Columns_HaveTheApprovedTypesNullabilityAndDefaults(string table)
    {
        var actual = (await QueryAsync(
            """
            SELECT column_name, udt_name, character_maximum_length, is_nullable, column_default
            FROM information_schema.columns WHERE table_schema = 'training_plan' AND table_name = @t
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
        foreach (var (table, columns) in PrimaryKeys)
        {
            var rows = await QueryAsync(
                """
                SELECT a.attname
                FROM pg_constraint c
                JOIN pg_class t ON t.oid = c.conrelid JOIN pg_namespace n ON n.oid = t.relnamespace
                CROSS JOIN LATERAL unnest(c.conkey) WITH ORDINALITY AS k(attnum, ord)
                JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = k.attnum
                WHERE n.nspname = 'training_plan' AND t.relname = @t AND c.contype = 'p' ORDER BY k.ord
                """,
                ("t", table));

            Assert.Equal(columns, rows.Select(r => r[0]).ToArray());
        }
    }

    [Fact]
    public async Task Indexes_AreTheApprovedOnes_AndNoOtherNonKeyIndexExists()
    {
        var actual = await QueryAsync(
            """
            SELECT t.relname, i.relname, ix.indisunique, string_agg(a.attname, ',' ORDER BY k.ord), coalesce(pg_get_expr(ix.indpred, ix.indrelid), '')
            FROM pg_index ix
            JOIN pg_class t ON t.oid = ix.indrelid JOIN pg_class i ON i.oid = ix.indexrelid JOIN pg_namespace n ON n.oid = t.relnamespace
            CROSS JOIN LATERAL unnest(ix.indkey) WITH ORDINALITY AS k(attnum, ord)
            JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = k.attnum
            WHERE n.nspname = 'training_plan' AND NOT ix.indisprimary
            GROUP BY t.relname, i.relname, ix.indisunique, ix.indpred, ix.indrelid ORDER BY 1, 2
            """);

        Assert.Equal(
            Indexes.Select(i => $"{i.Table}|{i.Name}|{i.Unique.ToString().ToLowerInvariant()}|{string.Join(',', i.Columns)}").Order(StringComparer.Ordinal),
            actual.Select(r => $"{r[0]}|{r[1]}|{r[2].ToLowerInvariant()}|{r[3]}").Order(StringComparer.Ordinal));

        foreach (var index in Indexes)
        {
            var predicate = actual.Single(r => r[1] == index.Name)[4];
            if (index.Filter.Length == 0)
            {
                Assert.Equal(string.Empty, predicate);
            }
            else
            {
                Assert.All(index.Filter, part => Assert.Contains(part, predicate, StringComparison.Ordinal));
                Assert.DoesNotContain("dissolved", predicate, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task ForeignKeys_AreTheThreeApprovedOnes_WithTheApprovedDeleteRules()
    {
        var actual = (await QueryAsync(
            """
            SELECT t.relname, rt.relname, a.attname, ra.attname, c.confdeltype
            FROM pg_constraint c
            JOIN pg_class t ON t.oid = c.conrelid JOIN pg_class rt ON rt.oid = c.confrelid JOIN pg_namespace n ON n.oid = t.relnamespace
            JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = c.conkey[1]
            JOIN pg_attribute ra ON ra.attrelid = rt.oid AND ra.attnum = c.confkey[1]
            WHERE n.nspname = 'training_plan' AND c.contype = 'f' ORDER BY 1, 3
            """))
            .Select(r => string.Join('|', r))
            .ToArray();

        // 'n' = ON DELETE SET NULL, 'c' = ON DELETE CASCADE
        Assert.Equal(
            [
                "calendar_entries|plans|plan_id|id|n",
                "matches|activity_facts|activity_fact_id|id|c",
                "matches|calendar_entries|calendar_entry_id|id|c",
            ],
            actual);
    }

    [Fact]
    public async Task CheckConstraints_RejectUnknownSportsAndStates_WithError23514()
    {
        var user = Guid.NewGuid();
        var entry = Guid.NewGuid();
        var fact = Guid.NewGuid();
        await TrainingPlanSql.InsertEntryAsync(db, entry, user);
        await TrainingPlanSql.InsertFactAsync(db, fact, user);

        static async Task AssertCheckAsync(Task insert)
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => insert);
            Assert.Equal("23514", error.SqlState);
        }

        await AssertCheckAsync(TrainingPlanSql.InsertTemplateAsync(db, Guid.NewGuid(), user, sport: "triathlon"));
        await AssertCheckAsync(TrainingPlanSql.InsertPlanAsync(db, Guid.NewGuid(), user, sport: "other"));
        await AssertCheckAsync(TrainingPlanSql.InsertEntryAsync(db, Guid.NewGuid(), user, sport: "other"));
        await AssertCheckAsync(TrainingPlanSql.InsertFactAsync(db, Guid.NewGuid(), user, sport: "multisport"));
        await AssertCheckAsync(TrainingPlanSql.InsertMatchAsync(db, user, entry, fact, state: "pending"));

        // I valori ammessi passano.
        foreach (var sport in new[] { "run", "ride", "swim", "multisport" })
        {
            await TrainingPlanSql.InsertTemplateAsync(db, Guid.NewGuid(), user, sport);
            await TrainingPlanSql.InsertPlanAsync(db, Guid.NewGuid(), user, sport);
            await TrainingPlanSql.InsertEntryAsync(db, Guid.NewGuid(), user, sport: sport);
        }

        foreach (var sport in new[] { "run", "ride", "swim", "other" })
        {
            await TrainingPlanSql.InsertFactAsync(db, Guid.NewGuid(), user, sport: sport);
        }
    }

    [Fact]
    public async Task DissolvedReason_IsFreeText_WithNoCheckConstraint()
    {
        var user = Guid.NewGuid();
        var entry = Guid.NewGuid();
        var fact = Guid.NewGuid();
        await TrainingPlanSql.InsertEntryAsync(db, entry, user);
        await TrainingPlanSql.InsertFactAsync(db, fact, user);

        await TrainingPlanSql.InsertMatchAsync(db, user, entry, fact, state: "dissolved", reason: "athlete-dissolved");

        var checks = (await QueryAsync(
            """
            SELECT pg_get_constraintdef(c.oid) FROM pg_constraint c JOIN pg_class t ON t.oid = c.conrelid JOIN pg_namespace n ON n.oid = t.relnamespace
            WHERE n.nspname = 'training_plan' AND t.relname = 'matches' AND c.contype = 'c'
            """)).Select(r => r[0]).ToArray();
        Assert.Single(checks);   // solo quello sullo stato
        Assert.DoesNotContain("dissolved_reason", checks[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ActiveMatches_AreUniquePerEntryAndPerActivity_ButDissolvedOnesAreNot()
    {
        var user = Guid.NewGuid();
        var (entry1, entry2) = (Guid.NewGuid(), Guid.NewGuid());
        var (fact1, fact2, fact3) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await TrainingPlanSql.InsertEntryAsync(db, entry1, user);
        await TrainingPlanSql.InsertEntryAsync(db, entry2, user);
        foreach (var fact in new[] { fact1, fact2, fact3 })
        {
            await TrainingPlanSql.InsertFactAsync(db, fact, user);
        }

        await TrainingPlanSql.InsertMatchAsync(db, user, entry1, fact1, "automatic");

        // Una seconda attivita' sulla stessa voce (automatic o manual) viola l'indice sulla voce.
        var sameEntry = await Assert.ThrowsAsync<PostgresException>(() => TrainingPlanSql.InsertMatchAsync(db, user, entry1, fact2, "manual"));
        Assert.Equal("23505", sameEntry.SqlState);
        Assert.Equal("ux_matches_entry_active", sameEntry.ConstraintName);

        // La stessa attivita' su un'altra voce viola l'indice sull'attivita'.
        var sameFact = await Assert.ThrowsAsync<PostgresException>(() => TrainingPlanSql.InsertMatchAsync(db, user, entry2, fact1, "manual"));
        Assert.Equal("23505", sameFact.SqlState);
        Assert.Equal("ux_matches_activity_active", sameFact.ConstraintName);

        // Le righe sciolte non contano: piu' sciolte sulla stessa voce e sulla stessa attivita', accanto a una in vigore.
        await TrainingPlanSql.InsertMatchAsync(db, user, entry1, fact2, "dissolved", "entry-moved");
        await TrainingPlanSql.InsertMatchAsync(db, user, entry1, fact3, "dissolved", "activity-reassigned");
        await TrainingPlanSql.InsertMatchAsync(db, user, entry2, fact1, "dissolved", "manual-replaced");
        await TrainingPlanSql.InsertMatchAsync(db, user, entry2, fact2, "manual");
    }

    [Fact]
    public async Task TheSamePair_IsUniqueEvenWhenDissolved()
    {
        var user = Guid.NewGuid();
        var (entry, fact) = (Guid.NewGuid(), Guid.NewGuid());
        await TrainingPlanSql.InsertEntryAsync(db, entry, user);
        await TrainingPlanSql.InsertFactAsync(db, fact, user);
        await TrainingPlanSql.InsertMatchAsync(db, user, entry, fact, "dissolved", "athlete-dissolved");

        var error = await Assert.ThrowsAsync<PostgresException>(() => TrainingPlanSql.InsertMatchAsync(db, user, entry, fact, "dissolved", "entry-moved"));

        Assert.Equal("23505", error.SqlState);
        Assert.Equal("ux_matches_entry_activity", error.ConstraintName);
    }

    [Fact]
    public async Task ActivityFacts_AreUniquePerUserSourceAndExternalId()
    {
        var user = Guid.NewGuid();
        await TrainingPlanSql.InsertFactAsync(db, Guid.NewGuid(), user, "garmin", "123");

        var error = await Assert.ThrowsAsync<PostgresException>(() => TrainingPlanSql.InsertFactAsync(db, Guid.NewGuid(), user, "garmin", "123"));
        Assert.Equal("23505", error.SqlState);
        Assert.Equal("ux_activity_facts_user_source_external", error.ConstraintName);

        // Altra fonte, altro identificativo o altro utente: nessun conflitto.
        await TrainingPlanSql.InsertFactAsync(db, Guid.NewGuid(), user, "strava", "123");
        await TrainingPlanSql.InsertFactAsync(db, Guid.NewGuid(), user, "garmin", "124");
        await TrainingPlanSql.InsertFactAsync(db, Guid.NewGuid(), Guid.NewGuid(), "garmin", "123");
    }

    [Fact]
    public async Task DeleteRules_AreApplied_ByTheDatabase()
    {
        var user = Guid.NewGuid();
        var (plan, entry, fact) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await TrainingPlanSql.InsertPlanAsync(db, plan, user);
        await TrainingPlanSql.InsertEntryAsync(db, entry, user, plan);
        await TrainingPlanSql.InsertFactAsync(db, fact, user);
        await TrainingPlanSql.InsertMatchAsync(db, user, entry, fact);

        // plans -> calendar_entries: SET NULL (la voce resta, senza piano).
        await TrainingPlanSql.ExecuteAsync(db, "DELETE FROM training_plan.plans WHERE id = @id", ("id", plan));
        Assert.Null(await TrainingPlanSql.ScalarAsync(db, "SELECT plan_id FROM training_plan.calendar_entries WHERE id = @id", ("id", entry)));
        Assert.Equal(1L, await TrainingPlanSql.ScalarAsync(db, "SELECT count(*) FROM training_plan.matches WHERE calendar_entry_id = @id", ("id", entry)));

        // calendar_entries -> matches: CASCADE (l'attivita' resta).
        await TrainingPlanSql.ExecuteAsync(db, "DELETE FROM training_plan.calendar_entries WHERE id = @id", ("id", entry));
        Assert.Equal(0L, await TrainingPlanSql.ScalarAsync(db, "SELECT count(*) FROM training_plan.matches WHERE user_id = @u", ("u", user)));
        Assert.Equal(1L, await TrainingPlanSql.ScalarAsync(db, "SELECT count(*) FROM training_plan.activity_facts WHERE id = @id", ("id", fact)));

        // activity_facts -> matches: CASCADE (la voce resta).
        var entry2 = Guid.NewGuid();
        await TrainingPlanSql.InsertEntryAsync(db, entry2, user);
        await TrainingPlanSql.InsertMatchAsync(db, user, entry2, fact);
        await TrainingPlanSql.ExecuteAsync(db, "DELETE FROM training_plan.activity_facts WHERE id = @id", ("id", fact));
        Assert.Equal(0L, await TrainingPlanSql.ScalarAsync(db, "SELECT count(*) FROM training_plan.matches WHERE user_id = @u", ("u", user)));
        Assert.Equal(1L, await TrainingPlanSql.ScalarAsync(db, "SELECT count(*) FROM training_plan.calendar_entries WHERE id = @id", ("id", entry2)));
    }

    [Fact]
    public async Task TheModelAndTheMigrations_Agree()
    {
        await MigratedDatabase.EnsureAsync(db);
        await using var context = MigratedDatabase.NewContext(db);

        Assert.False(context.Database.HasPendingModelChanges());
        Assert.Equal(TrainingPlanDbContext.SchemaName, context.Model.GetDefaultSchema());
    }
}
