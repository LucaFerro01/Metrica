using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using Metrica.Contracts;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.SnapshotEvents;

namespace Metrica.Analytics.Tests;

/// <summary>Riga di <c>analytics.activity_metrics</c> letta come superutente (verifica indipendente dal codice sotto test).</summary>
internal sealed record MetricsRow(
    Guid ActivityId, Guid UserId, int AlgorithmVersion, DateTime ComputedAt, DateOnly Day, string Sport, double? Tss, string? TssMethod,
    double? NormalizedPower, double? IntensityFactor, double? PacePer100m, double? Vo2maxSample, string? Vo2maxMethod, double? EnergyKj,
    string? EnergyMethod, string ZoneSeconds, string Omitted, string Anomalies)
{
    /// <summary>Motivo di omissione della chiave (<c>tss</c>, <c>zones.hr</c>, <c>record.power.20min</c>, ...), o <c>null</c> se non e' omessa.</summary>
    public string? OmittedReason(string key)
    {
        using var document = JsonDocument.Parse(Omitted);
        return document.RootElement.TryGetProperty(key, out var value) ? value.GetString() : null;
    }

    public IReadOnlyList<string> OmittedKeys()
    {
        using var document = JsonDocument.Parse(Omitted);
        return [.. document.RootElement.EnumerateObject().Select(p => p.Name)];
    }

    /// <summary>Secondi per zona della metrica (<c>hr</c>, <c>power</c>, <c>run_pace</c>, <c>swim_pace</c>), o <c>null</c> se non calcolata.</summary>
    public double[]? ZoneSecondsOf(string metric)
    {
        using var document = JsonDocument.Parse(ZoneSeconds);
        return document.RootElement.TryGetProperty(metric, out var zone)
            ? [.. zone.GetProperty("seconds").EnumerateArray().Select(e => e.GetDouble())]
            : null;
    }

    public double[]? ZoneLimitsOf(string metric)
    {
        using var document = JsonDocument.Parse(ZoneSeconds);
        return document.RootElement.TryGetProperty(metric, out var zone)
            ? [.. zone.GetProperty("limits").EnumerateArray().Select(e => e.GetDouble())]
            : null;
    }

    public string? ZoneMethodOf(string metric)
    {
        using var document = JsonDocument.Parse(ZoneSeconds);
        return document.RootElement.TryGetProperty(metric, out var zone) ? zone.GetProperty("method").GetString() : null;
    }

    /// <summary>Anomalie come <c>stream/tipo</c> con il conteggio.</summary>
    public IReadOnlyDictionary<string, int> AnomalyCounts()
    {
        using var document = JsonDocument.Parse(Anomalies);
        return document.RootElement.EnumerateArray()
            .ToDictionary(e => $"{e.GetProperty("stream").GetString()}/{e.GetProperty("kind").GetString()}", e => e.GetProperty("count").GetInt32());
    }

    /// <summary>Tutto tranne <c>computed_at</c>: due calcoli sugli stessi dati devono essere uguali in questo.</summary>
    public MetricsRow WithoutInstant() => this with { ComputedAt = default };
}

internal sealed record ProposalRow(Guid Id, string Kind, double Value, string Basis, string BasisHash, string Confidence, string Status, DateTime CreatedAt, DateTime? DecidedAt);

/// <summary>Letture e scritture di verifica per le metriche, il profilo e le proposte (come superutente).</summary>
internal static class MetricsData
{
    public static async Task<MetricsRow?> MetricsAsync(TimescaleFixture db, Guid userId, string source, string externalId)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT m.activity_id, m.user_id, m.algorithm_version, m.computed_at, m.day, m.sport, m.tss, m.tss_method, m.normalized_power,
                   m.intensity_factor, m.pace_per_100m, m.vo2max_sample, m.vo2max_method, m.energy_kj, m.energy_method,
                   m.zone_seconds::text, m.omitted::text, m.anomalies::text
            FROM analytics.activity_metrics m JOIN analytics.activities a ON a.id = m.activity_id
            WHERE a.user_id = @u AND a.source = @s AND a.external_id = @e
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
        string? S(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
        return new MetricsRow(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetInt32(2), DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc),
            reader.GetFieldValue<DateOnly>(4), reader.GetString(5), D(6), S(7), D(8), D(9), D(10), D(11), S(12), D(13), S(14),
            reader.GetString(15), reader.GetString(16), reader.GetString(17));
    }

    /// <summary>Record dell'attivita' come <c>kind/window_key</c> -> valore.</summary>
    public static async Task<IReadOnlyDictionary<string, double>> BestEffortsAsync(TimescaleFixture db, Guid userId, string source, string externalId)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT b.kind, b.window_key, b.value
            FROM analytics.best_efforts b JOIN analytics.activities a ON a.id = b.activity_id
            WHERE a.user_id = @u AND a.source = @s AND a.external_id = @e
            """,
            connection);
        command.Parameters.AddWithValue("u", userId);
        command.Parameters.AddWithValue("s", source);
        command.Parameters.AddWithValue("e", externalId);
        var records = new Dictionary<string, double>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            records[$"{reader.GetString(0)}/{reader.GetString(1)}"] = reader.GetDouble(2);
        }

        return records;
    }

    /// <summary>Coppie (giorno, TSS) delle attivita' dell'utente, in ordine di giorno e TSS.</summary>
    public static async Task<IReadOnlyList<(DateOnly Day, double? Tss)>> DailyTssAsync(TimescaleFixture db, Guid userId)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT day, tss FROM analytics.activity_metrics WHERE user_id = @u ORDER BY day, tss", connection);
        command.Parameters.AddWithValue("u", userId);
        var rows = new List<(DateOnly, double?)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetFieldValue<DateOnly>(0), reader.IsDBNull(1) ? null : reader.GetDouble(1)));
        }

        return rows;
    }

    public static async Task<IReadOnlyList<ProposalRow>> ProposalsAsync(TimescaleFixture db, Guid userId, string kind)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT id, kind, value_number, basis::text, basis_hash, confidence, status, created_at, decided_at
            FROM analytics.threshold_proposals WHERE user_id = @u AND kind = @k ORDER BY created_at, basis_hash
            """,
            connection);
        command.Parameters.AddWithValue("u", userId);
        command.Parameters.AddWithValue("k", kind);
        var rows = new List<ProposalRow>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new ProposalRow(
                reader.GetGuid(0), reader.GetString(1), reader.GetDouble(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
                reader.GetString(6), DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc),
                reader.IsDBNull(8) ? null : DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc)));
        }

        return rows;
    }

    public static Task SetProposalStatusAsync(TimescaleFixture db, Guid proposalId, string status) =>
        AnalyticsData.ExecuteAsync(
            db, "UPDATE analytics.threshold_proposals SET status = @s, decided_at = now() WHERE id = @i", ("s", status), ("i", proposalId));

    public static Task SetProfileAsync(TimescaleFixture db, Guid userId, string kind, DateOnly validFrom, double? number = null, string? text = null) =>
        AnalyticsData.ExecuteAsync(
            db,
            """
            INSERT INTO analytics.profile_values (id, user_id, kind, valid_from, value_number, value_text, created_at)
            VALUES (@i, @u, @k, @f, @n, @t, now())
            """,
            ("i", Guid.NewGuid()), ("u", userId), ("k", kind), ("f", validFrom), ("n", (object?)number ?? DBNull.Value), ("t", (object?)text ?? DBNull.Value));

    /// <summary>Un profilo completo con valori tondi, valido da una data lontana: FTP 200 W, FC 190/50, 70 kg, 175 cm, nato nel 1990, maschio, soglia di ritmo 4 m/s (250 s/km), CSS 1 m/s (100 s/100 m).</summary>
    public static async Task SetFullProfileAsync(TimescaleFixture db, Guid userId)
    {
        var from = new DateOnly(2020, 1, 1);
        await SetProfileAsync(db, userId, ProfileKinds.Ftp, from, 200);
        await SetProfileAsync(db, userId, ProfileKinds.HeartRateMax, from, 190);
        await SetProfileAsync(db, userId, ProfileKinds.HeartRateRest, from, 50);
        await SetProfileAsync(db, userId, ProfileKinds.Weight, from, 70);
        await SetProfileAsync(db, userId, ProfileKinds.Height, from, 175);
        await SetProfileAsync(db, userId, ProfileKinds.BirthDate, from, text: "1990-01-01");
        await SetProfileAsync(db, userId, ProfileKinds.Sex, from, text: "male");
        await SetProfileAsync(db, userId, ProfileKinds.RunThresholdPace, from, 4.0);
        await SetProfileAsync(db, userId, ProfileKinds.Css, from, 1.0);
    }

    public static Task SetZoneOverrideAsync(TimescaleFixture db, Guid userId, string metric, double[] boundaries) =>
        AnalyticsData.ExecuteAsync(
            db,
            "INSERT INTO analytics.zone_overrides (user_id, metric, boundaries, updated_at) VALUES (@u, @m, @b, now())",
            ("u", userId), ("m", metric), ("b", boundaries));
}

/// <summary>Costruttori di stream e attivita' per i test delle metriche: un punto al secondo, salvo diversa indicazione.</summary>
internal static class Streams
{
    public static StreamColumns Build(
        int points,
        Func<int, double?>? power = null,
        Func<int, double?>? heartRate = null,
        Func<int, double?>? speed = null,
        Func<int, double?>? latitude = null,
        Func<int, double?>? longitude = null,
        Func<int, double?>? altitude = null,
        Func<int, double>? time = null)
    {
        IReadOnlyList<double> offsets = [.. Enumerable.Range(0, points).Select(i => time?.Invoke(i) ?? i)];
        IReadOnlyList<double?>? Column(Func<int, double?>? f) => f is null ? null : [.. Enumerable.Range(0, points).Select(f)];
        return new StreamColumns(offsets, Column(latitude), Column(longitude), Column(altitude), Column(heartRate), Column(power), null, Column(speed));
    }

    /// <summary>Stream senza alcun punto (attivita' senza stream).</summary>
    public static StreamColumns Empty() => new([], null, null, null, null, null, null, null);

    /// <summary>Attivita' con l'inizio, lo stream e le durate scelti dal test (giri e sintesi vuoti salvo indicazione).</summary>
    public static ActivitySnapshot Activity(
        string externalId,
        Sport sport,
        StreamColumns stream,
        DateTimeOffset? start = null,
        double distance = 0,
        double moving = 3600,
        ActivitySummary? summary = null,
        string source = "file") =>
        Snapshot(source, externalId, sport: sport) with
        {
            StartTime = start ?? T0.AddMinutes(-30),
            Stream = stream,
            DistanceMeters = distance,
            MovingSeconds = moving,
            ElapsedSeconds = moving,
            Summary = summary ?? new ActivitySummary(null, null, null, null),
            Laps = [],
        };
}

/// <summary>Logger in memoria: cattura ogni messaggio di ogni categoria a ogni livello.</summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<string> Messages { get; } = new();

    /// <summary>Solo i messaggi delle categorie del ricalcolo (<c>Metrica.Analytics.Recompute*</c>): quelli di EF e dei consumatori sono altro codice.</summary>
    public ConcurrentQueue<string> RecomputeMessages { get; } = new();

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(this, categoryName.StartsWith("Metrica.Analytics.Recompute", StringComparison.Ordinal));

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(CapturingLoggerProvider owner, bool recompute) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            owner.Messages.Enqueue(message);
            if (recompute)
            {
                owner.RecomputeMessages.Enqueue(message);
            }

            if (exception is not null)
            {
                owner.Messages.Enqueue(exception.ToString());
            }
        }
    }
}
