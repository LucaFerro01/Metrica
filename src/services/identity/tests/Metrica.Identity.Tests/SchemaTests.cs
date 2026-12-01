using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// Schema prodotto dalla migrazione iniziale, confrontato con «Schema changes» di T04 (REQ-028): avvio con migrazioni,
/// forma esatta di tabelle, colonne, indici, chiavi e chiavi estere, nessun oggetto fuori dallo schema <c>identity</c>,
/// ruolo <c>identity_svc</c> senza accesso agli schemi altrui (e viceversa).
///
/// <para>Il database della fixture e' condiviso tra tutte le classi di test e le righe inserite qui NON si ripuliscono:
/// ogni test usa identificativi, email e atleti unici (GUID e numeri casuali) e, dove conta le righe, filtra per i
/// propri identificativi. Nessun test deve contare o presumere il contenuto globale delle tabelle (vale anche per
/// i test dei task successivi che usano lo stesso database).</para>
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Schema")]
public sealed class SchemaTests(TimescaleFixture db, NatsFixture nats)
{
    /// <summary>Tabelle attese nello schema (con la storia delle migrazioni), in ordine di collazione "C".</summary>
    public static readonly IReadOnlyList<string> ExpectedTables =
    [
        "__EFMigrationsHistory",
        "oidc_applications",
        "oidc_authorizations",
        "oidc_scopes",
        "oidc_tokens",
        "outbox",
        "strava_connections",
        "user_claims",
        "user_logins",
        "user_tokens",
        "users",
    ];

    private sealed record Column(string Type, string Nullable, string? Default = null, int? MaxLength = null, string Identity = "NO");

    private static Column Uuid(bool nullable = false) => new("uuid", nullable ? "YES" : "NO");

    private static Column Text(bool nullable = false) => new("text", nullable ? "YES" : "NO");

    private static Column Varchar(int length, bool nullable = true) => new("character varying", nullable ? "YES" : "NO", null, length);

    private static Column Timestamptz(bool nullable = false) => new("timestamp with time zone", nullable ? "YES" : "NO");

    private static Column Boolean() => new("boolean", "NO");

    private static Column Integer() => new("integer", "NO");

    private async Task<NpgsqlConnection> OpenAdminAsync()
    {
        // L'host in Development applica le migrazioni all'avvio: dopo Start lo schema esiste.
        await using var host = IdentityHost.Development(db, nats);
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

    private static async Task<Dictionary<string, Column>> ColumnsAsync(NpgsqlConnection connection, string table)
    {
        var rows = await QueryAsync(connection,
            """
            SELECT column_name, data_type, is_nullable, column_default, character_maximum_length, is_identity
            FROM information_schema.columns
            WHERE table_schema = 'identity' AND table_name = @table
            """,
            r => (r.GetString(0), new Column(
                r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetInt32(4), r.GetString(5))),
            ("table", table));
        return rows.ToDictionary(r => r.Item1, r => r.Item2);
    }

    private static void AssertColumns(Dictionary<string, Column> expected, Dictionary<string, Column> actual) =>
        Assert.Equal(
            expected.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}: {p.Value}"),
            actual.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}: {p.Value}"));

    // ------------------------------------------------------------------------------------------ tabelle e storia

    [Fact]
    public async Task Startup_AppliesMigrations_AndCreatesOnlyThePlannedTablesInTheServiceSchema()
    {
        await using var connection = await OpenAdminAsync();

        var tables = await QueryAsync(connection,
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'identity' ORDER BY table_name COLLATE \"C\"",
            r => r.GetString(0));

        Assert.Equal(ExpectedTables, tables);

        // L'unica sequenza e' quella della colonna identita' di user_claims.
        var sequences = await QueryAsync(connection,
            "SELECT relname FROM pg_class WHERE relnamespace = 'identity'::regnamespace AND relkind = 'S'",
            r => r.GetString(0));
        Assert.Equal(["user_claims_id_seq"], sequences);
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
    public async Task MigrationsHistory_LivesInTheServiceSchema_WithTheTwoPlannedMigrations()
    {
        await using var connection = await OpenAdminAsync();

        var migrations = await QueryAsync(connection,
            "SELECT migration_id FROM identity.\"__EFMigrationsHistory\" ORDER BY migration_id", r => r.GetString(0));

        Assert.Equal(2, migrations.Count);
        Assert.Matches(@"^\d{14}_InitialIdentitySchema$", migrations[0]);
        Assert.Matches(@"^\d{14}_AddStravaConnectionStatus$", migrations[1]);
    }

    [Fact]
    public async Task Model_HasNoPendingChanges_AgainstTheMigrationSnapshot()
    {
        await using var host = IdentityHost.Development(db, nats);
        host.Start();
        await using var scope = host.Services.CreateAsyncScope();

        var context = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();

        Assert.False(context.Database.HasPendingModelChanges());
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
    }

    // ------------------------------------------------------------------------------------------ colonne

    [Fact]
    public async Task UsersTable_HasExactlyThePlannedColumns()
    {
        await using var connection = await OpenAdminAsync();

        AssertColumns(
            new Dictionary<string, Column>
            {
                ["id"] = Uuid(),
                ["user_name"] = Varchar(256),
                ["normalized_user_name"] = Varchar(256),
                ["email"] = Varchar(256),
                ["normalized_email"] = Varchar(256),
                ["email_confirmed"] = Boolean(),
                ["password_hash"] = Text(nullable: true),
                ["security_stamp"] = Text(nullable: true),
                ["concurrency_stamp"] = Text(nullable: true),
                ["phone_number"] = Text(nullable: true),
                ["phone_number_confirmed"] = Boolean(),
                ["two_factor_enabled"] = Boolean(),
                ["lockout_end"] = Timestamptz(nullable: true),
                ["lockout_enabled"] = Boolean(),
                ["access_failed_count"] = Integer(),
                ["display_name"] = Text(),
                ["created_at"] = Timestamptz(),
            },
            await ColumnsAsync(connection, "users"));
    }

    [Fact]
    public async Task UserClaimsLoginsAndTokens_HaveExactlyThePlannedColumns()
    {
        await using var connection = await OpenAdminAsync();

        AssertColumns(
            new Dictionary<string, Column>
            {
                ["id"] = new("integer", "NO", null, null, "YES"),
                ["user_id"] = Uuid(),
                ["claim_type"] = Text(nullable: true),
                ["claim_value"] = Text(nullable: true),
            },
            await ColumnsAsync(connection, "user_claims"));
        AssertColumns(
            new Dictionary<string, Column>
            {
                ["login_provider"] = Text(),
                ["provider_key"] = Text(),
                ["provider_display_name"] = Text(nullable: true),
                ["user_id"] = Uuid(),
            },
            await ColumnsAsync(connection, "user_logins"));
        AssertColumns(
            new Dictionary<string, Column>
            {
                ["user_id"] = Uuid(),
                ["login_provider"] = Text(),
                ["name"] = Text(),
                ["value"] = Text(nullable: true),
            },
            await ColumnsAsync(connection, "user_tokens"));
    }

    [Fact]
    public async Task OpenIddictTables_HaveExactlyTheColumnsOfOpenIddictEntityFrameworkCore_WithGuidKeys()
    {
        await using var connection = await OpenAdminAsync();

        AssertColumns(
            new Dictionary<string, Column>
            {
                ["id"] = Uuid(),
                ["application_type"] = Varchar(50),
                ["client_id"] = Varchar(100),
                ["client_secret"] = Text(nullable: true),
                ["client_type"] = Varchar(50),
                ["concurrency_token"] = Varchar(50),
                ["consent_type"] = Varchar(50),
                ["display_name"] = Text(nullable: true),
                ["display_names"] = Text(nullable: true),
                ["json_web_key_set"] = Text(nullable: true),
                ["permissions"] = Text(nullable: true),
                ["post_logout_redirect_uris"] = Text(nullable: true),
                ["properties"] = Text(nullable: true),
                ["redirect_uris"] = Text(nullable: true),
                ["requirements"] = Text(nullable: true),
                ["settings"] = Text(nullable: true),
            },
            await ColumnsAsync(connection, "oidc_applications"));
        AssertColumns(
            new Dictionary<string, Column>
            {
                ["id"] = Uuid(),
                ["application_id"] = Uuid(nullable: true),
                ["concurrency_token"] = Varchar(50),
                ["creation_date"] = Timestamptz(nullable: true),
                ["properties"] = Text(nullable: true),
                ["scopes"] = Text(nullable: true),
                ["status"] = Varchar(50),
                ["subject"] = Varchar(400),
                ["type"] = Varchar(50),
            },
            await ColumnsAsync(connection, "oidc_authorizations"));
        AssertColumns(
            new Dictionary<string, Column>
            {
                ["id"] = Uuid(),
                ["concurrency_token"] = Varchar(50),
                ["description"] = Text(nullable: true),
                ["descriptions"] = Text(nullable: true),
                ["display_name"] = Text(nullable: true),
                ["display_names"] = Text(nullable: true),
                ["name"] = Varchar(200),
                ["properties"] = Text(nullable: true),
                ["resources"] = Text(nullable: true),
            },
            await ColumnsAsync(connection, "oidc_scopes"));
        AssertColumns(
            new Dictionary<string, Column>
            {
                ["id"] = Uuid(),
                ["application_id"] = Uuid(nullable: true),
                ["authorization_id"] = Uuid(nullable: true),
                ["concurrency_token"] = Varchar(50),
                ["creation_date"] = Timestamptz(nullable: true),
                ["expiration_date"] = Timestamptz(nullable: true),
                ["payload"] = Text(nullable: true),
                ["properties"] = Text(nullable: true),
                ["redemption_date"] = Timestamptz(nullable: true),
                ["reference_id"] = Varchar(100),
                ["status"] = Varchar(50),
                ["subject"] = Varchar(400),
                ["type"] = Varchar(150),
            },
            await ColumnsAsync(connection, "oidc_tokens"));
    }

    [Fact]
    public async Task StravaConnectionsAndOutbox_HaveExactlyThePlannedColumns()
    {
        await using var connection = await OpenAdminAsync();

        AssertColumns(
            new Dictionary<string, Column>
            {
                ["user_id"] = Uuid(),
                ["athlete_id"] = new("bigint", "NO"),
                ["access_token_enc"] = new("bytea", "NO"),
                ["refresh_token_enc"] = new("bytea", "NO"),
                ["key_id"] = Text(),
                ["expires_at"] = Timestamptz(),
                ["scope"] = Text(),
                ["linked_at"] = Timestamptz(),
                ["status"] = new("text", "NO", Default: "'active'::text"),
            },
            await ColumnsAsync(connection, "strava_connections"));
        AssertColumns(
            new Dictionary<string, Column>
            {
                ["id"] = Uuid(),
                ["subject"] = Text(),
                ["type"] = Text(),
                ["payload"] = new("bytea", "NO"),
                ["created_at"] = Timestamptz(),
                ["published_at"] = Timestamptz(nullable: true),
                ["attempts"] = new("integer", "NO", "0"),
                ["last_error"] = Text(nullable: true),
            },
            await ColumnsAsync(connection, "outbox"));
    }

    // ------------------------------------------------------------------------------------------ indici e vincoli

    [Fact]
    public async Task Indexes_AreExactlyThePlannedOnes()
    {
        await using var connection = await OpenAdminAsync();

        var indexes = await QueryAsync(connection,
            """
            SELECT tablename, indexname, indexdef
            FROM pg_indexes
            WHERE schemaname = 'identity'
            ORDER BY tablename COLLATE "C", indexname COLLATE "C"
            """,
            r => (r.GetString(0), r.GetString(1), r.GetString(2)));

        Assert.Equal(
            [
                ("__EFMigrationsHistory", "pk___ef_migrations_history",
                    "CREATE UNIQUE INDEX pk___ef_migrations_history ON identity.\"__EFMigrationsHistory\" USING btree (migration_id)"),
                ("oidc_applications", "ix_oidc_applications_client_id",
                    "CREATE UNIQUE INDEX ix_oidc_applications_client_id ON identity.oidc_applications USING btree (client_id)"),
                ("oidc_applications", "pk_oidc_applications",
                    "CREATE UNIQUE INDEX pk_oidc_applications ON identity.oidc_applications USING btree (id)"),
                ("oidc_authorizations", "ix_oidc_authorizations_application_id_status_subject_type",
                    "CREATE INDEX ix_oidc_authorizations_application_id_status_subject_type ON identity.oidc_authorizations USING btree (application_id, status, subject, type)"),
                ("oidc_authorizations", "pk_oidc_authorizations",
                    "CREATE UNIQUE INDEX pk_oidc_authorizations ON identity.oidc_authorizations USING btree (id)"),
                ("oidc_scopes", "ix_oidc_scopes_name",
                    "CREATE UNIQUE INDEX ix_oidc_scopes_name ON identity.oidc_scopes USING btree (name)"),
                ("oidc_scopes", "pk_oidc_scopes",
                    "CREATE UNIQUE INDEX pk_oidc_scopes ON identity.oidc_scopes USING btree (id)"),
                ("oidc_tokens", "ix_oidc_tokens_application_id_status_subject_type",
                    "CREATE INDEX ix_oidc_tokens_application_id_status_subject_type ON identity.oidc_tokens USING btree (application_id, status, subject, type)"),
                ("oidc_tokens", "ix_oidc_tokens_authorization_id",
                    "CREATE INDEX ix_oidc_tokens_authorization_id ON identity.oidc_tokens USING btree (authorization_id)"),
                ("oidc_tokens", "ix_oidc_tokens_reference_id",
                    "CREATE UNIQUE INDEX ix_oidc_tokens_reference_id ON identity.oidc_tokens USING btree (reference_id)"),
                ("oidc_tokens", "pk_oidc_tokens",
                    "CREATE UNIQUE INDEX pk_oidc_tokens ON identity.oidc_tokens USING btree (id)"),
                ("outbox", "ix_outbox_unpublished",
                    "CREATE INDEX ix_outbox_unpublished ON identity.outbox USING btree (created_at) WHERE (published_at IS NULL)"),
                ("outbox", "pk_outbox",
                    "CREATE UNIQUE INDEX pk_outbox ON identity.outbox USING btree (id)"),
                ("strava_connections", "pk_strava_connections",
                    "CREATE UNIQUE INDEX pk_strava_connections ON identity.strava_connections USING btree (user_id)"),
                ("strava_connections", "ux_strava_connections_athlete_id",
                    "CREATE UNIQUE INDEX ux_strava_connections_athlete_id ON identity.strava_connections USING btree (athlete_id)"),
                ("user_claims", "ix_user_claims_user_id",
                    "CREATE INDEX ix_user_claims_user_id ON identity.user_claims USING btree (user_id)"),
                ("user_claims", "pk_user_claims",
                    "CREATE UNIQUE INDEX pk_user_claims ON identity.user_claims USING btree (id)"),
                ("user_logins", "ix_user_logins_user_id",
                    "CREATE INDEX ix_user_logins_user_id ON identity.user_logins USING btree (user_id)"),
                ("user_logins", "pk_user_logins",
                    "CREATE UNIQUE INDEX pk_user_logins ON identity.user_logins USING btree (login_provider, provider_key)"),
                ("user_tokens", "pk_user_tokens",
                    "CREATE UNIQUE INDEX pk_user_tokens ON identity.user_tokens USING btree (user_id, login_provider, name)"),
                ("users", "pk_users",
                    "CREATE UNIQUE INDEX pk_users ON identity.users USING btree (id)"),
                ("users", "ux_users_normalized_email",
                    "CREATE UNIQUE INDEX ux_users_normalized_email ON identity.users USING btree (normalized_email)"),
                ("users", "ux_users_normalized_user_name",
                    "CREATE UNIQUE INDEX ux_users_normalized_user_name ON identity.users USING btree (normalized_user_name)"),
            ],
            indexes);
    }

    [Fact]
    public async Task Constraints_AreOnlyTheNamedPrimaryKeysAndTheForeignKeysWithTheirDeleteRule()
    {
        await using var connection = await OpenAdminAsync();

        // PG18 registra anche i NOT NULL in pg_constraint ('n'): non sono vincoli aggiunti dalla migrazione.
        var constraints = await QueryAsync(connection,
            """
            SELECT conname, contype::text, conrelid::regclass::text, pg_get_constraintdef(oid)
            FROM pg_constraint
            WHERE connamespace = 'identity'::regnamespace AND contype <> 'n'
            ORDER BY conname COLLATE "C"
            """,
            r => (r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)));

        Assert.Equal(
            [
                ("fk_oidc_authorizations_oidc_applications_application_id", "f", "identity.oidc_authorizations",
                    "FOREIGN KEY (application_id) REFERENCES identity.oidc_applications(id)"),
                ("fk_oidc_tokens_oidc_applications_application_id", "f", "identity.oidc_tokens",
                    "FOREIGN KEY (application_id) REFERENCES identity.oidc_applications(id)"),
                ("fk_oidc_tokens_oidc_authorizations_authorization_id", "f", "identity.oidc_tokens",
                    "FOREIGN KEY (authorization_id) REFERENCES identity.oidc_authorizations(id)"),
                ("fk_strava_connections_users_user_id", "f", "identity.strava_connections",
                    "FOREIGN KEY (user_id) REFERENCES identity.users(id) ON DELETE CASCADE"),
                ("fk_user_claims_users_user_id", "f", "identity.user_claims",
                    "FOREIGN KEY (user_id) REFERENCES identity.users(id) ON DELETE CASCADE"),
                ("fk_user_logins_users_user_id", "f", "identity.user_logins",
                    "FOREIGN KEY (user_id) REFERENCES identity.users(id) ON DELETE CASCADE"),
                ("fk_user_tokens_users_user_id", "f", "identity.user_tokens",
                    "FOREIGN KEY (user_id) REFERENCES identity.users(id) ON DELETE CASCADE"),
                ("pk___ef_migrations_history", "p", "identity.\"__EFMigrationsHistory\"", "PRIMARY KEY (migration_id)"),
                ("pk_oidc_applications", "p", "identity.oidc_applications", "PRIMARY KEY (id)"),
                ("pk_oidc_authorizations", "p", "identity.oidc_authorizations", "PRIMARY KEY (id)"),
                ("pk_oidc_scopes", "p", "identity.oidc_scopes", "PRIMARY KEY (id)"),
                ("pk_oidc_tokens", "p", "identity.oidc_tokens", "PRIMARY KEY (id)"),
                ("pk_outbox", "p", "identity.outbox", "PRIMARY KEY (id)"),
                ("pk_strava_connections", "p", "identity.strava_connections", "PRIMARY KEY (user_id)"),
                ("pk_user_claims", "p", "identity.user_claims", "PRIMARY KEY (id)"),
                ("pk_user_logins", "p", "identity.user_logins", "PRIMARY KEY (login_provider, provider_key)"),
                ("pk_user_tokens", "p", "identity.user_tokens", "PRIMARY KEY (user_id, login_provider, name)"),
                ("pk_users", "p", "identity.users", "PRIMARY KEY (id)"),
            ],
            constraints);
    }

    // ------------------------------------------------------------------------------------------ comportamento dei vincoli

    [Fact]
    public async Task NormalizedEmail_IsUnique_ButAcceptsManyNulls_AndNormalizedUserNameIsUnique()
    {
        await using var host = IdentityHost.Development(db, nats);
        host.Start();
        await using var connection = new NpgsqlConnection(db.ConnectionStringFor("identity"));
        await connection.OpenAsync();
        var suffix = Guid.NewGuid().ToString("N");

        // Account nati da Strava: senza email. Piu' valori nulli ammessi.
        await InsertUserAsync(connection, Guid.NewGuid(), email: null);
        await InsertUserAsync(connection, Guid.NewGuid(), email: null);
        await InsertUserAsync(connection, Guid.NewGuid(), email: null);

        await InsertUserAsync(connection, Guid.NewGuid(), email: $"UNO-{suffix}@ESEMPIO.IT");
        var duplicateEmail = await Assert.ThrowsAsync<PostgresException>(
            () => InsertUserAsync(connection, Guid.NewGuid(), email: $"UNO-{suffix}@ESEMPIO.IT"));
        Assert.Equal("23505", duplicateEmail.SqlState);
        Assert.Equal(IdentityDbContext.UsersNormalizedEmailIndexName, duplicateEmail.ConstraintName);

        var sameName = Guid.NewGuid();
        await InsertUserAsync(connection, sameName, email: null);
        var duplicateName = await Assert.ThrowsAsync<PostgresException>(() => InsertUserAsync(connection, Guid.NewGuid(), email: null, userName: sameName.ToString("D")));
        Assert.Equal("23505", duplicateName.SqlState);
        Assert.Equal(IdentityDbContext.UsersNormalizedUserNameIndexName, duplicateName.ConstraintName);
    }

    [Fact]
    public async Task StravaConnections_AthleteIsUnique_OneConnectionPerUser_AndTheUserMustExist()
    {
        await using var host = IdentityHost.Development(db, nats);
        host.Start();
        await using var connection = new NpgsqlConnection(db.ConnectionStringFor("identity"));
        await connection.OpenAsync();
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        var athlete = Random.Shared.NextInt64(1_000_000_000, long.MaxValue);
        await InsertUserAsync(connection, first, email: null);
        await InsertUserAsync(connection, second, email: null);

        await InsertConnectionAsync(connection, first, athlete);

        var sameAthlete = await Assert.ThrowsAsync<PostgresException>(() => InsertConnectionAsync(connection, second, athlete));
        Assert.Equal("23505", sameAthlete.SqlState);
        Assert.Equal(IdentityDbContext.StravaAthleteIndexName, sameAthlete.ConstraintName);

        var sameUser = await Assert.ThrowsAsync<PostgresException>(() => InsertConnectionAsync(connection, first, athlete + 1));
        Assert.Equal("23505", sameUser.SqlState);
        Assert.Equal("pk_strava_connections", sameUser.ConstraintName);

        var orphan = await Assert.ThrowsAsync<PostgresException>(() => InsertConnectionAsync(connection, Guid.NewGuid(), athlete + 2));
        Assert.Equal("23503", orphan.SqlState);
        Assert.Equal("fk_strava_connections_users_user_id", orphan.ConstraintName);
    }

    [Fact]
    public async Task DeletingAUser_DeletesItsConnectionClaimsLoginsAndTokens()
    {
        await using var host = IdentityHost.Development(db, nats);
        host.Start();
        await using var connection = new NpgsqlConnection(db.ConnectionStringFor("identity"));
        await connection.OpenAsync();
        var (user, other) = (Guid.NewGuid(), Guid.NewGuid());
        await InsertUserAsync(connection, user, email: null);
        await InsertUserAsync(connection, other, email: null);
        foreach (var owner in new[] { user, other })
        {
            await InsertConnectionAsync(connection, owner, Random.Shared.NextInt64(1_000_000_000, long.MaxValue));
            await ExecuteAsync(connection, "INSERT INTO identity.user_claims (user_id, claim_type, claim_value) VALUES (@u, 't', 'v')", ("u", owner));
            await ExecuteAsync(connection, "INSERT INTO identity.user_logins (login_provider, provider_key, user_id) VALUES ('Strava', @k, @u)", ("k", owner.ToString("N")), ("u", owner));
            await ExecuteAsync(connection, "INSERT INTO identity.user_tokens (user_id, login_provider, name) VALUES (@u, 'Strava', 'n')", ("u", owner));
        }

        await ExecuteAsync(connection, "DELETE FROM identity.users WHERE id = @u", ("u", user));

        foreach (var table in new[] { "strava_connections", "user_claims", "user_logins", "user_tokens" })
        {
            var column = "user_id";
            Assert.Equal(0L, await ScalarAsync(connection, $"SELECT count(*) FROM identity.{table} WHERE {column} = @u", ("u", user)));
            Assert.Equal(1L, await ScalarAsync(connection, $"SELECT count(*) FROM identity.{table} WHERE {column} = @u", ("u", other)));
        }
    }

    // ------------------------------------------------------------------------------------------ ruolo identity_svc

    [Fact]
    public async Task IdentitySvc_OwnsItsSchema_AndCannotTouchTheOtherServicesSchemas()
    {
        await using var host = IdentityHost.Development(db, nats);
        host.Start();
        await using var connection = new NpgsqlConnection(db.ConnectionStringFor("identity"));
        await connection.OpenAsync();

        Assert.Equal("identity_svc", await ScalarStringAsync(connection, "SELECT nspowner::regrole::text FROM pg_namespace WHERE nspname = 'identity'"));

        foreach (var schema in new[] { "ingestion", "activities", "analytics", "training_plan" })
        {
            Assert.False(
                (bool)(await ScalarAsync(connection, "SELECT has_schema_privilege('identity_svc', @s, 'USAGE') OR has_schema_privilege('identity_svc', @s, 'CREATE')", ("s", schema)))!,
                $"identity_svc non deve avere privilegi sullo schema {schema}.");
        }

        // 42501 = insufficient_privilege: lo schema di ingestion e' esistente (script di init) ma il ruolo non vi accede.
        var read = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, "SELECT 1 FROM ingestion.uploads"));
        Assert.Equal("42501", read.SqlState);
        var write = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, "CREATE TABLE ingestion.intruso (id int)"));
        Assert.Equal("42501", write.SqlState);
        var activities = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, "CREATE TABLE activities.intruso (id int)"));
        Assert.Equal("42501", activities.SqlState);
        var publicSchema = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, "CREATE TABLE public.intruso (id int)"));
        Assert.Equal("42501", publicSchema.SqlState);

        // E il proprio schema e' scrivibile.
        await ExecuteAsync(connection, "CREATE TABLE identity.prova_t04 (id int)");
        await ExecuteAsync(connection, "DROP TABLE identity.prova_t04");
    }

    [Fact]
    public async Task TheOtherServicesRoles_CannotReadTheIdentityTables_REQ012()
    {
        await using var host = IdentityHost.Development(db, nats);
        host.Start();   // le tabelle esistono: il rifiuto e' dei permessi, non di una tabella mancante

        // Ruoli di tutti gli altri servizi della fixture (ingestion, activities, analytics, training_plan).
        var others = TimescaleFixture.Services.Where(service => service != "identity").ToList();
        Assert.Contains("ingestion", others);
        Assert.Contains("activities", others);

        foreach (var service in others)
        {
            await using var connection = new NpgsqlConnection(db.ConnectionStringFor(service));
            await connection.OpenAsync();

            foreach (var table in new[] { "strava_connections", "users", "oidc_tokens", "outbox" })
            {
                var denied = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, $"SELECT 1 FROM identity.{table}"));
                Assert.True(denied.SqlState == "42501", $"{service}_svc deve ricevere 42501 su identity.{table}, ha ricevuto {denied.SqlState}.");
            }

            var write = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, "DELETE FROM identity.strava_connections"));
            Assert.Equal("42501", write.SqlState);
        }
    }

    private static Task InsertUserAsync(NpgsqlConnection connection, Guid id, string? email, string? userName = null) =>
        ExecuteAsync(
            connection,
            """
            INSERT INTO identity.users
                (id, user_name, normalized_user_name, email, normalized_email, email_confirmed, phone_number_confirmed,
                 two_factor_enabled, lockout_enabled, access_failed_count, display_name, created_at)
            VALUES (@id, @name, @name, @email, @normalized, false, false, false, true, 0, 'Prova', now())
            """,
            ("id", id),
            ("name", userName ?? id.ToString("D")),
            ("email", (object?)email ?? DBNull.Value),
            ("normalized", (object?)email?.ToUpperInvariant() ?? DBNull.Value));

    private static Task InsertConnectionAsync(NpgsqlConnection connection, Guid userId, long athleteId) =>
        ExecuteAsync(
            connection,
            """
            INSERT INTO identity.strava_connections
                (user_id, athlete_id, access_token_enc, refresh_token_enc, key_id, expires_at, scope, linked_at)
            VALUES (@u, @a, '\x01'::bytea, '\x02'::bytea, 'test', now(), 'read,activity:read_all', now())
            """,
            ("u", userId),
            ("a", athleteId));

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return await command.ExecuteScalarAsync();
    }

    private static async Task<string> ScalarStringAsync(NpgsqlConnection connection, string sql) =>
        (string)(await ScalarAsync(connection, sql))!;
}
