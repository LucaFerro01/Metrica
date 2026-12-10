using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Metrica.Analytics.Formulas;

namespace Metrica.Analytics;

/// <summary>Una metrica di zona: unita' dei limiti, sport che la usano e intervallo ammesso per i limiti sostitutivi.</summary>
/// <param name="Metric">Codice (<c>hr|power|run_pace|swim_pace</c>).</param>
/// <param name="Unit">Unita' dei limiti nell'API.</param>
/// <param name="Sports">Sport in cui la metrica si applica.</param>
/// <param name="Min">Limite minimo ammesso (incluso).</param>
/// <param name="Max">Limite massimo ammesso (incluso).</param>
/// <param name="PaceMeters">Metri della distanza del ritmo (1000 o 100), 0 per FC e potenza.</param>
internal sealed record ZoneMetricInfo(string Metric, string Unit, IReadOnlyList<string> Sports, double Min, double Max, double PaceMeters)
{
    /// <summary>Il ritmo e' in secondi per distanza: la zona piu' lenta (valore piu' alto) viene prima, quindi i limiti decrescono.</summary>
    public bool IsPace => PaceMeters > 0;

    /// <summary>Numero di limiti: uno in meno del numero di zone del modello predefinito.</summary>
    public int LimitCount => ActivityMetricsComputation.Template(Metric).Bands.Count - 1;
}

/// <summary>Le quattro metriche di zona nell'ordine con cui si elencano.</summary>
internal static class ZoneMetricCatalog
{
    public static readonly IReadOnlyList<ZoneMetricInfo> All =
    [
        new(ZoneMetrics.HeartRate, "bpm", ["run", "ride", "swim", "other"], ProfileLimits.ZoneHeartRateMin, ProfileLimits.ZoneHeartRateMax, 0),
        new(ZoneMetrics.Power, "W", ["ride"], ProfileLimits.ZonePowerMin, ProfileLimits.ZonePowerMax, 0),
        new(ZoneMetrics.RunPace, "s/km", ["run"], ProfileLimits.ZoneRunPaceMin, ProfileLimits.ZoneRunPaceMax, 1000),
        new(ZoneMetrics.SwimPace, "s/100m", ["swim"], ProfileLimits.ZoneSwimPaceMin, ProfileLimits.ZoneSwimPaceMax, 100),
    ];

    public static ZoneMetricInfo? Find(string metric) => All.FirstOrDefault(m => string.Equals(m.Metric, metric, StringComparison.Ordinal));

    /// <summary>Convalida i limiti sostitutivi: elementi numerici finiti nell'intervallo, numero giusto, ordine stretto. Un solo errore, sul campo <c>limits</c>.</summary>
    internal static bool TryParseLimits(ZoneMetricInfo metric, JsonElement? value, FieldErrors errors, out double[] limits)
    {
        limits = [];
        if (value is not { } element || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            errors.Add("limits", ApiErrorCodes.Required);
            return false;
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            errors.Add("limits", ApiErrorCodes.InvalidType);
            return false;
        }

        var parsed = new List<double>();
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number)
            {
                errors.Add("limits", ApiErrorCodes.InvalidType);
                return false;
            }

            if (!item.TryGetDouble(out var number) || !double.IsFinite(number))
            {
                errors.Add("limits", ApiErrorCodes.NotFinite);
                return false;
            }

            if (number < metric.Min || number > metric.Max)
            {
                errors.Add("limits", ApiErrorCodes.OutOfRange);
                return false;
            }

            parsed.Add(number);
        }

        if (parsed.Count != metric.LimitCount)
        {
            errors.Add("limits", ApiErrorCodes.InvalidCount);
            return false;
        }

        var ordered = parsed.Zip(parsed.Skip(1), (a, b) => metric.IsPace ? b < a : b > a).All(x => x);
        if (!ordered)
        {
            errors.Add("limits", ApiErrorCodes.NotMonotonic);
            return false;
        }

        limits = [.. parsed];
        return true;
    }
}

/// <summary>
/// Zone dell'atleta e costanti di carico (REQ-010, REQ-021; DEC-015). Le zone si calcolano con la stessa funzione del calcolo per attivita'
/// (<see cref="ActivityMetricsComputation.BuildModel"/>): predefinite dalle soglie in vigore alla data (DEC-015) o con i limiti sostituiti, e
/// quindi uguali a quelle con cui si calcolano le metriche. I limiti dei ritmi stanno in secondi per km (corsa) o per 100 m (nuoto), come
/// li legge il calcolo, che li converte in velocita'.
/// </summary>
/// <remarks>
/// La modifica o il ripristino dei limiti di una metrica creano un lavoro di ricalcolo di tutto lo storico degli sport che la usano
/// (<see cref="RecomputeRequests"/>) nella stessa transazione; <c>PUT /load/settings</c> non ne crea (la curva si calcola in lettura). Le
/// scritture prendono il blocco per utente (<see cref="UserLocks"/>). Nessun log: limiti e soglie sono dati sulla salute.
/// </remarks>
internal sealed class ZoneSettingsService(AnalyticsDbContext db, TimeProvider clock, RecomputeRequests recompute)
{
    public async Task<ZonesResponse> GetZonesAsync(Guid userId, DateOnly on, CancellationToken ct)
    {
        var values = await db.ProfileValues.AsNoTracking().Where(v => v.UserId == userId).ToListAsync(ct);
        var overrides = (await db.ZoneOverrides.AsNoTracking().Where(z => z.UserId == userId).ToListAsync(ct))
            .ToDictionary(z => z.Metric, z => z.Boundaries, StringComparer.Ordinal);
        var profile = ProfileInForce.Resolve(values, on);
        return new ZonesResponse(on, [.. ZoneMetricCatalog.All.Select(m => BuildSet(m, profile, overrides))]);
    }

    /// <summary>Sostituisce i limiti di una metrica; la stessa richiesta ripetuta non cambia nulla e non crea lavori.</summary>
    public async Task<ZoneSet> PutAsync(Guid userId, ZoneMetricInfo metric, double[] limits, DateOnly on, CancellationToken ct)
    {
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            await UserLocks.AcquireAsync(db, userId, ct);
            var now = Now();
            var existing = await db.ZoneOverrides.FirstOrDefaultAsync(z => z.UserId == userId && z.Metric == metric.Metric, ct);
            if (existing is null || !existing.Boundaries.SequenceEqual(limits))
            {
                if (existing is null)
                {
                    db.ZoneOverrides.Add(new ZoneOverride { UserId = userId, Metric = metric.Metric, Boundaries = limits, UpdatedAt = now });
                }
                else
                {
                    existing.Boundaries = limits;   // un array nuovo (non modificato sul posto): EF lo vede cambiato
                    existing.UpdatedAt = now;
                }

                recompute.Request(userId, RecomputeRequests.ZonesReasonPrefix + metric.Metric, null, null, now);
                await db.SaveChangesAsync(ct);
            }

            await transaction.CommitAsync(ct);
        }

        return (await GetZonesAsync(userId, on, ct)).Metrics.Single(m => m.Metric == metric.Metric);
    }

    /// <summary>Ripristina le zone predefinite di una metrica (idempotente: se non c'erano limiti sostituiti non fa nulla).</summary>
    public async Task ResetAsync(Guid userId, ZoneMetricInfo metric, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await UserLocks.AcquireAsync(db, userId, ct);
        var existing = await db.ZoneOverrides.FirstOrDefaultAsync(z => z.UserId == userId && z.Metric == metric.Metric, ct);
        if (existing is not null)
        {
            db.ZoneOverrides.Remove(existing);
            recompute.Request(userId, RecomputeRequests.ZonesReasonPrefix + metric.Metric, null, null, Now());
            await db.SaveChangesAsync(ct);
        }

        await transaction.CommitAsync(ct);
    }

    public async Task<LoadSettingsResponse> GetLoadSettingsAsync(Guid userId, CancellationToken ct)
    {
        var row = await db.LoadSettings.AsNoTracking().FirstOrDefaultAsync(l => l.UserId == userId, ct);
        return row is null
            ? new LoadSettingsResponse(Fitness.DefaultCtlDays, Fitness.DefaultAtlDays)
            : new LoadSettingsResponse(row.CtlDays, row.AtlDays);
    }

    /// <summary>
    /// Scrive le costanti di carico (interi da 1 a 365, gia' convalidati: il minimo 1 evita che EF sostituisca 0 col predefinito della colonna).
    /// Non crea lavori di ricalcolo: la curva CTL/ATL si calcola in lettura.
    /// </summary>
    public async Task<LoadSettingsResponse> PutLoadSettingsAsync(Guid userId, int ctlDays, int atlDays, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await UserLocks.AcquireAsync(db, userId, ct);
        var row = await db.LoadSettings.FirstOrDefaultAsync(l => l.UserId == userId, ct);
        if (row is null)
        {
            db.LoadSettings.Add(new LoadSetting { UserId = userId, CtlDays = ctlDays, AtlDays = atlDays });
        }
        else
        {
            row.CtlDays = ctlDays;
            row.AtlDays = atlDays;
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new LoadSettingsResponse(ctlDays, atlDays);
    }

    private static ZoneSet BuildSet(ZoneMetricInfo metric, ProfileInForce profile, IReadOnlyDictionary<string, double[]> overrides)
    {
        var source = overrides.ContainsKey(metric.Metric) ? "custom" : "default";
        var model = ActivityMetricsComputation.BuildModel(metric.Metric, profile, overrides);
        if (model.IsOmitted)
        {
            return new ZoneSet(metric.Metric, metric.Unit, metric.Sports, source, null, model.OmissionReason, null);
        }

        // I ritmi del modello sono velocita' (m/s): si riportano in secondi per distanza (la zona piu' lenta ha il limite inferiore aperto).
        double? Convert(double? bound) => bound is not { } value ? null : Math.Round(metric.IsPace ? metric.PaceMeters / value : value, 6);
        var zones = model.Value!.Bands
            .Select(b => new ZoneBandEntry(
                b.Number,
                b.Name,
                metric.IsPace && b.LowerBound <= 0 ? null : Convert(b.LowerBound),
                Convert(b.UpperBound)))
            .ToList();
        return new ZoneSet(metric.Metric, metric.Unit, metric.Sports, source, model.Method, null, zones);
    }

    private DateTimeOffset Now()
    {
        var now = clock.GetUtcNow();
        return new DateTimeOffset(now.UtcTicks - (now.UtcTicks % (TimeSpan.TicksPerMillisecond / 1000)), TimeSpan.Zero);
    }
}
