using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Metrica.Analytics.Formulas;

namespace Metrica.Analytics;

/// <summary>
/// Letture dei risultati salvati per attivita' (REQ-011..REQ-014, REQ-023): le metriche di una singola attivita' e i record personali.
/// Ogni query e' filtrata per <c>user_id</c> (quello del token), in sola lettura (nessun blocco, nessun tracking) e non carica mai gli stream.
/// </summary>
/// <remarks>
/// <b>Chiave.</b> L'<c>activityId</c> dell'API e' l'id dell'attivita' in <c>activities</c> (<c>analytics.activities.activity_id</c>, indice
/// <c>(user_id, activity_id)</c>); i risultati puntano invece all'id interno di <c>analytics</c>, che non esce mai dal servizio.
/// <br/><b>Metodi.</b> Nelle colonne <c>varchar(16)</c> i metodi sono abbreviati (<see cref="MethodCodes"/>): la risposta espone sempre il
/// metodo della formula (<see cref="MethodCodes.Decode"/>), che e' quello documentato in <c>FORMULAS.md</c>. Un metodo senza codice esplicito
/// (ripiego a hash) si espone com'e' salvato: resta stabile ma non risalibile.
/// </remarks>
internal sealed class ActivityReadService(AnalyticsDbContext db, IRecomputeStatus status, IAlgorithmVersionProvider versions)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed class RecordRow
    {
        public string Sport { get; set; } = string.Empty;

        public string Kind { get; set; } = string.Empty;

        public string WindowKey { get; set; } = string.Empty;

        public double Value { get; set; }

        public Guid ActivityId { get; set; }

        public DateTimeOffset StartTime { get; set; }
    }

    /// <summary>Metriche dell'attivita' dell'utente, o <c>null</c> se l'attivita' non esiste, e' di un altro utente o non ha ancora risultati.</summary>
    public async Task<ActivityMetricsResponse?> GetMetricsAsync(Guid userId, Guid activityId, CancellationToken ct)
    {
        var metric = await (
            from a in db.Activities.AsNoTracking()
            join m in db.ActivityMetrics.AsNoTracking() on a.Id equals m.ActivityId
            where a.UserId == userId && a.ActivityId == activityId && m.UserId == userId
            orderby m.ComputedAt descending
            select m).FirstOrDefaultAsync(ct);
        if (metric is null)
        {
            return null;
        }

        var efforts = await db.BestEfforts.AsNoTracking()
            .Where(b => b.ActivityId == metric.ActivityId && b.UserId == userId)
            .Select(b => new { b.Kind, b.WindowKey, b.Value })
            .ToListAsync(ct);
        var sport = SportText.Parse(metric.Sport);
        var windows = RecordCatalog.Windows(metric.Sport).Select((w, i) => (w.Kind, w.WindowKey, Index: i)).ToDictionary(w => (w.Kind, w.WindowKey), w => w.Index);
        var records = efforts
            .OrderBy(e => windows.GetValueOrDefault((e.Kind, e.WindowKey), int.MaxValue))
            .ThenBy(e => e.Kind, StringComparer.Ordinal)
            .ThenBy(e => e.WindowKey, StringComparer.Ordinal)
            .Select(e => new ActivityRecordEntry(e.Kind, e.WindowKey, RecordCatalog.UnitOf(e.Kind), e.Value))
            .ToList();

        var zones = (JsonSerializer.Deserialize<Dictionary<string, ZoneEntry>>(metric.ZoneSeconds, Json) ?? [])
            .OrderBy(z => z.Key, StringComparer.Ordinal)
            .Select(z => new ActivityZoneEntry(z.Key, ZoneUnit(z.Key), z.Value.Method, z.Value.Limits, z.Value.Seconds, z.Value.TotalSeconds))
            .ToList();
        var omitted = (JsonSerializer.Deserialize<Dictionary<string, string>>(metric.Omitted, Json) ?? [])
            .OrderBy(o => o.Key, StringComparer.Ordinal)
            .Select(o => new OmissionEntry(o.Key, o.Value))
            .ToList();
        var anomalies = (JsonSerializer.Deserialize<List<AnomalyEntry>>(metric.Anomalies, Json) ?? [])
            .Select(a => new AnomalyReportEntry(a.Stream, a.Kind, a.Count, a.FirstOffsetSeconds, a.LastOffsetSeconds, a.AffectedSeconds))
            .ToList();

        return new ActivityMetricsResponse(
            activityId,
            sport,
            metric.Day,
            metric.Tss is { } tss && metric.TssMethod is { } tssMethod ? new ActivityLoadEntry(tss, MethodCodes.Decode(tssMethod)) : null,
            metric.NormalizedPower,
            metric.IntensityFactor,
            metric.PacePer100m,
            zones,
            records,
            Sample(metric.Vo2maxSample, "ml/kg/min", metric.Vo2maxMethod),
            Sample(metric.EnergyKj, "kJ", metric.EnergyMethod),
            omitted,
            anomalies,
            metric.AlgorithmVersion,
            metric.ComputedAt,
            await status.IsRecomputingAsync(userId, ct));
    }

    /// <summary>
    /// Carico (TSS e metodo) delle attivita' indicate che appartengono all'utente e ne hanno uno, con una sola query. Le altre (sconosciute,
    /// di un altro utente, senza risultato o con carico omesso) non compaiono: l'esito e' lo stesso e non rivela nulla. Come in
    /// <see cref="GetMetricsAsync"/> il valore e' quello salvato (nessun arrotondamento), il metodo e' decodificato con
    /// <see cref="MethodCodes.Decode"/> e c'e' un solo risultato per attivita'. L'ordine e' quello di <paramref name="activityIds"/>
    /// (distinti, gia' nell'ordine della prima comparsa).
    /// </summary>
    public async Task<IReadOnlyList<ActivityLoadBatchEntry>> GetLoadBatchAsync(Guid userId, IReadOnlyList<Guid> activityIds, CancellationToken ct)
    {
        var rows = await (
            from a in db.Activities.AsNoTracking()
            join m in db.ActivityMetrics.AsNoTracking() on a.Id equals m.ActivityId
            where a.UserId == userId && m.UserId == userId && activityIds.Contains(a.ActivityId) && m.Tss != null && m.TssMethod != null
            select new { a.ActivityId, Tss = m.Tss!.Value, Method = m.TssMethod! }).ToListAsync(ct);
        var byId = rows.ToDictionary(r => r.ActivityId);

        return [.. activityIds.Where(byId.ContainsKey).Select(id => new ActivityLoadBatchEntry(id, byId[id].Tss, MethodCodes.Decode(byId[id].Method)))];
    }

    /// <summary>
    /// Record personali: per ogni finestra di ogni sport (run, ride, swim) il migliore tra le righe di <c>best_efforts</c> dell'utente
    /// (potenza piu' alta, tempo piu' basso; a parita' l'attivita' piu' vecchia, poi l'id), con attivita' e giorno di provenienza. Una
    /// finestra senza dati e' presente con <c>insufficient-data</c>.
    /// </summary>
    public async Task<RecordsResponse> GetRecordsAsync(Guid userId, CancellationToken ct)
    {
        // Un solo passaggio sull'indice (user_id, kind, window_key): DISTINCT ON sceglie il migliore di ogni chiave.
        var rows = await db.Database.SqlQuery<RecordRow>(
            $"""
            SELECT DISTINCT ON (b.sport, b.kind, b.window_key) b.sport AS sport, b.kind AS kind, b.window_key AS window_key, b.value AS value,
                   a.activity_id AS activity_id, a.start_time AS start_time
            FROM analytics.best_efforts b
            JOIN analytics.activities a ON a.id = b.activity_id
            WHERE b.user_id = {userId} AND a.user_id = {userId}
            ORDER BY b.sport, b.kind, b.window_key, CASE WHEN b.kind = 'power' THEN -b.value ELSE b.value END, a.start_time, a.activity_id
            """).ToListAsync(ct);
        var best = rows.ToDictionary(r => (r.Sport, r.Kind, r.WindowKey));

        var items = new List<RecordEntry>();
        foreach (var sport in RecordCatalog.Sports)
        {
            foreach (var window in RecordCatalog.Windows(sport))
            {
                items.Add(best.TryGetValue((sport, window.Kind, window.WindowKey), out var row)
                    ? new RecordEntry(SportText.Parse(sport), window.Kind, window.WindowKey, window.Unit, row.Value, row.ActivityId, ReadQuery.DayOf(row.StartTime), null)
                    : new RecordEntry(SportText.Parse(sport), window.Kind, window.WindowKey, window.Unit, null, null, null, OmissionReasons.InsufficientData));
            }
        }

        return new RecordsResponse(items, versions.Version, await status.IsRecomputingAsync(userId, ct));
    }

    private static ActivitySampleEntry? Sample(double? value, string unit, string? method) =>
        value is { } v && method is not null ? new ActivitySampleEntry(v, unit, MethodCodes.Decode(method)) : null;

    /// <summary>Unita' dei limiti di una metrica di zona: i ritmi si calcolano sulla velocita' (m/s).</summary>
    private static string ZoneUnit(string metric) => metric switch
    {
        ZoneMetrics.HeartRate => "bpm",
        ZoneMetrics.Power => "W",
        _ => "m/s",
    };
}
