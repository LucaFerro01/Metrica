using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>Migrazioni applicate una sola volta al database condiviso (come fa l'avvio in Development), poi contesti come <c>training_plan_svc</c>.</summary>
internal static class MigratedDatabase
{
    private static readonly ConcurrentDictionary<string, Lazy<Task>> Applied = new();

    public static Task EnsureAsync(TimescaleFixture db) =>
        Applied.GetOrAdd(db.AdminConnectionString, _ => new Lazy<Task>(async () =>
        {
            await using var context = NewContext(db);
            await context.Database.MigrateAsync();
        })).Value;

    /// <summary>Contesto dedicato al test come <c>training_plan_svc</c>; la connessione si apre solo se serve.</summary>
    public static TrainingPlanDbContext NewContext(TimescaleFixture db)
    {
        var options = new DbContextOptionsBuilder<TrainingPlanDbContext>();
        TrainingPlanDbContext.Configure(options, db.ConnectionStringFor("training_plan"));
        return new TrainingPlanDbContext(options.Options);
    }

    /// <summary>Contesto per ispezionare solo il modello: la connessione non viene mai aperta.</summary>
    public static TrainingPlanDbContext NewModelOnlyContext()
    {
        var options = new DbContextOptionsBuilder<TrainingPlanDbContext>();
        TrainingPlanDbContext.Configure(options, "Host=localhost;Database=unused");
        return new TrainingPlanDbContext(options.Options);
    }
}

/// <summary>Accesso SQL diretto (come superutente) per preparare righe e provocare violazioni dei vincoli.</summary>
internal static class TrainingPlanSql
{
    public static async Task<int> ExecuteAsync(TimescaleFixture db, string sql, params (string Name, object Value)[] parameters)
    {
        await MigratedDatabase.EnsureAsync(db);
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return await command.ExecuteNonQueryAsync();
    }

    public static async Task<object?> ScalarAsync(TimescaleFixture db, string sql, params (string Name, object Value)[] parameters)
    {
        await MigratedDatabase.EnsureAsync(db);
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var value1 = await command.ExecuteScalarAsync();
        return value1 is DBNull ? null : value1;
    }

    public static Task InsertTemplateAsync(TimescaleFixture db, Guid id, Guid userId, string sport = "run") =>
        ExecuteAsync(
            db,
            """
            INSERT INTO training_plan.workout_templates (id, user_id, name, sport, document, schema_version, version, created_at, updated_at)
            VALUES (@id, @u, 'sintetico', @s, '{}'::jsonb, 1, 1, now(), now())
            """,
            ("id", id), ("u", userId), ("s", sport));

    public static Task InsertPlanAsync(TimescaleFixture db, Guid id, Guid userId, string sport = "run") =>
        ExecuteAsync(
            db,
            """
            INSERT INTO training_plan.plans (id, user_id, name, sport, document, schema_version, version, created_at, updated_at)
            VALUES (@id, @u, 'sintetico', @s, '{}'::jsonb, 1, 1, now(), now())
            """,
            ("id", id), ("u", userId), ("s", sport));

    public static Task InsertEntryAsync(TimescaleFixture db, Guid id, Guid userId, Guid? planId = null, string sport = "run") =>
        ExecuteAsync(
            db,
            """
            INSERT INTO training_plan.calendar_entries (id, user_id, day, sport, title, document, schema_version, plan_id, version, created_at, updated_at)
            VALUES (@id, @u, '2026-03-02', @s, 'sintetico', '{}'::jsonb, 1, @p, 1, now(), now())
            """,
            ("id", id), ("u", userId), ("s", sport), ("p", (object?)planId ?? DBNull.Value));

    public static Task InsertFactAsync(
        TimescaleFixture db, Guid id, Guid userId, string source = "src", string? externalId = null, string sport = "run") =>
        ExecuteAsync(
            db,
            """
            INSERT INTO training_plan.activity_facts (id, user_id, source, external_id, activity_id, sport, start_time, day, last_event_at)
            VALUES (@id, @u, @src, @ext, gen_random_uuid(), @s, now(), '2026-03-02', now())
            """,
            ("id", id), ("u", userId), ("src", source), ("ext", externalId ?? id.ToString("N")), ("s", sport));

    public static Task InsertMatchAsync(
        TimescaleFixture db, Guid userId, Guid entryId, Guid factId, string state = "automatic", string? reason = null) =>
        ExecuteAsync(
            db,
            """
            INSERT INTO training_plan.matches (id, user_id, calendar_entry_id, activity_fact_id, state, dissolved_reason, created_at, updated_at)
            VALUES (gen_random_uuid(), @u, @e, @f, @st, @r, now(), now())
            """,
            ("u", userId), ("e", entryId), ("f", factId), ("st", state), ("r", (object?)reason ?? DBNull.Value));

    /// <summary>Un'istanza valida per ogni tabella con proprietario, con documenti sintetici.</summary>
    public static WorkoutTemplate Template(Guid userId, string name = "sintetico") => new()
    {
        Id = Guid.NewGuid(), UserId = userId, Name = name, Sport = "run", Document = "{}", SchemaVersion = 1,
        CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
    };

    public static Plan NewPlan(Guid userId, string name = "sintetico") => new()
    {
        Id = Guid.NewGuid(), UserId = userId, Name = name, Sport = "ride", Document = "{}", SchemaVersion = 1,
        CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
    };

    public static CalendarEntry Entry(Guid userId, string title = "sintetico") => new()
    {
        Id = Guid.NewGuid(), UserId = userId, Day = new DateOnly(2026, 3, 2), Sport = "swim", Title = title, Document = "{}", SchemaVersion = 1,
        CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
    };

    public static ActivityFact Fact(Guid userId) => new()
    {
        Id = Guid.NewGuid(), UserId = userId, Source = "src", ExternalId = Guid.NewGuid().ToString("N"), ActivityId = Guid.NewGuid(), Sport = "run",
        StartTime = DateTimeOffset.UtcNow, Day = new DateOnly(2026, 3, 2), LastEventAt = DateTimeOffset.UtcNow,
    };
}
