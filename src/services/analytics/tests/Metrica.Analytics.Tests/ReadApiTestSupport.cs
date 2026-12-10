using System.Text.Json;
using Metrica.TestInfrastructure;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Dati sintetici per le API di lettura, scritti direttamente nel database come superutente (nessun dato reale): una riga di
/// <c>activities</c> e una di <c>activity_metrics</c> con i valori scelti dal test, senza stream. Servono a provare le letture su dati
/// noti senza passare dal calcolo; i test che riguardano il calcolo usano gli eventi veri (<see cref="Apply"/>).
/// </summary>
internal static class ReadSeed
{
    /// <summary>
    /// Inserisce un'attivita' dell'utente e, se <paramref name="withMetrics"/>, le sue metriche; restituisce l'id dell'attivita' in
    /// <c>activities</c> (quello che le API espongono).
    /// </summary>
    public static async Task<Guid> ActivityAsync(
        TimescaleFixture db,
        Guid userId,
        string startUtc,
        string sport,
        double? tss,
        double distance = 0,
        double moving = 0,
        double? elevation = null,
        bool withMetrics = true,
        double? energyKj = null,
        string? energyMethod = null,
        double? vo2max = null,
        string? vo2maxMethod = null)
    {
        var start = DateTimeOffset.Parse(startUtc, System.Globalization.CultureInfo.InvariantCulture);
        var id = Guid.NewGuid();
        var publicId = Guid.NewGuid();
        await AnalyticsData.ExecuteAsync(
            db,
            """
            INSERT INTO analytics.activities (id, user_id, source, external_id, activity_id, sport, start_time, elapsed_seconds, moving_seconds,
                distance_meters, elevation_gain_meters, laps, time_offset_seconds, last_event_at)
            VALUES (@i, @u, 'seed', @e, @p, @s, @t, @m, @m, @d, @el, '[]'::jsonb, '{}', now())
            """,
            ("i", id), ("u", userId), ("e", id.ToString("N")), ("p", publicId), ("s", sport), ("t", start), ("m", moving), ("d", distance),
            ("el", (object?)elevation ?? DBNull.Value));
        if (withMetrics)
        {
            await AnalyticsData.ExecuteAsync(
                db,
                """
                INSERT INTO analytics.activity_metrics (activity_id, user_id, algorithm_version, computed_at, day, sport, tss, tss_method,
                    vo2max_sample, vo2max_method, energy_kj, energy_method, zone_seconds, omitted, anomalies)
                VALUES (@i, @u, 1, now(), @day, @s, @tss, CASE WHEN @tss::double precision IS NULL THEN NULL ELSE 'power-np-coggan' END,
                    @v, @vm, @en, @em, '{}'::jsonb, '{}'::jsonb, '[]'::jsonb)
                """,
                ("i", id), ("u", userId), ("day", DateOnly.FromDateTime(start.UtcDateTime)), ("s", sport),
                ("tss", (object?)tss ?? DBNull.Value), ("v", (object?)vo2max ?? DBNull.Value), ("vm", (object?)vo2maxMethod ?? DBNull.Value),
                ("en", (object?)energyKj ?? DBNull.Value), ("em", (object?)energyMethod ?? DBNull.Value));
        }

        return publicId;
    }

    /// <summary>Inserisce <paramref name="count"/> attivita' (run, ride, swim a rotazione) sparse su <paramref name="days"/> giorni dal giorno indicato, ciascuna con TSS tra 20 e 99.</summary>
    public static Task BulkAsync(TimescaleFixture db, Guid userId, int count, int days, DateOnly firstDay) =>
        AnalyticsData.ExecuteAsync(
            db,
            """
            INSERT INTO analytics.activities (id, user_id, source, external_id, activity_id, sport, start_time, elapsed_seconds, moving_seconds,
                distance_meters, elevation_gain_meters, laps, time_offset_seconds, last_event_at)
            SELECT gen_random_uuid(), @u, 'seed', 'bulk-' || g, gen_random_uuid(), (ARRAY['run','ride','swim'])[1 + g % 3],
                   ((@d::date)::timestamp AT TIME ZONE 'UTC') + (g % @n) * interval '1 day' + (g % 24) * interval '1 hour',
                   3600, 3500, 10000 + g, 100, '[]'::jsonb, '{}', now()
            FROM generate_series(1, @c) AS g;

            INSERT INTO analytics.activity_metrics (activity_id, user_id, algorithm_version, computed_at, day, sport, tss, tss_method,
                vo2max_sample, vo2max_method, energy_kj, energy_method, zone_seconds, omitted, anomalies)
            SELECT id, user_id, 1, now(), (start_time AT TIME ZONE 'UTC')::date, sport, 20 + (extract(epoch from start_time)::bigint / 3600) % 80,
                   'power-np-coggan', 45 + (extract(epoch from start_time)::bigint / 3600) % 10, 'acsm-ride-5min', 900, 'power-eff24',
                   '{}'::jsonb, '{}'::jsonb, '[]'::jsonb
            FROM analytics.activities WHERE user_id = @u AND source = 'seed' AND external_id LIKE 'bulk-%';

            INSERT INTO analytics.best_efforts (activity_id, kind, window_key, user_id, sport, value)
            SELECT id, 'power', '20min', user_id, 'ride', 200 + (extract(epoch from start_time)::bigint / 3600) % 100
            FROM analytics.activities WHERE user_id = @u AND source = 'seed' AND external_id LIKE 'bulk-%' AND sport = 'ride';
            """,
            ("u", userId), ("d", firstDay), ("n", days), ("c", count));

    public static Task SetLoadSettingsAsync(TimescaleFixture db, Guid userId, int ctlDays, int atlDays) =>
        AnalyticsData.ExecuteAsync(
            db,
            "INSERT INTO analytics.load_settings (user_id, ctl_days, atl_days) VALUES (@u, @c, @a)",
            ("u", userId), ("c", ctlDays), ("a", atlDays));
}

/// <summary>Letture comode dei JSON delle risposte di lettura.</summary>
internal static class ReadJson
{
    public static JsonElement Prop(this JsonElement element, string name) => element.GetProperty(name);

    public static double Num(this JsonElement element, string name) => element.GetProperty(name).GetDouble();

    public static string? Str(this JsonElement element, string name) =>
        element.GetProperty(name).ValueKind == JsonValueKind.Null ? null : element.GetProperty(name).GetString();

    public static bool IsNull(this JsonElement element, string name) => element.GetProperty(name).ValueKind == JsonValueKind.Null;

    public static IReadOnlyList<JsonElement> Items(this JsonElement element, string name) => [.. element.GetProperty(name).EnumerateArray()];

    public static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
}
