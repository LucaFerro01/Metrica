using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Metrica.TestInfrastructure;

namespace Metrica.Ingestion.Tests;

/// <summary>
/// Schema prodotto dalla migrazione iniziale, confrontato con "Schema changes" di T09 (REQ-024, REQ-012):
/// avvio con migrazioni, forma esatta di tabelle, indici e vincoli, nessun oggetto fuori dallo schema <c>ingestion</c>.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Persistence")]
public sealed class SchemaTests(TimescaleFixture db, NatsFixture nats)
{
    private async Task<NpgsqlConnection> OpenAdminAsync()
    {
        // L'host in Development applica le migrazioni all'avvio: dopo Start lo schema esiste.
        await using var host = IngestionHost.Development(db, nats);
        host.Start();

        var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<List<T>> QueryAsync<T>(NpgsqlConnection connection, string sql, Func<NpgsqlDataReader, T> map,
        params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var rows = new List<T>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(map(reader));
        }

        return rows;
    }

    [Fact]
    public async Task Startup_AppliesMigrations_AndCreatesOnlyThePlannedTablesInTheServiceSchema()
    {
        await using var connection = await OpenAdminAsync();

        var tables = await QueryAsync(connection,
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'ingestion' ORDER BY table_name COLLATE \"C\"",
            r => r.GetString(0));

        Assert.Equal(
            ["__EFMigrationsHistory", "inbox", "outbox", "strava_activity_state", "strava_rate_usage", "strava_sync_state", "sync_jobs", "uploads", "webhook_events"],
            tables);

        var sequences = await QueryAsync(connection,
            "SELECT relname FROM pg_class WHERE relnamespace = 'ingestion'::regnamespace AND relkind = 'S'",
            r => r.GetString(0));
        Assert.Empty(sequences);
    }

    [Fact]
    public async Task Startup_CreatesNothingInThePublicSchema()
    {
        await using var connection = await OpenAdminAsync();

        // Relazioni di "public" che non appartengono a un'estensione (quelle di timescaledb sono preesistenti).
        var relations = await QueryAsync(connection,
            """
            SELECT c.relname
            FROM pg_class c
            WHERE c.relnamespace = 'public'::regnamespace
              AND c.relkind IN ('r', 'p', 'v', 'm', 'S', 'f')
              AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.objid = c.oid AND d.deptype = 'e')
            """,
            r => r.GetString(0));

        Assert.Empty(relations);
    }

    [Fact]
    public async Task MigrationsHistory_LivesInTheServiceSchema_WithTheInitialAndTheSyncMigrations()
    {
        await using var connection = await OpenAdminAsync();

        var migrations = await QueryAsync(connection,
            "SELECT migration_id FROM ingestion.\"__EFMigrationsHistory\" ORDER BY migration_id COLLATE \"C\"", r => r.GetString(0));

        Assert.Equal(2, migrations.Count);
        Assert.Matches(@"^\d{14}_InitialIngestionSchema$", migrations[0]); // nessun prefisso "US" (DEC-011)
        Assert.Matches(@"^\d{14}_AddStravaSyncSchema$", migrations[1]);
    }

    [Fact]
    public async Task UploadsTable_HasExactlyThePlannedColumns()
    {
        await using var connection = await OpenAdminAsync();

        var columns = await ColumnsAsync(connection, "uploads");

        Assert.Equal(
            new Dictionary<string, (string Type, string Nullable, string? Default)>
            {
                ["id"] = ("uuid", "NO", null),
                ["user_id"] = ("uuid", "NO", null),
                ["source"] = ("text", "NO", null),
                ["external_id"] = ("text", "NO", null),
                ["file_name"] = ("text", "NO", null),
                ["size_bytes"] = ("bigint", "NO", null),
                ["created_at"] = ("timestamp with time zone", "NO", null),
            }.OrderBy(p => p.Key, StringComparer.Ordinal),
            columns.OrderBy(p => p.Key, StringComparer.Ordinal));
    }

    [Fact]
    public async Task OutboxTable_HasExactlyThePlannedColumns()
    {
        await using var connection = await OpenAdminAsync();

        var columns = await ColumnsAsync(connection, "outbox");

        Assert.Equal(
            new Dictionary<string, (string Type, string Nullable, string? Default)>
            {
                ["id"] = ("uuid", "NO", null),
                ["subject"] = ("text", "NO", null),
                ["type"] = ("text", "NO", null),
                ["payload"] = ("bytea", "NO", null),
                ["created_at"] = ("timestamp with time zone", "NO", null),
                ["published_at"] = ("timestamp with time zone", "YES", null),
                ["attempts"] = ("integer", "NO", "0"),
                ["last_error"] = ("text", "YES", null),
            }.OrderBy(p => p.Key, StringComparer.Ordinal),
            columns.OrderBy(p => p.Key, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Indexes_AreExactlyThePlannedOnes()
    {
        await using var connection = await OpenAdminAsync();

        var indexes = await QueryAsync(connection,
            """
            SELECT tablename, indexname, indexdef
            FROM pg_indexes
            WHERE schemaname = 'ingestion' AND tablename IN ('uploads', 'outbox')
            ORDER BY tablename COLLATE "C", indexname COLLATE "C"
            """,
            r => (r.GetString(0), r.GetString(1), r.GetString(2)));

        Assert.Equal(
            [
                ("outbox", "ix_outbox_unpublished",
                    "CREATE INDEX ix_outbox_unpublished ON ingestion.outbox USING btree (created_at) WHERE (published_at IS NULL)"),
                ("outbox", "pk_outbox",
                    "CREATE UNIQUE INDEX pk_outbox ON ingestion.outbox USING btree (id)"),
                ("uploads", "pk_uploads",
                    "CREATE UNIQUE INDEX pk_uploads ON ingestion.uploads USING btree (id)"),
                ("uploads", "ux_uploads_user_source_external",
                    "CREATE UNIQUE INDEX ux_uploads_user_source_external ON ingestion.uploads USING btree (user_id, source, external_id)"),
            ],
            indexes);
    }

    [Fact]
    public async Task Constraints_AreOnlyTheNamedPrimaryKeys()
    {
        await using var connection = await OpenAdminAsync();

        // PG18 registra anche i NOT NULL in pg_constraint ('n'): non sono vincoli aggiunti dalla migrazione.
        var constraints = await QueryAsync(connection,
            """
            SELECT conname, contype::text, conrelid::regclass::text, pg_get_constraintdef(oid)
            FROM pg_constraint
            WHERE connamespace = 'ingestion'::regnamespace AND contype <> 'n'
            ORDER BY conname COLLATE "C"
            """,
            r => (r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)));

        Assert.Equal(
            [
                ("pk___ef_migrations_history", "p", "ingestion.\"__EFMigrationsHistory\"", "PRIMARY KEY (migration_id)"),
                ("pk_inbox", "p", "ingestion.inbox", "PRIMARY KEY (consumer, message_id)"),
                ("pk_outbox", "p", "ingestion.outbox", "PRIMARY KEY (id)"),
                ("pk_strava_activity_state", "p", "ingestion.strava_activity_state", "PRIMARY KEY (user_id, external_id)"),
                ("pk_strava_rate_usage", "p", "ingestion.strava_rate_usage", "PRIMARY KEY (id)"),
                ("pk_strava_sync_state", "p", "ingestion.strava_sync_state", "PRIMARY KEY (user_id)"),
                ("pk_sync_jobs", "p", "ingestion.sync_jobs", "PRIMARY KEY (id)"),
                ("pk_uploads", "p", "ingestion.uploads", "PRIMARY KEY (id)"),
                ("pk_webhook_events", "p", "ingestion.webhook_events", "PRIMARY KEY (id)"),
            ],
            constraints);
    }

    [Fact]
    public async Task UniqueIndex_RejectsTheSameUserSourceAndExternalId_ButNotAnotherUser()
    {
        await using var host = IngestionHost.Development(db, nats);
        host.Start();
        var (userId, otherUserId, externalId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid().ToString("N"));

        await using var connection = new NpgsqlConnection(db.ConnectionStringFor("ingestion"));
        await connection.OpenAsync();

        await InsertUploadAsync(connection, userId, "file", externalId);
        await InsertUploadAsync(connection, otherUserId, "file", externalId);   // altro utente: ammesso
        await InsertUploadAsync(connection, userId, "strava", externalId);      // altra fonte: ammesso
        var duplicate = await Assert.ThrowsAsync<PostgresException>(() => InsertUploadAsync(connection, userId, "file", externalId));

        Assert.Equal("23505", duplicate.SqlState);
        Assert.Equal("ux_uploads_user_source_external", duplicate.ConstraintName);
    }

    // ---- Tabelle della sincronizzazione Strava (migrazione AddStravaSyncSchema, T07)

    [Fact]
    public async Task SyncTables_HaveExactlyThePlannedColumnsTypesAndDefaults()
    {
        await using var connection = await OpenAdminAsync();

        await AssertColumnsAsync(connection, "strava_sync_state", new Dictionary<string, string>
        {
            ["user_id"] = "uuid NOT NULL",
            ["sync_id"] = "uuid NULL",
            ["status"] = "character varying(20) NOT NULL",
            ["error_code"] = "character varying(64) NULL",
            ["window_start"] = "timestamp with time zone NOT NULL",
            ["window_end"] = "timestamp with time zone NOT NULL",
            ["next_page"] = "integer NOT NULL DEFAULT 1",
            ["found_count"] = "integer NOT NULL DEFAULT 0",
            ["imported_count"] = "integer NOT NULL DEFAULT 0",
            ["failed_count"] = "integer NOT NULL DEFAULT 0",
            ["last_connection_event_at"] = "timestamp with time zone NOT NULL",
            ["last_synced_at"] = "timestamp with time zone NULL",
            ["updated_at"] = "timestamp with time zone NOT NULL",
        });

        await AssertColumnsAsync(connection, "sync_jobs", new Dictionary<string, string>
        {
            ["id"] = "uuid NOT NULL",
            ["user_id"] = "uuid NULL",
            ["sync_id"] = "uuid NULL",
            ["kind"] = "character varying(32) NOT NULL",
            ["payload"] = "text NOT NULL",
            ["priority"] = "smallint NOT NULL",
            ["state"] = "character varying(16) NOT NULL",
            ["attempts"] = "integer NOT NULL DEFAULT 0",
            ["next_attempt_at"] = "timestamp with time zone NOT NULL",
            ["locked_until"] = "timestamp with time zone NULL",
            ["dedup_key"] = "character varying(256) NULL",
            ["last_error_code"] = "character varying(64) NULL",
            ["created_at"] = "timestamp with time zone NOT NULL",
        });

        await AssertColumnsAsync(connection, "webhook_events", new Dictionary<string, string>
        {
            ["id"] = "uuid NOT NULL",
            ["dedup_key"] = "character varying(128) NOT NULL",
            ["owner_id"] = "bigint NOT NULL",
            ["object_type"] = "character varying(16) NOT NULL",
            ["object_id"] = "bigint NOT NULL",
            ["aspect_type"] = "character varying(16) NOT NULL",
            ["event_time"] = "bigint NOT NULL",
            ["received_at"] = "timestamp with time zone NOT NULL",
            ["processed_at"] = "timestamp with time zone NULL",
        });

        await AssertColumnsAsync(connection, "strava_activity_state", new Dictionary<string, string>
        {
            ["user_id"] = "uuid NOT NULL",
            ["external_id"] = "character varying(256) NOT NULL",
            ["content_hash"] = "character varying(64) NOT NULL",
            ["published_at"] = "timestamp with time zone NOT NULL",
        });

        await AssertColumnsAsync(connection, "strava_rate_usage", new Dictionary<string, string>
        {
            ["id"] = "smallint NOT NULL",
            ["window_start"] = "timestamp with time zone NOT NULL",
            ["usage_15min"] = "integer NOT NULL",
            ["limit_15min"] = "integer NOT NULL",
            ["usage_day"] = "integer NOT NULL",
            ["limit_day"] = "integer NOT NULL",
            ["paused_until"] = "timestamp with time zone NULL",
            ["updated_at"] = "timestamp with time zone NOT NULL",
        });

        await AssertColumnsAsync(connection, "inbox", new Dictionary<string, string>
        {
            ["message_id"] = "uuid NOT NULL",
            ["consumer"] = "text NOT NULL",
            ["processed_at"] = "timestamp with time zone NOT NULL",
        });
    }

    [Fact]
    public async Task SyncTables_HaveExactlyThePlannedIndexes_IncludingThePartialUniqueDedupIndex()
    {
        await using var connection = await OpenAdminAsync();

        var indexes = await QueryAsync(connection,
            """
            SELECT tablename, indexname, indexdef
            FROM pg_indexes
            WHERE schemaname = 'ingestion'
              AND tablename IN ('sync_jobs', 'webhook_events', 'strava_sync_state', 'strava_activity_state', 'strava_rate_usage', 'inbox')
            ORDER BY tablename COLLATE "C", indexname COLLATE "C"
            """,
            r => (r.GetString(0), r.GetString(1), r.GetString(2)));

        Assert.Equal(
            [
                ("inbox", "pk_inbox", "CREATE UNIQUE INDEX pk_inbox ON ingestion.inbox USING btree (consumer, message_id)"),
                ("strava_activity_state", "pk_strava_activity_state",
                    "CREATE UNIQUE INDEX pk_strava_activity_state ON ingestion.strava_activity_state USING btree (user_id, external_id)"),
                ("strava_rate_usage", "pk_strava_rate_usage",
                    "CREATE UNIQUE INDEX pk_strava_rate_usage ON ingestion.strava_rate_usage USING btree (id)"),
                ("strava_sync_state", "pk_strava_sync_state",
                    "CREATE UNIQUE INDEX pk_strava_sync_state ON ingestion.strava_sync_state USING btree (user_id)"),
                ("sync_jobs", "ix_sync_jobs_state_priority_next_attempt_at",
                    "CREATE INDEX ix_sync_jobs_state_priority_next_attempt_at ON ingestion.sync_jobs USING btree (state, priority, next_attempt_at)"),
                ("sync_jobs", "ix_sync_jobs_sync_id", "CREATE INDEX ix_sync_jobs_sync_id ON ingestion.sync_jobs USING btree (sync_id)"),
                ("sync_jobs", "ix_sync_jobs_user_id", "CREATE INDEX ix_sync_jobs_user_id ON ingestion.sync_jobs USING btree (user_id)"),
                ("sync_jobs", "pk_sync_jobs", "CREATE UNIQUE INDEX pk_sync_jobs ON ingestion.sync_jobs USING btree (id)"),
                ("sync_jobs", "ux_sync_jobs_dedup_key_queued",
                    "CREATE UNIQUE INDEX ux_sync_jobs_dedup_key_queued ON ingestion.sync_jobs USING btree (dedup_key) WHERE ((state)::text = 'queued'::text)"),
                ("webhook_events", "pk_webhook_events", "CREATE UNIQUE INDEX pk_webhook_events ON ingestion.webhook_events USING btree (id)"),
                ("webhook_events", "ux_webhook_events_dedup_key",
                    "CREATE UNIQUE INDEX ux_webhook_events_dedup_key ON ingestion.webhook_events USING btree (dedup_key)"),
            ],
            indexes);
    }

    [Fact]
    public async Task DedupIndex_RejectsTwoQueuedJobsWithTheSameKey_ButNotARunningOne()
    {
        await using var host = IngestionHost.Development(db, nats);
        host.Start();
        var key = $"k-{Guid.NewGuid():N}";

        await using var connection = new NpgsqlConnection(db.ConnectionStringFor("ingestion"));
        await connection.OpenAsync();

        await InsertJobAsync(connection, "queued", key);
        var duplicate = await Assert.ThrowsAsync<PostgresException>(() => InsertJobAsync(connection, "queued", key));
        Assert.Equal("23505", duplicate.SqlState);
        Assert.Equal("ux_sync_jobs_dedup_key_queued", duplicate.ConstraintName);

        await InsertJobAsync(connection, "running", key);   // la deduplica vale solo tra i lavori in coda
        await InsertJobAsync(connection, "running", key);
        await InsertJobAsync(connection, "queued", null);   // senza chiave: nessuna deduplica
        await InsertJobAsync(connection, "queued", null);
    }

    private static async Task InsertJobAsync(NpgsqlConnection connection, string state, string? dedupKey)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO ingestion.sync_jobs (id, kind, payload, priority, state, attempts, next_attempt_at, dedup_key, created_at)
            VALUES (@id, 'prova', '{}', 0, @state, 0, now(), @key, now())
            """,
            connection);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("state", state);
        command.Parameters.AddWithValue("key", (object?)dedupKey ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task AssertColumnsAsync(NpgsqlConnection connection, string table, Dictionary<string, string> expected)
    {
        var rows = await QueryAsync(connection,
            """
            SELECT a.attname,
                   format_type(a.atttypid, a.atttypmod) || CASE WHEN a.attnotnull THEN ' NOT NULL' ELSE ' NULL' END
                       || COALESCE(' DEFAULT ' || pg_get_expr(d.adbin, d.adrelid), '')
            FROM pg_attribute a
            LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
            WHERE a.attrelid = ('ingestion.' || @table)::regclass AND a.attnum > 0 AND NOT a.attisdropped
            """,
            r => (r.GetString(0), r.GetString(1)),
            ("table", table));

        Assert.Equal(
            expected.OrderBy(p => p.Key, StringComparer.Ordinal),
            rows.ToDictionary(r => r.Item1, r => r.Item2).OrderBy(p => p.Key, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Model_HasNoPendingChanges_AgainstTheMigrationSnapshot()
    {
        await using var host = IngestionHost.Development(db, nats);
        host.Start();
        await using var scope = host.Services.CreateAsyncScope();

        var context = scope.ServiceProvider.GetRequiredService<IngestionDbContext>();

        Assert.False(context.Database.HasPendingModelChanges());
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
    }

    private static async Task<Dictionary<string, (string Type, string Nullable, string? Default)>> ColumnsAsync(
        NpgsqlConnection connection, string table)
    {
        var rows = await QueryAsync(connection,
            """
            SELECT column_name, data_type, is_nullable, column_default
            FROM information_schema.columns
            WHERE table_schema = 'ingestion' AND table_name = @table
            """,
            r => (r.GetString(0), (r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3))),
            ("table", table));
        return rows.ToDictionary(r => r.Item1, r => r.Item2);
    }

    private static async Task InsertUploadAsync(NpgsqlConnection connection, Guid userId, string source, string externalId)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO ingestion.uploads (id, user_id, source, external_id, file_name, size_bytes, created_at)
            VALUES (@id, @user, @source, @external, 'corsa.gpx', 10, now())
            """,
            connection);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("source", source);
        command.Parameters.AddWithValue("external", externalId);
        await command.ExecuteNonQueryAsync();
    }
}
