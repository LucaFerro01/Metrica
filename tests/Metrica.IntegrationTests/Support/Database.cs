using Npgsql;
using Metrica.TestInfrastructure;

namespace Metrica.IntegrationTests.Support;

/// <summary>Riga di <c>activities.activities</c>.</summary>
internal sealed record ActivityRow(
    Guid Id, Guid UserId, string Source, string ExternalId, string Sport, DateTime StartTime, double ElapsedSeconds,
    double MovingSeconds, double DistanceMeters, double? ElevationGainMeters, double? AvgHeartRate, double? MaxHeartRate,
    double? AvgPowerWatts, double? AvgCadence);

/// <summary>Riga di <c>ingestion.outbox</c> (senza payload).</summary>
internal sealed record OutboxRow(Guid Id, string Subject, string Type, DateTime? PublishedAt, int Attempts);

/// <summary>Riga di <c>identity.users</c>.</summary>
internal sealed record IdentityUserRow(Guid Id, string? Email, string DisplayName, string? PasswordHash, DateTimeOffset? LockoutEnd, int AccessFailedCount);

/// <summary>Riga di <c>identity.strava_connections</c> (i token cifrati cosi' come stanno nel database).</summary>
internal sealed record StravaConnectionRow(
    Guid UserId, long AthleteId, byte[] AccessTokenEnc, byte[] RefreshTokenEnc, string KeyId, DateTimeOffset ExpiresAt, string Scope);

/// <summary>Riga di <c>identity.outbox</c> con il payload JSON dell'evento.</summary>
internal sealed record IdentityOutboxRow(Guid Id, string Subject, string Type, DateTime? PublishedAt, int Attempts, string Payload);

/// <summary>Punto di <c>activities.activity_stream</c>.</summary>
internal sealed record StreamRow(DateTime Time, double? Latitude, double? Longitude, double? Altitude, double? HeartRate, double? Power, double? Cadence, double? Speed);

/// <summary>
/// Letture e azzeramenti del database come SUPERUTENTE: verifica indipendente da quanto fa il codice sotto test (le scritture
/// dei servizi usano i loro ruoli veri).
/// </summary>
internal sealed class Database(TimescaleFixture fixture)
{
    public TimescaleFixture Fixture { get; } = fixture;

    /// <summary>
    /// Svuota le tabelle degli schemi dei servizi (se esistono gia': alla prima esecuzione le crea la migrazione all'avvio degli host).
    /// Sicuro solo perche' la collection non gira in parallelo e gli host dello scenario non sono ancora avviati.
    /// </summary>
    public Task ResetAsync() => ExecuteAsync(
        """
        DO $$
        BEGIN
            -- Tabella di prova del test sugli schemi: non deve sopravvivere a un test fallito.
            DROP TABLE IF EXISTS ingestion.it_isolation_probe;
            DROP TABLE IF EXISTS activities.it_isolation_probe;
            DROP TABLE IF EXISTS analytics.it_isolation_probe;
            DROP TABLE IF EXISTS training_plan.it_isolation_probe;
            IF to_regclass('ingestion.outbox') IS NOT NULL THEN
                TRUNCATE ingestion.outbox, ingestion.uploads;
            END IF;
            -- Tabelle della sincronizzazione Strava (migrazione AddStravaSyncSchema): esistono solo dopo la seconda migrazione.
            IF to_regclass('ingestion.sync_jobs') IS NOT NULL THEN
                TRUNCATE ingestion.sync_jobs, ingestion.strava_sync_state, ingestion.webhook_events, ingestion.strava_activity_state,
                    ingestion.strava_rate_usage, ingestion.inbox;
            END IF;
            IF to_regclass('activities.activities') IS NOT NULL THEN
                -- Vincolo aggiunto da un test sulla DLQ: non deve sopravvivere a un test fallito.
                ALTER TABLE activities.activity_laps DROP CONSTRAINT IF EXISTS it_forbidden_lap;
                TRUNCATE activities.activity_stream, activities.activity_laps, activities.activity_segment_efforts, activities.activity_tombstones,
                    activities.activity_source_revocations, activities.inbox, activities.outbox, activities.republish_state,
                    activities.event_clock, activities.activities;
            END IF;
            -- Veleno dei test sugli errori del database (vedi InstallProfilePoisonAsync): non deve sopravvivere a un test fallito.
            IF to_regclass('analytics.profile_values') IS NOT NULL THEN
                DROP TRIGGER IF EXISTS it_poison ON analytics.profile_values;
                DROP POLICY IF EXISTS it_poison ON analytics.profile_values;
                ALTER TABLE analytics.profile_values NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE analytics.profile_values DISABLE ROW LEVEL SECURITY;
            END IF;
            DROP FUNCTION IF EXISTS analytics.it_poison();
            DROP FUNCTION IF EXISTS analytics.it_poison_select(uuid, double precision);
            -- Schema analytics (migrazione InitialAnalyticsSchema): esiste solo se un servizio analytics ha migrato questo database.
            IF to_regclass('analytics.activities') IS NOT NULL THEN
                TRUNCATE analytics.activity_metrics, analytics.best_efforts, analytics.activity_tombstones, analytics.inbox,
                    analytics.profile_values, analytics.zone_overrides, analytics.load_settings, analytics.threshold_proposals,
                    analytics.recompute_jobs, analytics.activities;
            END IF;
            -- Schema training_plan (migrazione InitialTrainingPlanSchema): esiste solo se un servizio training-plan ha migrato questo database.
            IF to_regclass('training_plan.matches') IS NOT NULL THEN
                TRUNCATE training_plan.matches, training_plan.activity_facts, training_plan.calendar_entries, training_plan.plans,
                    training_plan.workout_templates, training_plan.inbox;
            END IF;
        END
        $$;
        """);

    public async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    public async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return (T)Convert.ChangeType((await command.ExecuteScalarAsync())!, typeof(T));
    }

    public async Task<IReadOnlyList<ActivityRow>> ActivitiesOfAsync(Guid userId)
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT id, user_id, source, external_id, sport, start_time, elapsed_seconds, moving_seconds, distance_meters,
                   elevation_gain_meters, avg_heart_rate, max_heart_rate, avg_power_watts, avg_cadence
            FROM activities.activities WHERE user_id = @u ORDER BY start_time DESC, id
            """,
            connection);
        command.Parameters.AddWithValue("u", userId);
        var rows = new List<ActivityRow>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new ActivityRow(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetFieldValue<DateTime>(5), reader.GetDouble(6), reader.GetDouble(7), reader.GetDouble(8),
                Nullable(reader, 9), Nullable(reader, 10), Nullable(reader, 11), Nullable(reader, 12), Nullable(reader, 13)));
        }

        return rows;
    }

    public Task<long> ActivityCountAsync() => ScalarAsync<long>("SELECT count(*) FROM activities.activities");

    public Task<long> StreamPointCountAsync(Guid activityId) =>
        ScalarAsync<long>("SELECT count(*) FROM activities.activity_stream WHERE activity_id = @a", ("a", activityId));

    public Task<long> InboxCountAsync() => ScalarAsync<long>("SELECT count(*) FROM activities.inbox");

    public Task<long> UploadCountAsync(Guid userId) =>
        ScalarAsync<long>("SELECT count(*) FROM ingestion.uploads WHERE user_id = @u", ("u", userId));

    public Task<long> UploadCountAsync() => ScalarAsync<long>("SELECT count(*) FROM ingestion.uploads");

    public async Task<IReadOnlyList<OutboxRow>> OutboxAsync()
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT id, subject, type, published_at, attempts FROM ingestion.outbox ORDER BY created_at, id", connection);
        var rows = new List<OutboxRow>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new OutboxRow(
                reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTime>(3), reader.GetInt32(4)));
        }

        return rows;
    }

    public async Task<IReadOnlyList<StreamRow>> StreamAsync(Guid activityId, IEnumerable<DateTime> times)
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT time, latitude, longitude, altitude_meters, heart_rate, power_watts, cadence, speed_mps
            FROM activities.activity_stream WHERE activity_id = @a AND time = ANY(@t) ORDER BY time
            """,
            connection);
        command.Parameters.AddWithValue("a", activityId);
        command.Parameters.AddWithValue("t", times.Select(t => DateTime.SpecifyKind(t, DateTimeKind.Utc)).ToArray());
        var rows = new List<StreamRow>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new StreamRow(
                reader.GetFieldValue<DateTime>(0), Nullable(reader, 1), Nullable(reader, 2), Nullable(reader, 3),
                Nullable(reader, 4), Nullable(reader, 5), Nullable(reader, 6), Nullable(reader, 7)));
        }

        return rows;
    }

    // ---- Sincronizzazione Strava (strava-sync): coda, webhook e stato di ingestion; lapidi e revoche di activities ----------------

    /// <summary>Lavori della coda di ingestion, con i filtri indicati (tipo, stato, chiave di deduplica).</summary>
    public Task<long> SyncJobCountAsync(string? kind = null, string? state = null, string? dedupKey = null) =>
        ScalarAsync<long>(
            "SELECT count(*) FROM ingestion.sync_jobs WHERE (@k::text IS NULL OR kind = @k) AND (@s::text IS NULL OR state = @s) AND (@d::text IS NULL OR dedup_key = @d)",
            ("k", (object?)kind ?? DBNull.Value), ("s", (object?)state ?? DBNull.Value), ("d", (object?)dedupKey ?? DBNull.Value));

    /// <summary>Eventi del webhook salvati (<c>webhook_events</c>), con i filtri indicati.</summary>
    public Task<long> WebhookEventCountAsync(long? objectId = null, string? aspect = null) =>
        ScalarAsync<long>(
            "SELECT count(*) FROM ingestion.webhook_events WHERE (@o::bigint IS NULL OR object_id = @o) AND (@a::text IS NULL OR aspect_type = @a)",
            ("o", (object?)objectId ?? DBNull.Value), ("a", (object?)aspect ?? DBNull.Value));

    public Task<long> UnprocessedWebhookEventCountAsync() =>
        ScalarAsync<long>("SELECT count(*) FROM ingestion.webhook_events WHERE processed_at IS NULL");

    /// <summary>Quante attivita' Strava ingestion ricorda come pubblicate per l'utente (<c>strava_activity_state</c>).</summary>
    public Task<long> StravaActivityStateCountAsync(Guid userId) =>
        ScalarAsync<long>("SELECT count(*) FROM ingestion.strava_activity_state WHERE user_id = @u", ("u", userId));

    /// <summary>Messaggi dell'outbox di ingestion con quel tipo (<c>ActivityImported</c>, <c>ActivityDeleted</c>, <c>ActivitySourceRevoked</c>).</summary>
    public Task<long> OutboxTypeCountAsync(string type) =>
        ScalarAsync<long>("SELECT count(*) FROM ingestion.outbox WHERE type = @t", ("t", type));

    /// <summary>Fino a quando il limitatore tiene ferme le richieste a Strava (<c>strava_rate_usage.paused_until</c>), o <c>null</c>.</summary>
    public async Task<DateTimeOffset?> RatePausedUntilAsync()
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand("SELECT paused_until FROM ingestion.strava_rate_usage LIMIT 1", connection);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : new DateTimeOffset(DateTime.SpecifyKind((DateTime)value, DateTimeKind.Utc));
    }

    /// <summary>
    /// Simula il reset della finestra di Strava (il tempo vero sarebbe fino a un quarto d'ora): toglie la pausa, azzera i contatori e rende
    /// subito eseguibili i lavori in coda.
    /// </summary>
    public Task ResetRateWindowAsync() =>
        ExecuteAsync(
            """
            UPDATE ingestion.strava_rate_usage SET paused_until = NULL, usage_15min = 0, usage_day = 0;
            UPDATE ingestion.sync_jobs SET next_attempt_at = now() WHERE state = 'queued';
            """);

    /// <summary>Segmenti conservati per l'attivita' (<c>activity_segment_efforts</c>).</summary>
    public Task<long> SegmentCountAsync(Guid activityId) =>
        ScalarAsync<long>("SELECT count(*) FROM activities.activity_segment_efforts WHERE activity_id = @a", ("a", activityId));

    public Task<long> LapCountAsync(Guid activityId) =>
        ScalarAsync<long>("SELECT count(*) FROM activities.activity_laps WHERE activity_id = @a", ("a", activityId));

    /// <summary>Punti di stream rimasti nell'ipertabella (nessuna chiave esterna: la cancellazione li purga a parte) per tutte le attivita'.</summary>
    public Task<long> StreamPointTotalAsync() => ScalarAsync<long>("SELECT count(*) FROM activities.activity_stream");

    public Task<long> SegmentTotalAsync() => ScalarAsync<long>("SELECT count(*) FROM activities.activity_segment_efforts");

    /// <summary>L'istante <c>deleted_at</c> della lapide (<c>activity_tombstones</c>), o <c>null</c> se non c'e'.</summary>
    public async Task<DateTimeOffset?> TombstoneAsync(Guid userId, string source, string externalId)
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT deleted_at FROM activities.activity_tombstones WHERE user_id = @u AND source = @s AND external_id = @e", connection);
        command.Parameters.AddWithValue("u", userId);
        command.Parameters.AddWithValue("s", source);
        command.Parameters.AddWithValue("e", externalId);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : new DateTimeOffset(DateTime.SpecifyKind((DateTime)value, DateTimeKind.Utc));
    }

    /// <summary>L'istante <c>revoked_at</c> del marcatore di revoca della fonte (<c>activity_source_revocations</c>), o <c>null</c>.</summary>
    public async Task<DateTimeOffset?> SourceRevocationAsync(Guid userId, string source)
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT revoked_at FROM activities.activity_source_revocations WHERE user_id = @u AND source = @s", connection);
        command.Parameters.AddWithValue("u", userId);
        command.Parameters.AddWithValue("s", source);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : new DateTimeOffset(DateTime.SpecifyKind((DateTime)value, DateTimeKind.Utc));
    }

    /// <summary>Stato salvato del collegamento Strava dell'utente (<c>active</c>, <c>reauth_required</c>), o <c>null</c> se non c'e'.</summary>
    public async Task<string?> StravaConnectionStatusOfAsync(Guid userId)
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand("SELECT status FROM identity.strava_connections WHERE user_id = @u", connection);
        command.Parameters.AddWithValue("u", userId);
        return await command.ExecuteScalarAsync() as string;
    }

    /// <summary>Simula il passare del tempo: l'access token Strava dell'utente risulta scaduto da un minuto (il rinnovo e' dovuto).</summary>
    public Task ExpireStravaAccessTokenAsync(Guid userId) =>
        ExecuteAsync("UPDATE identity.strava_connections SET expires_at = now() - interval '1 minute' WHERE user_id = @u", ("u", userId));

    // ---- identity (sola lettura e un'unica scrittura per simulare il passare del tempo) --------------------------------------

    /// <summary>Riga di <c>identity.users</c> con l'hash della password (letta come superutente).</summary>
    public async Task<IdentityUserRow?> IdentityUserByEmailAsync(string email)
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT id, email, display_name, password_hash, lockout_end, access_failed_count FROM identity.users WHERE normalized_email = @e",
            connection);
        command.Parameters.AddWithValue("e", email.ToUpperInvariant());
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? ReadUser(reader)
            : null;
    }

    /// <summary>Riga di <c>identity.users</c> per identificativo (anche un utente nato da Strava, senza email ne' password).</summary>
    public async Task<IdentityUserRow?> IdentityUserAsync(Guid id)
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT id, email, display_name, password_hash, lockout_end, access_failed_count FROM identity.users WHERE id = @id", connection);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ReadUser(reader) : null;
    }

    private static IdentityUserRow ReadUser(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4), reader.GetInt32(5));

    /// <summary>Il collegamento Strava dell'utente (<c>strava_connections</c>), o <c>null</c>.</summary>
    public Task<StravaConnectionRow?> StravaConnectionOfAsync(Guid userId) => StravaConnectionAsync("user_id = @k", userId);

    /// <summary>Il collegamento Strava dell'atleta (<c>strava_connections</c>), o <c>null</c>.</summary>
    public Task<StravaConnectionRow?> StravaConnectionOfAthleteAsync(long athleteId) => StravaConnectionAsync("athlete_id = @k", athleteId);

    private async Task<StravaConnectionRow?> StravaConnectionAsync(string where, object key)
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT user_id, athlete_id, access_token_enc, refresh_token_enc, key_id, expires_at, scope FROM identity.strava_connections WHERE {where}",
            connection);
        command.Parameters.AddWithValue("k", key);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new StravaConnectionRow(
                reader.GetGuid(0), reader.GetInt64(1), (byte[])reader[2], (byte[])reader[3], reader.GetString(4),
                reader.GetFieldValue<DateTimeOffset>(5), reader.GetString(6))
            : null;
    }

    /// <summary>Utenti legati a quell'atleta in <c>user_logins</c> (provider Strava): 0 o 1.</summary>
    public Task<long> StravaLoginCountAsync(long athleteId) =>
        ScalarAsync<long>(
            "SELECT count(*) FROM identity.user_logins WHERE login_provider = 'Strava' AND provider_key = @k",
            ("k", athleteId.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>Utenti con quel nome visualizzato (per verificare che un accesso rifiutato non ne abbia creati).</summary>
    public Task<long> UserCountByDisplayNameAsync(string displayName) =>
        ScalarAsync<long>("SELECT count(*) FROM identity.users WHERE display_name = @n", ("n", displayName));

    /// <summary>Messaggi dell'outbox di identity relativi all'utente (il suo id e' nel payload, la busta dell'evento), in ordine di creazione.</summary>
    public async Task<IReadOnlyList<IdentityOutboxRow>> IdentityOutboxAsync(Guid userId)
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT id, subject, type, published_at, attempts, convert_from(payload, 'UTF8')
            FROM identity.outbox
            WHERE (convert_from(payload, 'UTF8')::jsonb ->> 'userId')::uuid = @u
            ORDER BY created_at, id
            """,
            connection);
        command.Parameters.AddWithValue("u", userId);
        var rows = new List<IdentityOutboxRow>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new IdentityOutboxRow(
                reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTime>(3), reader.GetInt32(4), reader.GetString(5)));
        }

        return rows;
    }

    /// <summary>
    /// Vero se QUALUNQUE riga di QUALUNQUE tabella di <c>identity</c> contiene <paramref name="needle"/>, come testo o come byte
    /// (cioe' in chiaro anche in una colonna <c>bytea</c>, dove il database la mostra in esadecimale). Serve a provare che i token
    /// di Strava non stanno in chiaro da nessuna parte (REQ-012); il test la prova anche su un valore che c'e' di sicuro.
    /// </summary>
    public async Task<bool> IdentityContainsTextAsync(string needle)
    {
        var tables = new List<string>();
        await using (var connection = await OpenAsync())
        {
            await using var list = new NpgsqlCommand(
                "SELECT table_name FROM information_schema.tables WHERE table_schema = 'identity' AND table_type = 'BASE TABLE'", connection);
            await using var reader = await list.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }

        Assert.NotEmpty(tables);
        foreach (var table in tables)
        {
            var found = await ScalarAsync<long>(
                $"SELECT count(*) FROM identity.\"{table}\" t WHERE t::text LIKE '%' || @n || '%' OR t::text LIKE '%' || encode(convert_to(@n, 'UTF8'), 'hex') || '%'",
                ("n", needle));
            if (found > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Stati dei token di tipo <paramref name="type"/> (<c>refresh_token</c>, <c>access_token</c>...) emessi per l'utente.</summary>
    public async Task<IReadOnlyList<string>> OidcTokenStatusesAsync(Guid userId, string type) =>
        await StringsAsync("SELECT status FROM identity.oidc_tokens WHERE subject = @s AND type LIKE @t ORDER BY creation_date", userId, type);

    /// <summary>Stati delle autorizzazioni OAuth dell'utente.</summary>
    public async Task<IReadOnlyList<string>> OidcAuthorizationStatusesAsync(Guid userId) =>
        await StringsAsync("SELECT status FROM identity.oidc_authorizations WHERE subject = @s ORDER BY creation_date", userId, null);

    /// <summary>Simula il passare del blocco dell'account: porta <c>lockout_end</c> nel passato (il tempo vero sarebbe di minuti).</summary>
    public Task ExpireLockoutAsync(Guid userId) =>
        ExecuteAsync("UPDATE identity.users SET lockout_end = now() - interval '1 minute' WHERE id = @id", ("id", userId));

    /// <summary>Revoca autorizzazioni e token OAuth dell'utente (l'effetto della revoca per riuso o del cambio password).</summary>
    public Task RevokeAllOidcAsync(Guid userId) =>
        ExecuteAsync(
            "UPDATE identity.oidc_tokens SET status = 'revoked' WHERE subject = @s; UPDATE identity.oidc_authorizations SET status = 'revoked' WHERE subject = @s",
            ("s", userId.ToString("D")));

    private async Task<IReadOnlyList<string>> StringsAsync(string sql, Guid userId, string? type)
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("s", userId.ToString("D"));
        if (type is not null)
        {
            command.Parameters.AddWithValue("t", "%" + type);
        }

        var values = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }

    // ---- analytics e gli eventi di activities (analytics T16) ---------------------------------------------------------------------

    /// <summary>Righe di una tabella di <c>analytics</c> dell'utente (<c>activities</c>, <c>activity_metrics</c>, <c>best_efforts</c>, <c>activity_tombstones</c>, <c>profile_values</c>, <c>recompute_jobs</c>...).</summary>
    public Task<long> AnalyticsCountAsync(string table, Guid userId) =>
        ScalarAsync<long>($"SELECT count(*) FROM analytics.{table} WHERE user_id = @u", ("u", userId));

    /// <summary>Messaggi dell'outbox di activities con quel tipo (<c>ActivityStored</c>, <c>ActivityUpdated</c>, <c>ActivityRemoved</c>).</summary>
    public Task<long> ActivitiesOutboxTypeCountAsync(string type) =>
        ScalarAsync<long>("SELECT count(*) FROM activities.outbox WHERE type = @t", ("t", type));

    /// <summary>Messaggi dell'outbox di activities che il relay non ha ancora pubblicato su NATS.</summary>
    public Task<long> ActivitiesOutboxUnpublishedAsync() =>
        ScalarAsync<long>("SELECT count(*) FROM activities.outbox WHERE published_at IS NULL");

    /// <summary>Stato salvato della ripubblicazione dello storico (<c>republish_state</c>): giro e stato, o <c>null</c> se non e' mai partita.</summary>
    public async Task<(int Round, string Status)?> RepublishStateAsync()
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand("SELECT round, status FROM activities.republish_state", connection);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? (reader.GetInt32(0), reader.GetString(1)) : null;
    }

    /// <summary>
    /// Induce un errore del DATABASE che riporta i dati nel messaggio, come fa PostgreSQL per una chiave duplicata («Key (..)=(..) already exists»):
    /// un trigger sull'inserimento di <c>analytics.profile_values</c> e una regola di sicurezza sulla lettura sollevano un errore con utente,
    /// tipo e valore. Serve a provare che il testo di un errore del database non arriva ai log. <see cref="RemoveProfilePoisonAsync"/> lo toglie
    /// (anche <see cref="ResetAsync"/>).
    /// </summary>
    public Task InstallProfilePoisonAsync(bool onInsert, bool onSelect) =>
        ExecuteAsync(
            (onInsert
                ? """
                  CREATE OR REPLACE FUNCTION analytics.it_poison() RETURNS trigger LANGUAGE plpgsql AS $f$
                  BEGIN
                      RAISE EXCEPTION 'it_poison user=% kind=% value=% from=%', NEW.user_id, NEW.kind, NEW.value_number, NEW.valid_from USING ERRCODE = '23505';
                  END
                  $f$;
                  CREATE TRIGGER it_poison BEFORE INSERT ON analytics.profile_values FOR EACH ROW EXECUTE FUNCTION analytics.it_poison();
                  """
                : string.Empty)
            + (onSelect
                ? """
                  CREATE OR REPLACE FUNCTION analytics.it_poison_select(u uuid, v double precision) RETURNS boolean LANGUAGE plpgsql AS $f$
                  BEGIN
                      RAISE EXCEPTION 'it_poison user=% value=%', u, v USING ERRCODE = '23505';
                  END
                  $f$;
                  ALTER TABLE analytics.profile_values ENABLE ROW LEVEL SECURITY;
                  ALTER TABLE analytics.profile_values FORCE ROW LEVEL SECURITY;
                  CREATE POLICY it_poison ON analytics.profile_values FOR SELECT USING (analytics.it_poison_select(user_id, value_number));
                  """
                : string.Empty));

    /// <summary>Toglie ogni effetto di <see cref="InstallProfilePoisonAsync"/>.</summary>
    public Task RemoveProfilePoisonAsync() =>
        ExecuteAsync(
            """
            DROP TRIGGER IF EXISTS it_poison ON analytics.profile_values;
            DROP POLICY IF EXISTS it_poison ON analytics.profile_values;
            ALTER TABLE analytics.profile_values NO FORCE ROW LEVEL SECURITY;
            ALTER TABLE analytics.profile_values DISABLE ROW LEVEL SECURITY;
            DROP FUNCTION IF EXISTS analytics.it_poison();
            DROP FUNCTION IF EXISTS analytics.it_poison_select(uuid, double precision);
            """);

    public async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(Fixture.AdminConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static double? Nullable(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);
}
