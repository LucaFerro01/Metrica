using System.Globalization;
using System.Text.Json;
using Npgsql;
using Metrica.Contracts;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>Costruzione degli eventi di <c>activities</c> usati dai test, con istanti scelti dal test. Solo dati sintetici.</summary>
internal static class ActivityEvents
{
    public const string Source = "strava";

    /// <summary>Marcatore nei campi sensibili: nessun log deve mai riportarlo.</summary>
    public const string Marker = "zqxprivacymarker";

    /// <summary>Un istante di partenza comodo; i test aggiungono secondi o microsecondi.</summary>
    public static readonly DateTimeOffset T0 = new(2026, 3, 1, 10, 0, 0, TimeSpan.Zero);

    /// <summary>Il giorno UTC di <see cref="T0"/>: le voci dei test stanno qui.</summary>
    public static readonly DateOnly Day = new(2026, 3, 1);

    /// <summary>Corsa di 600 s e 1800 m a <paramref name="start"/> (come la voce <c>MinimalDocument</c>: 600 s a 3 m/s): abbinamento perfetto.</summary>
    public static ActivitySnapshot Snapshot(
        string externalId, Guid? activityId = null, Sport sport = Sport.Run, DateTimeOffset? start = null, double moving = 600, double distance = 1800,
        double? elapsed = null, string source = Source) =>
        new(
            activityId ?? Guid.NewGuid(),
            source,
            externalId,
            sport,
            start ?? T0,
            elapsed ?? moving + 50,
            moving,
            distance,
            12.5,
            new ActivitySummary(148.5, 181, 230.5, 87),
            [new LapData(T0, 300, 900)],
            new StreamColumns([0, 1, 2], null, null, null, null, null, null, null),
            null);

    public static EventEnvelope<ActivitySnapshot> Stored(Guid userId, ActivitySnapshot data, DateTimeOffset at) =>
        new(Guid.NewGuid(), EventNames.ActivityStored, 1, at, userId, Guid.NewGuid(), data);

    public static EventEnvelope<ActivitySnapshot> Updated(Guid userId, ActivitySnapshot data, DateTimeOffset at) =>
        new(Guid.NewGuid(), EventNames.ActivityUpdated, 1, at, userId, Guid.NewGuid(), data);

    public static EventEnvelope<ActivityRemoved> Removed(Guid userId, string externalId, DateTimeOffset at, Guid? activityId = null, string source = Source) =>
        new(Guid.NewGuid(), EventNames.ActivityRemoved, 1, at, userId, Guid.NewGuid(), new ActivityRemoved(activityId ?? Guid.NewGuid(), source, externalId));

    public static byte[] Serialize<T>(EventEnvelope<T> envelope) => JsonSerializer.SerializeToUtf8Bytes(envelope, ContractJson.Options);
}

/// <summary>Un evento da applicare: il tipo decide il gestore (stessa strada del consumatore, senza NATS).</summary>
internal abstract record AppliedEvent
{
    public abstract Task ApplyAsync(TrainingPlanDbContext context, TimeProvider clock);

    public sealed record Stored(EventEnvelope<ActivitySnapshot> Envelope) : AppliedEvent
    {
        public override Task ApplyAsync(TrainingPlanDbContext context, TimeProvider clock) =>
            new ActivityStoredHandler(context, new MatchingService(context, clock)).HandleAsync(Envelope, CancellationToken.None);
    }

    public sealed record Updated(EventEnvelope<ActivitySnapshot> Envelope) : AppliedEvent
    {
        public override Task ApplyAsync(TrainingPlanDbContext context, TimeProvider clock) =>
            new ActivityUpdatedHandler(context, new MatchingService(context, clock)).HandleAsync(Envelope, CancellationToken.None);
    }

    public sealed record Removed(EventEnvelope<ActivityRemoved> Envelope) : AppliedEvent
    {
        public override Task ApplyAsync(TrainingPlanDbContext context, TimeProvider clock) =>
            new ActivityRemovedHandler(context, new MatchingService(context, clock)).HandleAsync(Envelope, CancellationToken.None);
    }
}

/// <summary>Applicazione degli eventi come fa il consumatore: una transazione per evento.</summary>
internal static class Apply
{
    public static readonly DateTimeOffset ClockNow = new(2026, 9, 15, 12, 0, 0, TimeSpan.Zero);

    public static async Task InTransactionAsync(TimescaleFixture db, AppliedEvent applied, TimeProvider? clock = null)
    {
        await MigratedDatabase.EnsureAsync(db);
        await using var context = MigratedDatabase.NewContext(db);
        await using var transaction = await context.Database.BeginTransactionAsync();
        await applied.ApplyAsync(context, clock ?? new ManualTimeProvider(ClockNow));
        await transaction.CommitAsync();
    }

    public static async Task AllAsync(TimescaleFixture db, IEnumerable<AppliedEvent> events)
    {
        foreach (var applied in events)
        {
            await InTransactionAsync(db, applied);
        }
    }

    public static Task StoredAsync(TimescaleFixture db, Guid user, ActivitySnapshot data, DateTimeOffset at) =>
        InTransactionAsync(db, new AppliedEvent.Stored(ActivityEvents.Stored(user, data, at)));

    public static Task UpdatedAsync(TimescaleFixture db, Guid user, ActivitySnapshot data, DateTimeOffset at) =>
        InTransactionAsync(db, new AppliedEvent.Updated(ActivityEvents.Updated(user, data, at)));

    public static Task RemovedAsync(TimescaleFixture db, Guid user, string externalId, DateTimeOffset at, Guid? activityId = null) =>
        InTransactionAsync(db, new AppliedEvent.Removed(ActivityEvents.Removed(user, externalId, at, activityId)));
}

/// <summary>Riga di <c>activity_facts</c> letta come superutente (verifica indipendente dal codice sotto test).</summary>
internal sealed record FactRow(
    Guid Id, string Source, string ExternalId, Guid ActivityId, string Sport, DateTime StartTime, DateOnly Day, double? MovingSeconds,
    double? ElapsedSeconds, double? DistanceMeters, DateTime LastEventAt, DateTime? DeletedAt);

/// <summary>Riga di <c>matches</c> con il titolo della voce e l'id esterno dell'attivita' (cosi' si confrontano utenti diversi).</summary>
internal sealed record MatchRow(Guid Id, Guid EntryId, string EntryTitle, Guid FactId, string ExternalId, string State, string? Reason, double? Score);

/// <summary>Letture di verifica come superutente.</summary>
internal static class MatchData
{
    private static async Task<List<T>> QueryAsync<T>(TimescaleFixture db, string sql, Func<NpgsqlDataReader, T> map, params (string Name, object Value)[] parameters)
    {
        await MigratedDatabase.EnsureAsync(db);
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<T>();
        while (await reader.ReadAsync())
        {
            rows.Add(map(reader));
        }

        return rows;
    }

    public static Task<List<FactRow>> FactsAsync(TimescaleFixture db, Guid user) =>
        QueryAsync(
            db,
            """
            SELECT id, source, external_id, activity_id, sport, start_time, day, moving_seconds, elapsed_seconds, distance_meters, last_event_at, deleted_at
            FROM training_plan.activity_facts WHERE user_id = @u ORDER BY source, external_id
            """,
            r => new FactRow(
                r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetGuid(3), r.GetString(4), r.GetDateTime(5), r.GetFieldValue<DateOnly>(6),
                r.IsDBNull(7) ? null : r.GetDouble(7), r.IsDBNull(8) ? null : r.GetDouble(8), r.IsDBNull(9) ? null : r.GetDouble(9),
                r.GetDateTime(10), r.IsDBNull(11) ? null : r.GetDateTime(11)),
            ("u", user));

    public static async Task<FactRow?> FactAsync(TimescaleFixture db, Guid user, string externalId, string source = ActivityEvents.Source) =>
        (await FactsAsync(db, user)).SingleOrDefault(f => f.ExternalId == externalId && f.Source == source);

    public static Task<List<MatchRow>> MatchesAsync(TimescaleFixture db, Guid user) =>
        QueryAsync(
            db,
            """
            SELECT m.id, m.calendar_entry_id, e.title, m.activity_fact_id, f.external_id, m.state, m.dissolved_reason, m.score
            FROM training_plan.matches m
            JOIN training_plan.calendar_entries e ON e.id = m.calendar_entry_id
            JOIN training_plan.activity_facts f ON f.id = m.activity_fact_id
            WHERE m.user_id = @u ORDER BY e.title, f.external_id, m.state
            """,
            r => new MatchRow(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetGuid(3), r.GetString(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetDouble(7)),
            ("u", user));

    /// <summary>Gli abbinamenti in vigore (automatici o manuali) come <c>titolo-voce:id-esterno:stato</c>.</summary>
    public static async Task<List<string>> ActiveAsync(TimescaleFixture db, Guid user) =>
        [.. (await MatchesAsync(db, user)).Where(m => m.State != "dissolved").Select(m => $"{m.EntryTitle}:{m.ExternalId}:{m.State}")];

    public static async Task<int> VersionAsync(TimescaleFixture db, Guid entryId) =>
        (int)(await TrainingPlanSql.ScalarAsync(db, "SELECT version FROM training_plan.calendar_entries WHERE id = @e", ("e", entryId)))!;

    public static async Task<long> CountAsync(TimescaleFixture db, string table, Guid? user = null)
    {
        var sql = $"SELECT count(*) FROM training_plan.{table}" + (user is null ? "" : " WHERE user_id = @u");
        var parameters = user is { } id ? new (string Name, object Value)[] { ("u", id) } : [];
        return (long)(await TrainingPlanSql.ScalarAsync(db, sql, parameters))!;
    }

    public static async Task<bool> InboxContainsAsync(TimescaleFixture db, string consumer, Guid messageId) =>
        (long)(await TrainingPlanSql.ScalarAsync(
            db, "SELECT count(*) FROM training_plan.inbox WHERE consumer = @c AND message_id = @m", ("c", consumer), ("m", messageId)))! > 0;

    /// <summary>
    /// Lo stato osservabile di un utente, indipendente dagli id casuali e dagli istanti di scrittura: i fatti (senza id di riga) e gli abbinamenti
    /// (titolo della voce, id esterno, stato, motivo, punteggio). Serve a confrontare esiti ottenuti con ordini di arrivo diversi.
    /// </summary>
    public static async Task<string> StateAsync(TimescaleFixture db, Guid user)
    {
        var facts = (await FactsAsync(db, user)).Select(f => string.Join(
            "|",
            "fact", f.Source, f.ExternalId, f.ActivityId, f.Sport, Utc(f.StartTime), f.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Num(f.MovingSeconds), Num(f.ElapsedSeconds), Num(f.DistanceMeters), Utc(f.LastEventAt), f.DeletedAt is { } d ? Utc(d) : "-"));
        var matches = (await MatchesAsync(db, user)).Select(m => string.Join(
            "|", "match", m.EntryTitle, m.ExternalId, m.State, m.Reason ?? "-", m.Score is { } s ? s.ToString("0.000000", CultureInfo.InvariantCulture) : "-"));
        return string.Join("\n", facts.Concat(matches));
    }

    private static string Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);

    private static string Num(double? value) => value is { } v ? v.ToString("R", CultureInfo.InvariantCulture) : "-";
}

/// <summary>Voci sintetiche per i test del matching: preparate in SQL (non passano dal matching) o con le API (passano dal punto unico).</summary>
internal static class EntrySeed
{
    /// <summary>Voce di corsa del giorno con documento <c>MinimalDocument</c> (600 s, 1800 m): l'id si sceglie per riconoscerla.</summary>
    public static async Task<Guid> RunAsync(TimescaleFixture db, Guid user, DateOnly day, string title = "Corsa", Guid? id = null)
    {
        var entry = id ?? Guid.NewGuid();
        await CalendarSql.SeedEntryAsync(db, user, day, title, "run", TemplateSamples.MinimalDocument, entry);
        return entry;
    }

    public static async Task<Guid> RideAsync(TimescaleFixture db, Guid user, DateOnly day, string title = "Bici")
    {
        var entry = Guid.NewGuid();
        await CalendarSql.SeedEntryAsync(db, user, day, title, "ride", TemplateSamples.RideDocument, entry);
        return entry;
    }

    public static async Task<Guid> MultisportAsync(TimescaleFixture db, Guid user, DateOnly day, string title = "Triathlon")
    {
        var entry = Guid.NewGuid();
        await CalendarSql.SeedEntryAsync(db, user, day, title, "multisport", TemplateSamples.TriathlonDocument, entry);
        return entry;
    }
}

/// <summary>Esegue un <see cref="MatchingService"/> sul database dei test, in una transazione propria (come T28 chiamera' le operazioni manuali).</summary>
internal static class ManualOps
{
    public static async Task<MatchOperationResult> ConfirmAsync(TimescaleFixture db, Guid user, Guid entryId, Guid activityId)
    {
        await MigratedDatabase.EnsureAsync(db);
        await using var context = MigratedDatabase.NewContext(db);
        return await new MatchingService(context, new ManualTimeProvider(Apply.ClockNow)).ConfirmAsync(user, entryId, activityId, CancellationToken.None);
    }

    public static async Task<MatchOperationResult> ReplaceAsync(TimescaleFixture db, Guid user, Guid entryId, Guid activityId)
    {
        await MigratedDatabase.EnsureAsync(db);
        await using var context = MigratedDatabase.NewContext(db);
        return await new MatchingService(context, new ManualTimeProvider(Apply.ClockNow)).ManualReplaceAsync(user, entryId, activityId, CancellationToken.None);
    }

    public static async Task<MatchOperationResult> DissolveAsync(TimescaleFixture db, Guid user, Guid entryId)
    {
        await MigratedDatabase.EnsureAsync(db);
        await using var context = MigratedDatabase.NewContext(db);
        return await new MatchingService(context, new ManualTimeProvider(Apply.ClockNow)).DissolveAsync(user, entryId, CancellationToken.None);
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
