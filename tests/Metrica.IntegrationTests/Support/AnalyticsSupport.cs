using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Metrica.Contracts;
using Metrica.TestInfrastructure;

namespace Metrica.IntegrationTests.Support;

/// <summary>Stato del ricalcolo letto da <c>GET /api/analytics/status</c> (il contratto HTTP, come lo legge il web).</summary>
internal sealed record AnalyticsStatus(string State, int OpenJobs, int AlgorithmVersion);

/// <summary>Un giorno di <c>GET /api/analytics/load</c>.</summary>
internal sealed record LoadDay(DateOnly Day, double Load, double Ctl, double Atl, double Tsb);

/// <summary>
/// Operazioni ricorrenti degli scenari <c>Category=Analytics</c> (analytics T16): le chiamate dell'API di analytics attraverso il GATEWAY con la
/// sessione e l'intestazione anti-CSRF, le attese delle metriche e del ricalcolo, gli eventi sulle attivita' come li pubblicherebbero ingestion
/// (<c>ActivityImported</c>) e activities (<c>ActivityStored</c>, <c>ActivityUpdated</c>, <c>ActivityRemoved</c>), la curva di forma attesa.
/// </summary>
internal static class AnalyticsSupport
{
    public const string Category = "Analytics";

    /// <summary>Opzioni di sistema: i cinque servizi (analytics vero, ricalcolo acceso con lotti piccoli).</summary>
    public static readonly SystemOptions Options = new() { Analytics = true };

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Un giorno UTC trascorso da <paramref name="daysAgo"/> giorni, alle <paramref name="hour"/>: le date degli scenari non dipendono dall'orologio.</summary>
    public static DateTimeOffset DayAt(int daysAgo, int hour = 7) =>
        new(DateTime.UtcNow.Date.AddDays(-daysAgo).AddHours(hour), TimeSpan.Zero);

    public static DateOnly DayOf(DateTimeOffset instant) => DateOnly.FromDateTime(instant.UtcDateTime);

    public static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // ---- API di analytics attraverso il gateway -----------------------------------------------------------------------------------

    public static Task<ApiResponse> AnalyticsGetAsync(this EndToEndSystem system, string path, BrowserSession? browser = null) =>
        (browser ?? system.Session).GetAsync("/api/analytics" + path);

    /// <summary>Richiesta con corpo JSON e, se <paramref name="csrf"/>, l'intestazione anti-CSRF del web.</summary>
    public static Task<ApiResponse> AnalyticsSendAsync(
        this EndToEndSystem system, HttpMethod method, string path, object? body = null, bool csrf = true, BrowserSession? browser = null) =>
        (browser ?? system.Session).SendAsync(method, "/api/analytics" + path, body, csrf);

    /// <summary>Crea o sostituisce un valore del profilo (come fa il web: PUT con CSRF); il test fallisce se la risposta non e' 200/201.</summary>
    public static async Task<ApiResponse> PutProfileValueAsync(
        this EndToEndSystem system, string kind, string validFrom, object value, BrowserSession? browser = null)
    {
        var response = await system.AnalyticsSendAsync(HttpMethod.Put, "/profile/values", new { kind, validFrom, value }, browser: browser);
        Assert.True(
            response.Status is HttpStatusCode.OK or HttpStatusCode.Created,
            $"PUT /api/analytics/profile/values ({kind}): {(int)response.Status} {Expect.Safe(response.Body)}");
        return response;
    }

    /// <summary>Metriche di un'attivita': attende (di norma pochi secondi) che analytics le abbia calcolate e le restituisce.</summary>
    public static async Task<JsonElement> WaitForMetricsAsync(this EndToEndSystem system, Guid activityId, BrowserSession? browser = null)
    {
        var response = await Eventually.ValueAsync(
            () => system.AnalyticsGetAsync($"/activities/{activityId}/metrics", browser),
            r => r.Status == HttpStatusCode.OK,
            Eventually.Long,
            $"analytics ha le metriche dell'attivita' {activityId.ToString()[..8]}",
            r => $"{(int)r.Status} {Expect.Safe(r.Body)}");
        return response.Document.Clone();
    }

    public static async Task<JsonElement> MetricsAsync(this EndToEndSystem system, Guid activityId)
    {
        var response = await system.AnalyticsGetAsync($"/activities/{activityId}/metrics");
        Assert.True(response.Status == HttpStatusCode.OK, $"GET metrics: {(int)response.Status} {Expect.Safe(response.Body)}");
        return response.Document.Clone();
    }

    public static async Task<AnalyticsStatus> StatusAsync(this EndToEndSystem system, BrowserSession? browser = null)
    {
        var response = await system.AnalyticsGetAsync("/status", browser);
        Assert.True(response.Status == HttpStatusCode.OK, $"GET /api/analytics/status: {(int)response.Status} {Expect.Safe(response.Body)}");
        return JsonSerializer.Deserialize<AnalyticsStatus>(response.Body, Web)!;
    }

    /// <summary>Attende che l'utente non abbia piu' lavori di ricalcolo aperti (<c>idle</c>).</summary>
    public static Task<AnalyticsStatus> WaitForIdleAsync(this EndToEndSystem system, TimeSpan? timeout = null) =>
        Eventually.ValueAsync(
            () => system.StatusAsync(),
            s => s.State == "idle" && s.OpenJobs == 0,
            timeout ?? Eventually.Long,
            "il ricalcolo di analytics e' concluso (idle)",
            s => $"{s.State}, {s.OpenJobs} lavori aperti");

    /// <summary>Attende che analytics abbia esattamente <paramref name="count"/> attivita' dell'utente (opzionalmente di una fonte), dal database.</summary>
    public static Task WaitForAnalyticsActivitiesAsync(this EndToEndSystem system, int count, string? source = null, Guid? userId = null, TimeSpan? timeout = null) =>
        Eventually.ValueAsync(
            () => system.Db.ScalarAsync<long>(
                "SELECT count(*) FROM analytics.activities WHERE user_id = @u AND (@s::text IS NULL OR source = @s)",
                ("u", userId ?? system.UserId), ("s", (object?)source ?? DBNull.Value)),
            n => n == count,
            timeout ?? Eventually.Long,
            $"analytics ha {count} attivita'{(source is null ? string.Empty : " di fonte " + source)}",
            n => $"{n} attivita'");

    /// <summary>Attende che il relay di activities abbia pubblicato tutto e che i tre consumatori di analytics abbiano finito.</summary>
    public static Task WaitForPipelineAsync(this EndToEndSystem system) =>
        Eventually.AssertAsync(
            async () => await system.Db.ActivitiesOutboxUnpublishedAsync() == 0 && await system.NatsProbe.AnalyticsDrainedAsync(),
            Eventually.Long,
            "l'outbox di activities e' pubblicata e i consumatori di analytics hanno finito");

    public static async Task<IReadOnlyList<LoadDay>> LoadAsync(this EndToEndSystem system, DateOnly from, DateOnly to, string extraQuery = "")
    {
        var response = await system.AnalyticsGetAsync($"/load?from={Iso(from)}&to={Iso(to)}{extraQuery}");
        Assert.True(response.Status == HttpStatusCode.OK, $"GET /api/analytics/load: {(int)response.Status} {Expect.Safe(response.Body)}");
        return [.. response.Document.GetProperty("days").EnumerateArray().Select(d => new LoadDay(
            DateOnly.ParseExact(d.GetProperty("day").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture),
            d.GetProperty("load").GetDouble(),
            d.GetProperty("ctl").GetDouble(),
            d.GetProperty("atl").GetDouble(),
            d.GetProperty("tsb").GetDouble()))];
    }

    /// <summary>Il TSS di potenza atteso con la formula di Coggan per una potenza costante: <c>durata * NP * IF / (FTP * 3600) * 100</c>, cioe' <c>100 * ore * (P/FTP)^2</c>.</summary>
    public static double ExpectedConstantPowerTss(double seconds, double watts, double ftp) => 100 * (seconds / 3600) * Math.Pow(watts / ftp, 2);

    /// <summary>
    /// La curva attesa dai carichi giornalieri (primo giorno = primo con carico): medie mobili esponenziali con fattore 1/N (CTL 42, ATL 7 di
    /// default) e TSB = CTL - ATL del giorno precedente (0 il primo giorno): la stessa definizione di <c>GET /load</c>, scritta qui in modo indipendente.
    /// </summary>
    public static IReadOnlyList<(double Load, double Ctl, double Atl, double Tsb)> ExpectedCurve(IEnumerable<double> dailyLoads, int ctlDays = 42, int atlDays = 7)
    {
        double ctl = 0, atl = 0;
        var days = new List<(double, double, double, double)>();
        foreach (var load in dailyLoads)
        {
            var tsb = ctl - atl;
            ctl += (load - ctl) / ctlDays;
            atl += (load - atl) / atlDays;
            days.Add((load, ctl, atl, tsb));
        }

        return days;
    }

    // ---- Eventi come li pubblicherebbero ingestion e activities ---------------------------------------------------------------------

    /// <summary>
    /// Stream di <paramref name="points"/> punti a 1 Hz di una pedalata con potenza e frequenza costanti (nessuna anomalia: velocita' 8,5 m/s,
    /// posizione che avanza di circa 7,8 m al secondo, quota fissa).
    /// </summary>
    public static StreamColumns RideStream(int points, double powerWatts, double heartRate, double baseLatitude = 45.1234567)
    {
        IReadOnlyList<double?> Column(Func<int, double> value) => [.. Enumerable.Range(0, points).Select(i => (double?)value(i))];
        return new StreamColumns(
            [.. Enumerable.Range(0, points).Select(i => (double)i)],
            Column(i => baseLatitude + (i * 0.00007)),
            Column(_ => 9.0517341),
            Column(_ => 120),
            Column(_ => heartRate),
            Column(_ => powerWatts),
            Column(_ => 90),
            Column(_ => 8.5));
    }

    /// <summary>Un <c>ActivityImported</c> di bici come lo pubblica ingestion (stream di <paramref name="points"/> secondi a potenza e FC costanti).</summary>
    public static EventEnvelope<ActivityImported> ImportedRide(
        Guid userId, string source, string externalId, DateTimeOffset start, int points, double powerWatts, double heartRate = 140,
        DateTimeOffset? sourceUpdatedAt = null)
    {
        var data = new ActivityImported(
            source,
            externalId,
            Sport.Ride,
            start,
            ElapsedSeconds: points - 1,
            MovingSeconds: points - 1,
            DistanceMeters: 8.5 * (points - 1),
            ElevationGainMeters: 0,
            new ActivitySummary(heartRate, heartRate, powerWatts, 90),
            [],
            RideStream(points, powerWatts, heartRate),
            sourceUpdatedAt ?? (source == "file" ? null : start.AddMinutes(10)));
        return new EventEnvelope<ActivityImported>(Guid.NewGuid(), EventNames.ActivityImported, 1, DateTimeOffset.UtcNow, userId, Guid.NewGuid(), data);
    }

    /// <summary>L'istantanea di un'attivita' come la pubblica activities (id di activities, fonte, id esterno, stream).</summary>
    public static ActivitySnapshot Snapshot(
        Guid activityId, string source, string externalId, DateTimeOffset start, int points, double powerWatts, double heartRate = 140) =>
        new ActivitySnapshot(
            activityId,
            source,
            externalId,
            Sport.Ride,
            start,
            points - 1,
            points - 1,
            8.5 * (points - 1),
            0,
            new ActivitySummary(heartRate, heartRate, powerWatts, 90),
            [],
            RideStream(points, powerWatts, heartRate),
            SourceUpdatedAt: null);

    public static EventEnvelope<ActivitySnapshot> StoredEvent(Guid userId, ActivitySnapshot snapshot, DateTimeOffset occurredAt) =>
        new(Guid.NewGuid(), EventNames.ActivityStored, 1, occurredAt, userId, Guid.NewGuid(), snapshot);

    public static EventEnvelope<ActivitySnapshot> UpdatedEvent(Guid userId, ActivitySnapshot snapshot, DateTimeOffset occurredAt) =>
        new(Guid.NewGuid(), EventNames.ActivityUpdated, 1, occurredAt, userId, Guid.NewGuid(), snapshot);

    public static EventEnvelope<ActivityRemoved> RemovedEvent(Guid userId, ActivitySnapshot snapshot, DateTimeOffset occurredAt) =>
        new(Guid.NewGuid(), EventNames.ActivityRemoved, 1, occurredAt, userId, Guid.NewGuid(), new ActivityRemoved(snapshot.ActivityId, snapshot.Source, snapshot.ExternalId));

    /// <summary>Pubblica ingestion-like <c>ActivityDeleted</c> (la cancellazione di un'attivita' nella sorgente).</summary>
    public static Task PublishDeletedAsync(this EndToEndSystem system, Guid userId, string source, string externalId) =>
        system.NatsProbe.PublishAsync(
            EventNames.ActivityDeletedSubject,
            new EventEnvelope<ActivityDeleted>(Guid.NewGuid(), EventNames.ActivityDeleted, 1, DateTimeOffset.UtcNow, userId, Guid.NewGuid(), new ActivityDeleted(source, externalId)));


    // ---- Tracce ---------------------------------------------------------------------------------------------------------------------

    /// <summary>Ascolta tutti gli <see cref="ActivitySource"/> del processo (i servizi girano nel processo dei test) e conserva, per ogni span chiuso, tutto cio' che porta.</summary>
    public sealed class SpanRecorder : IDisposable
    {
        private readonly ConcurrentQueue<string> _spans = new();
        private readonly ActivityListener _listener;

        public SpanRecorder()
        {
            _listener = new ActivityListener
            {
                // Solo le sorgenti che i servizi ESPORTANO (ServiceDefaults: strumentazione di ASP.NET Core e di HttpClient). La sorgente di Npgsql non e'
                // registrata: un suo span (con il testo dell'errore del database) esisterebbe solo con un ascoltatore che la richiede.
                ShouldListenTo = source => source.Name.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal) || source.Name.StartsWith("System.Net.Http", StringComparison.Ordinal),
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = Record,
            };
            ActivitySource.AddActivityListener(_listener);
        }

        /// <summary>Gli span come voci di log (servizio <c>traccia</c>), con nome, tag, eventi e baggage.</summary>
        public IReadOnlyList<LogEntry> AsEntries() =>
            [.. _spans.Select(dump => new LogEntry("traccia", "span", Microsoft.Extensions.Logging.LogLevel.Information, default, dump))];

        public void Dispose() => _listener.Dispose();

        private void Record(Activity activity)
        {
            // I valori sono letti a span chiuso: gli arricchimenti (mascheramenti) sono gia' stati applicati.
            var dump = new StringBuilder(activity.DisplayName).Append(' ').Append(activity.OperationName).Append(' ').Append(activity.Source.Name);
            foreach (var tag in activity.TagObjects)
            {
                dump.Append(' ').Append(tag.Key).Append('=').Append(tag.Value);
            }

            foreach (var item in activity.Events)
            {
                dump.Append(" evento ").Append(item.Name);
                foreach (var tag in item.Tags)
                {
                    dump.Append(' ').Append(tag.Key).Append('=').Append(tag.Value);
                }
            }

            foreach (var item in activity.Baggage)
            {
                dump.Append(" baggage ").Append(item.Key).Append('=').Append(item.Value);
            }

            _spans.Enqueue(dump.ToString());
        }
    }
}
