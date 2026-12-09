using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using Metrica.Contracts;
using Metrica.Messaging;
using Metrica.TestInfrastructure;

namespace Metrica.Analytics.Tests;

/// <summary>Migrazioni applicate una sola volta al database condiviso (come fa l'avvio in Development), poi contesti come <c>analytics_svc</c>.</summary>
internal static class MigratedDatabase
{
    private static readonly ConcurrentDictionary<string, Lazy<Task>> Applied = new();

    public static Task EnsureAsync(TimescaleFixture db) =>
        Applied.GetOrAdd(db.AdminConnectionString, _ => new Lazy<Task>(async () =>
        {
            await using var context = NewContext(db);
            await context.Database.MigrateAsync();
        })).Value;

    /// <summary>Contesto dedicato al test come <c>analytics_svc</c>; la connessione si apre solo se serve.</summary>
    public static AnalyticsDbContext NewContext(TimescaleFixture db, ILoggerFactory? loggerFactory = null)
    {
        var options = new DbContextOptionsBuilder<AnalyticsDbContext>();
        AnalyticsDbContext.Configure(options, db.ConnectionStringFor("analytics"));
        if (loggerFactory is not null)
        {
            options.UseLoggerFactory(loggerFactory);
        }

        return new AnalyticsDbContext(options.Options);
    }
}

/// <summary>Costruzione degli eventi di <c>activities</c> usati dai test, con istanti scelti dal test.</summary>
internal static class SnapshotEvents
{
    /// <summary>Marcatore nei campi sensibili: il messaggio di un rifiuto non deve mai riportarlo.</summary>
    public const string Marker = "zqxprivacymarker";

    /// <summary>Un istante di partenza comodo; i test aggiungono secondi o microsecondi.</summary>
    public static readonly DateTimeOffset T0 = new(2026, 3, 1, 10, 0, 0, TimeSpan.Zero);

    public static StreamColumns Stream(int points, bool allColumns = true, int seed = 0)
    {
        double[] time = [.. Enumerable.Range(0, points).Select(i => (double)i)];
        IReadOnlyList<double?> Column(Func<int, double> value, int nullEvery) =>
            [.. Enumerable.Range(0, points).Select(i => nullEvery > 0 && i % nullEvery == 3 ? (double?)null : value(i) + seed)];
        return new StreamColumns(
            time,
            allColumns ? Column(i => 47.3769123 + i * 1e-5, 11) : null,
            allColumns ? Column(i => 8.5417456 + i * 1e-5, 11) : null,
            allColumns ? Column(i => 400 + (i % 40) * 0.1, 0) : null,
            Column(i => 100 + i % 60, 7),
            allColumns ? Column(i => 150 + i % 200, 5) : null,
            allColumns ? Column(i => 80 + i % 20, 0) : null,
            allColumns ? Column(i => 3 + (i % 10) * 0.001, 13) : null);
    }

    public static ActivitySnapshot Snapshot(
        string source, string externalId, Guid? activityId = null, int points = 12, double distance = 10234.75, int laps = 2,
        bool allColumns = true, Sport sport = Sport.Ride, DateTimeOffset? sourceUpdatedAt = null) =>
        new(
            activityId ?? Guid.NewGuid(),
            source,
            externalId,
            sport,
            T0.AddMinutes(-30),
            3725.5,
            3600.25,
            distance,
            123.4,
            new ActivitySummary(148.5, 181, 230.5, 87),
            [.. Enumerable.Range(0, laps).Select(i => new LapData(T0.AddMinutes(-30 + i), 600 + i, 2000 + i))],
            Stream(points, allColumns, seed: 0),
            sourceUpdatedAt);

    public static EventEnvelope<ActivitySnapshot> Stored(Guid userId, ActivitySnapshot data, DateTimeOffset at) =>
        new(Guid.NewGuid(), EventNames.ActivityStored, 1, at, userId, Guid.NewGuid(), data);

    public static EventEnvelope<ActivitySnapshot> Updated(Guid userId, ActivitySnapshot data, DateTimeOffset at) =>
        new(Guid.NewGuid(), EventNames.ActivityUpdated, 1, at, userId, Guid.NewGuid(), data);

    public static EventEnvelope<ActivityRemoved> Removed(Guid userId, string source, string externalId, DateTimeOffset at, Guid? activityId = null) =>
        new(Guid.NewGuid(), EventNames.ActivityRemoved, 1, at, userId, Guid.NewGuid(), new ActivityRemoved(activityId ?? Guid.NewGuid(), source, externalId));

    public static byte[] Serialize<T>(EventEnvelope<T> envelope) => JsonSerializer.SerializeToUtf8Bytes(envelope, ContractJson.Options);
}

/// <summary>Un evento da applicare: il tipo decide il gestore.</summary>
internal abstract record AppliedEvent
{
    public abstract Task ApplyAsync(AnalyticsDbContext context, ActivityMetricsCalculator calculator);

    public sealed record Stored(EventEnvelope<ActivitySnapshot> Envelope) : AppliedEvent
    {
        public override Task ApplyAsync(AnalyticsDbContext context, ActivityMetricsCalculator calculator) =>
            new ActivityStoredHandler(context, calculator).HandleAsync(Envelope, CancellationToken.None);
    }

    public sealed record Updated(EventEnvelope<ActivitySnapshot> Envelope) : AppliedEvent
    {
        public override Task ApplyAsync(AnalyticsDbContext context, ActivityMetricsCalculator calculator) =>
            new ActivityUpdatedHandler(context, calculator).HandleAsync(Envelope, CancellationToken.None);
    }

    public sealed record Removed(EventEnvelope<ActivityRemoved> Envelope) : AppliedEvent
    {
        public override Task ApplyAsync(AnalyticsDbContext context, ActivityMetricsCalculator calculator) =>
            new ActivityRemovedHandler(context, calculator).HandleAsync(Envelope, CancellationToken.None);
    }
}

/// <summary>Riga di <c>analytics.activities</c> letta come superutente (verifica indipendente dal codice sotto test).</summary>
internal sealed record ActivityRow(
    Guid Id, Guid UserId, string Source, string ExternalId, Guid ActivityId, string Sport, DateTime StartTime, double ElapsedSeconds,
    double MovingSeconds, double DistanceMeters, double? ElevationGainMeters, double? AvgHeartRate, double? MaxHeartRate,
    double? AvgPowerWatts, double? AvgCadence, string Laps, double[] TimeOffsetSeconds, double?[]? HeartRate, double?[]? PowerWatts,
    double?[]? SpeedMps, double?[]? Latitude, double?[]? Longitude, double?[]? AltitudeMeters, DateTime? SourceUpdatedAt, DateTime LastEventAt);

/// <summary>Stato osservabile di una chiave: serve a confrontare esiti ottenuti con ordini di arrivo diversi.</summary>
internal sealed record KeyState(bool Alive, Guid? ActivityId, double? Distance, DateTime? LastEventAt, DateTime? TombstoneAt);

/// <summary>Letture e scritture di verifica come superutente.</summary>
internal static class AnalyticsData
{
    public static async Task<ActivityRow?> ActivityAsync(TimescaleFixture db, Guid userId, string source, string externalId)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT id, user_id, source, external_id, activity_id, sport, start_time, elapsed_seconds, moving_seconds, distance_meters,
                   elevation_gain_meters, avg_heart_rate, max_heart_rate, avg_power_watts, avg_cadence, laps::text, time_offset_seconds,
                   heart_rate, power_watts, speed_mps, latitude, longitude, altitude_meters, source_updated_at, last_event_at
            FROM analytics.activities WHERE user_id = @u AND source = @s AND external_id = @e
            """,
            connection);
        command.Parameters.AddWithValue("u", userId);
        command.Parameters.AddWithValue("s", source);
        command.Parameters.AddWithValue("e", externalId);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        double? D(int i) => reader.IsDBNull(i) ? null : reader.GetDouble(i);
        double?[]? A(int i) => reader.IsDBNull(i) ? null : reader.GetFieldValue<double?[]>(i);
        return new ActivityRow(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetGuid(4), reader.GetString(5),
            reader.GetFieldValue<DateTime>(6), reader.GetDouble(7), reader.GetDouble(8), reader.GetDouble(9), D(10), D(11), D(12), D(13),
            D(14), reader.GetString(15), reader.GetFieldValue<double[]>(16), A(17), A(18), A(19), A(20), A(21), A(22),
            reader.IsDBNull(23) ? null : reader.GetFieldValue<DateTime>(23), reader.GetFieldValue<DateTime>(24));
    }

    public static async Task<DateTime?> TombstoneAsync(TimescaleFixture db, Guid userId, string source, string externalId) =>
        await ScalarAsync<DateTime?>(
            db,
            "SELECT deleted_at FROM analytics.activity_tombstones WHERE user_id = @u AND source = @s AND external_id = @e",
            ("u", userId), ("s", source), ("e", externalId));

    public static async Task<long> CountAsync(TimescaleFixture db, string table, Guid? userId = null) =>
        await ScalarAsync<long>(
            db,
            $"SELECT count(*) FROM analytics.{table} WHERE @u::uuid IS NULL OR user_id = @u",
            ("u", (object?)userId ?? DBNull.Value));

    public static async Task<bool> InboxContainsAsync(TimescaleFixture db, string consumer, Guid messageId) =>
        await ScalarAsync<long>(db, "SELECT count(*) FROM analytics.inbox WHERE consumer = @c AND message_id = @m", ("c", consumer), ("m", messageId)) == 1;

    public static async Task<KeyState> StateAsync(TimescaleFixture db, Guid userId, string source, string externalId)
    {
        var row = await ActivityAsync(db, userId, source, externalId);
        var tombstone = await TombstoneAsync(db, userId, source, externalId);
        return new KeyState(row is not null, row?.ActivityId, row?.DistanceMeters, row?.LastEventAt, tombstone);
    }

    public static async Task ExecuteAsync(TimescaleFixture db, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    public static async Task<T> ScalarAsync<T>(TimescaleFixture db, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var result = await command.ExecuteScalarAsync();
        if (result is null or DBNull)
        {
            return default!;
        }

        var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        return (T)(target == typeof(DateTime) ? DateTime.SpecifyKind((DateTime)result, DateTimeKind.Utc) : Convert.ChangeType(result, target));
    }
}

/// <summary>Calcolatore delle metriche per i test: versione dell'algoritmo e orologio scelti dal test (predefiniti: versione 1, 2026-03-15).</summary>
internal static class TestCalculator
{
    /// <summary>Un "oggi" fisso: le stime e le proposte usano gli ultimi 90 giorni da qui.</summary>
    public static readonly DateTimeOffset Now = new(2026, 3, 15, 12, 0, 0, TimeSpan.Zero);

    public static ActivityMetricsCalculator For(AnalyticsDbContext context, int version = 1, TimeProvider? clock = null) =>
        new(context, new FixedVersion(version), clock ?? new ManualTimeProvider(Now));

    private sealed class FixedVersion(int version) : IAlgorithmVersionProvider
    {
        public int Version => version;
    }
}

/// <summary>Applica gli eventi come fa il consumatore: un contesto e una transazione per evento, confermata se il gestore non fallisce.</summary>
internal static class Apply
{
    public static async Task InTransactionAsync(TimescaleFixture db, AppliedEvent applied, int version = 1, TimeProvider? clock = null)
    {
        await MigratedDatabase.EnsureAsync(db);
        await using var context = MigratedDatabase.NewContext(db);
        await using var transaction = await context.Database.BeginTransactionAsync();
        await applied.ApplyAsync(context, TestCalculator.For(context, version, clock));
        await transaction.CommitAsync();
    }

    public static async Task AllAsync(TimescaleFixture db, IEnumerable<AppliedEvent> events)
    {
        foreach (var applied in events)
        {
            await InTransactionAsync(db, applied);
        }
    }
}

/// <summary>Attese con polling e timeout (mai attese fisse lunghe).</summary>
internal static class Eventually
{
    public static Task AssertAsync(Func<bool> condition, TimeSpan timeout, string description) =>
        AssertAsync(() => Task.FromResult(condition()), timeout, description);

    public static async Task AssertAsync(Func<Task<bool>> condition, TimeSpan timeout, string description)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.True(await condition(), $"Condizione non raggiunta entro {timeout.TotalSeconds:0.#} s: {description}");
    }
}
