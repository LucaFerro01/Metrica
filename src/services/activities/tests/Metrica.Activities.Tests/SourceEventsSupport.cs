using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Metrica.Contracts;
using Metrica.Messaging;
using Metrica.TestInfrastructure;

namespace Metrica.Activities.Tests;

/// <summary>Costruisce il pubblicatore di eventi sul contesto del test con l'outbox vera di <c>Metrica.Messaging</c> e l'orologio dato.</summary>
internal static class TestPublisher
{
    public static ActivityEventPublisher Create(ActivitiesDbContext context, TimeProvider clock)
    {
        var services = new ServiceCollection();
        services.AddSingleton(context);
        services.AddOutbox<ActivitiesDbContext>();
        var outbox = services.BuildServiceProvider().CreateScope().ServiceProvider.GetRequiredService<IOutbox>();
        return new ActivityEventPublisher(context, outbox, clock, new ActivityStreamReader(context));
    }
}

/// <summary>Riga di <c>activities.outbox</c> con il payload della busta.</summary>
internal sealed record OutboxEvent(Guid Id, string Subject, string Type, byte[] Payload)
{
    public DateTimeOffset OccurredAt =>
        JsonDocument.Parse(Payload).RootElement.GetProperty("occurredAt").GetDateTimeOffset();

    public EventEnvelope<ActivitySnapshot> Snapshot() =>
        JsonSerializer.Deserialize<EventEnvelope<ActivitySnapshot>>(Payload, ContractJson.Options)!;

    public EventEnvelope<ActivityRemoved> Removed() =>
        JsonSerializer.Deserialize<EventEnvelope<ActivityRemoved>>(Payload, ContractJson.Options)!;
}

/// <summary>Letture di verifica (come superutente) di <c>outbox</c> ed <c>event_clock</c>.</summary>
internal static class EventsData
{
    /// <summary>Eventi pubblicati per l'utente, in ordine di <c>OccurredAt</c> (poi id).</summary>
    public static async Task<List<OutboxEvent>> OutboxAsync(TimescaleFixture db, Guid userId)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT id, subject, type, payload FROM activities.outbox WHERE convert_from(payload, 'UTF8')::jsonb ->> 'userId' = @u",
            connection);
        command.Parameters.AddWithValue("u", userId.ToString());
        var rows = new List<OutboxEvent>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new OutboxEvent(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), (byte[])reader[3]));
        }

        return [.. rows.OrderBy(r => r.OccurredAt).ThenBy(r => r.Id)];
    }

    public static async Task<DateTimeOffset?> ClockAsync(TimescaleFixture db, Guid userId, string source)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT last_occurred_at FROM activities.event_clock WHERE user_id = @u AND source = @s", connection);
        command.Parameters.AddWithValue("u", userId);
        command.Parameters.AddWithValue("s", source);
        return await command.ExecuteScalarAsync() is DateTime value ? new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)) : null;
    }
}

/// <summary>Riga di <c>activities.activity_segment_efforts</c>.</summary>
internal sealed record SegmentRow(
    Guid ActivityId, string ExternalSegmentId, string Name, double DistanceMeters, double ElapsedSeconds,
    double StartOffsetSeconds, double EndOffsetSeconds, short? PrRank, short? KomRank);

/// <summary>Letture di verifica (come superutente) delle tabelle introdotte da T05.</summary>
internal static class SourceEventsData
{
    public static async Task<DateTime?> SourceUpdatedAtAsync(TimescaleFixture db, Guid activityId) =>
        await ScalarAsync<DateTime?>(db, "SELECT source_updated_at FROM activities.activities WHERE id = @a", ("a", activityId));

    public static async Task<List<SegmentRow>> SegmentsAsync(TimescaleFixture db, Guid activityId)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT activity_id, external_segment_id, name, distance_meters, elapsed_seconds, start_offset_seconds,
                   end_offset_seconds, pr_rank, kom_rank
            FROM activities.activity_segment_efforts WHERE activity_id = @a ORDER BY start_offset_seconds, external_segment_id
            """,
            connection);
        command.Parameters.AddWithValue("a", activityId);
        var rows = new List<SegmentRow>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new SegmentRow(
                reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetDouble(3), reader.GetDouble(4),
                reader.GetDouble(5), reader.GetDouble(6),
                reader.IsDBNull(7) ? null : reader.GetInt16(7), reader.IsDBNull(8) ? null : reader.GetInt16(8)));
        }

        return rows;
    }

    public static Task<DateTime?> TombstoneAsync(TimescaleFixture db, Guid userId, string source, string externalId) =>
        ScalarAsync<DateTime?>(
            db,
            "SELECT deleted_at FROM activities.activity_tombstones WHERE user_id = @u AND source = @s AND external_id = @e",
            ("u", userId), ("s", source), ("e", externalId));

    public static Task<long> TombstoneCountAsync(TimescaleFixture db, Guid userId) =>
        ScalarAsync<long>(db, "SELECT count(*) FROM activities.activity_tombstones WHERE user_id = @u", ("u", userId));

    public static Task<DateTime?> RevocationAsync(TimescaleFixture db, Guid userId, string source) =>
        ScalarAsync<DateTime?>(
            db,
            "SELECT revoked_at FROM activities.activity_source_revocations WHERE user_id = @u AND source = @s",
            ("u", userId), ("s", source));

    public static Task<long> SegmentCountForUserAsync(TimescaleFixture db, Guid userId) =>
        ScalarAsync<long>(
            db,
            "SELECT count(*) FROM activities.activity_segment_efforts g JOIN activities.activities a ON a.id = g.activity_id WHERE a.user_id = @u",
            ("u", userId));

    public static Task<long> LapCountForUserAsync(TimescaleFixture db, Guid userId) =>
        ScalarAsync<long>(
            db,
            "SELECT count(*) FROM activities.activity_laps l JOIN activities.activities a ON a.id = l.activity_id WHERE a.user_id = @u",
            ("u", userId));

    public static Task<long> PointCountForUserAsync(TimescaleFixture db, Guid userId) =>
        ScalarAsync<long>(
            db,
            "SELECT count(*) FROM activities.activity_stream s JOIN activities.activities a ON a.id = s.activity_id WHERE a.user_id = @u",
            ("u", userId));

    public static Task ExecuteAsync(TimescaleFixture db, string sql, params (string Name, object Value)[] parameters) =>
        ScalarAsync<object?>(db, sql, parameters);

    private static async Task<T> ScalarAsync<T>(TimescaleFixture db, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? default! : (T)result;
    }
}

/// <summary>
/// Gestori chiamati direttamente (database reale, nessun NATS), ciascuno in una propria transazione confermata, come fa il
/// consumatore: serve a provare l'ordine, l'idempotenza e la commutativita' degli eventi senza il trasporto.
/// </summary>
internal sealed class SourceEventsRig(ActivitiesDbContext context, DatabaseProbe probe, ManualTimeProvider clock) : IAsyncDisposable
{
    public ActivitiesDbContext Db { get; } = context;

    public DatabaseProbe Probe { get; } = probe;

    /// <summary>Orologio di <c>activities</c> iniettato nel pubblicatore: il test lo sposta (anche all'indietro).</summary>
    public ManualTimeProvider Clock { get; } = clock;

    public ActivityEventPublisher Publisher { get; } = TestPublisher.Create(context, clock);

    public ActivityImportedHandler Imported { get; } = new(context, new StreamWriter(context), TestPublisher.Create(context, clock));

    public ActivityDeletedHandler Deleted { get; } = new(context, TestPublisher.Create(context, clock));

    public ActivitySourceRevokedHandler Revoked { get; } = new(context, TestPublisher.Create(context, clock));

    public static async Task<SourceEventsRig> CreateAsync(TimescaleFixture db, ManualTimeProvider? clock = null)
    {
        await MigratedDatabase.EnsureAsync(db);
        var probe = new DatabaseProbe();
        var options = new DbContextOptionsBuilder<ActivitiesDbContext>();
        ActivitiesDbContext.Configure(options, db.ConnectionStringFor("activities"));
        options.AddInterceptors(new ProbeCommandInterceptor(probe), new ProbeTransactionInterceptor(probe));
        return new SourceEventsRig(new ActivitiesDbContext(options.Options), probe, clock ?? new ManualTimeProvider(DateTimeOffset.UtcNow));
    }

    /// <summary>Esegue il gestore in una transazione e la conferma (un messaggio = una transazione).</summary>
    public async Task ImportAsync(EventEnvelope<ActivityImported> envelope) =>
        await InTransactionAsync(() => Imported.HandleAsync(envelope, CancellationToken.None));

    public async Task DeleteAsync(EventEnvelope<ActivityDeleted> envelope) =>
        await InTransactionAsync(() => Deleted.HandleAsync(envelope, CancellationToken.None));

    public async Task RevokeAsync(EventEnvelope<ActivitySourceRevoked> envelope) =>
        await InTransactionAsync(() => Revoked.HandleAsync(envelope, CancellationToken.None));

    private async Task InTransactionAsync(Func<Task> handle)
    {
        await using var transaction = await Db.Database.BeginTransactionAsync();
        await handle();
        await transaction.CommitAsync();
        Db.ChangeTracker.Clear();
    }

    public ValueTask DisposeAsync() => Db.DisposeAsync();
}

/// <summary>Costruttori di eventi di prova per l'aggiornamento, la cancellazione e la purga.</summary>
internal static class SourceEvents
{
    public static readonly DateTimeOffset T0 = new(2026, 6, 1, 8, 0, 0, TimeSpan.Zero);

    public static List<SegmentEffortData> Segments(int count, string prefix = "seg") =>
        [.. Enumerable.Range(0, count).Select(i => new SegmentEffortData(
            $"{prefix}-{i}", $"Salita {prefix} {i}", 500.5 + i, 100.25 + i, 60.5 + i * 100, 160.75 + i * 100,
            i == 0 ? 1 : null, i == 1 ? 3 : null))];

    /// <summary>Evento di Strava: stessa chiave a ogni chiamata con lo stesso <paramref name="externalId"/>.</summary>
    public static EventEnvelope<ActivityImported> Imported(
        Guid userId,
        string externalId,
        DateTimeOffset? sourceUpdatedAt,
        string source = "strava",
        Sport sport = Sport.Run,
        int points = 20,
        int laps = 2,
        IReadOnlyList<SegmentEffortData>? segments = null) =>
        ImportedEvents.Envelope(
            ImportedEvents.Data(source, externalId, sport, points, laps) with
            {
                SourceUpdatedAt = sourceUpdatedAt,
                Segments = segments,
            },
            userId);

    public static EventEnvelope<ActivityDeleted> Deleted(Guid userId, string externalId, DateTimeOffset occurredAt, string source = "strava") =>
        new(
            Id: Guid.NewGuid(),
            Type: EventNames.ActivityDeleted,
            Version: 1,
            OccurredAt: occurredAt,
            UserId: userId,
            CorrelationId: Guid.NewGuid(),
            Data: new ActivityDeleted(source, externalId));

    public static EventEnvelope<ActivitySourceRevoked> Revoked(Guid userId, DateTimeOffset occurredAt, string source = "strava") =>
        new(
            Id: Guid.NewGuid(),
            Type: EventNames.ActivitySourceRevoked,
            Version: 1,
            OccurredAt: occurredAt,
            UserId: userId,
            CorrelationId: Guid.NewGuid(),
            Data: new ActivitySourceRevoked(source));
}
