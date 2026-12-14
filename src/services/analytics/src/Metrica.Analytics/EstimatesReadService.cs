using Microsoft.EntityFrameworkCore;
using Metrica.Analytics.Formulas;

namespace Metrica.Analytics;

/// <summary>
/// Stime indicative di VO2max, FTP e TDEE giornaliero (REQ-018; DEC-011, DEC-016), calcolate in lettura con le funzioni pure di
/// <see cref="Estimates"/> dai campioni salvati per attivita' (<c>vo2max_sample</c>, <c>energy_kj</c>, record a 20 minuti) e dal profilo in vigore:
/// nessuno stream. Ogni query e' filtrata per <c>user_id</c> (quello del token). Il profilo serve solo al calcolo del metabolismo basale e non
/// compare mai nella risposta: solo le stime, con metodo, dati usati, confidenza e limiti come codici (mai testo libero), oppure il motivo
/// dell'assenza.
/// </summary>
/// <remarks>
/// <b>Intervallo.</b> <c>[from, to]</c> (predefinito: gli ultimi 30 giorni, oggi compreso) e' l'intervallo dei punti del VO2max e dei giorni
/// del TDEE. La media mobile del VO2max usa anche i campioni dei 27 giorni precedenti <c>from</c> (cosi' lo stesso giorno ha lo stesso valore a
/// prescindere da <c>from</c>, come per la curva di forma, DEC-017) ma restituisce solo i punti dell'intervallo. La FTP e' quella di
/// <c>to</c>: il migliore sforzo di 20 minuti dei 90 giorni fino a <c>to</c> (95%), con l'id dell'attivita' in <c>activities</c>.
/// </remarks>
internal sealed class EstimatesReadService(AnalyticsDbContext db, IRecomputeStatus status, IAlgorithmVersionProvider versions)
{
    /// <summary>Giorni dell'intervallo predefinito (oggi compreso).</summary>
    public const int DefaultDays = 30;

    public async Task<EstimatesResponse> GetAsync(Guid userId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var vo2 = await Vo2maxAsync(userId, from, to, ct);
        var ftp = await FtpAsync(userId, to, ct);
        var tdee = await TdeeAsync(userId, from, to, ct);
        return new EstimatesResponse(from, to, vo2, ftp, tdee, versions.Version, await status.IsRecomputingAsync(userId, ct));
    }

    private async Task<Vo2maxEstimateEntry> Vo2maxAsync(Guid userId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var leadIn = ReadQuery.Before(from, Estimates.TrendWindowDays - 1);
        var samples = await db.ActivityMetrics.AsNoTracking()
            .Where(m => m.UserId == userId && m.Day >= leadIn && m.Day <= to && m.Vo2maxSample != null && m.Vo2maxMethod != null)
            .Select(m => new { m.Day, Value = m.Vo2maxSample ?? 0, Method = m.Vo2maxMethod ?? string.Empty })
            .ToListAsync(ct);
        var trend = Estimates.Vo2maxTrend([.. samples.Select(s => new Vo2maxPoint(s.Day, s.Value, MethodCodes.Decode(s.Method)))]);
        if (trend.IsOmitted)
        {
            return OmittedVo2max(trend.Method, trend.OmissionReason!, trend.AlgorithmVersion);
        }

        var value = trend.Value!;
        var points = value.Points.Where(p => p.Day >= from).ToList();
        if (points.Count == 0)
        {
            // Solo campioni precedenti all'intervallo (servivano alla media): nessun punto da mostrare.
            return OmittedVo2max(trend.Method, OmissionReasons.InsufficientData, trend.AlgorithmVersion);
        }

        return new Vo2maxEstimateEntry(
            trend.Method,
            "ml/kg/min",
            true,
            null,
            value.Latest,
            value.Confidence,
            [.. points.Select(p => new Vo2maxPointEntry(p.Day, p.Value, p.Method, p.Smoothed, p.WindowCount))],
            value.DataUsed,
            value.Limits,
            trend.AlgorithmVersion);
    }

    private static Vo2maxEstimateEntry OmittedVo2max(string method, string reason, int algorithmVersion) =>
        new(method, "ml/kg/min", true, reason, null, null, [], [], [], algorithmVersion);

    private async Task<FtpEstimateEntry> FtpAsync(Guid userId, DateOnly to, CancellationToken ct)
    {
        // Stessa estrazione delle proposte di soglia: i record a 20 minuti, qui con l'id pubblico dell'attivita' e fino a fine di `to`.
        var since = ReadQuery.StartOf(ReadQuery.Before(to, Estimates.FtpWindowDays));
        var rows = await PowerRecordQuery.LoadAsync(db, userId, since, ReadQuery.StartOf(to).AddDays(1), ct);
        var estimate = Estimates.FtpEstimate([.. rows.Select(r => new PowerRecord(r.ActivityId, ReadQuery.DayOf(r.StartTime), r.Value))], to);
        if (estimate.IsOmitted)
        {
            return new FtpEstimateEntry(estimate.Method, "W", true, estimate.OmissionReason, null, null, null, null, null, null, null, [], [], estimate.AlgorithmVersion);
        }

        var value = estimate.Value!;
        return new FtpEstimateEntry(
            estimate.Method,
            "W",
            true,
            null,
            value.Watts,
            value.Best20MinWatts,
            value.ActivityId,
            value.Day,
            value.EffortCount,
            value.NearBestCount,
            value.Confidence,
            value.DataUsed,
            value.Limits,
            estimate.AlgorithmVersion);
    }

    private async Task<TdeeEstimateEntry> TdeeAsync(Guid userId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var values = await db.ProfileValues.AsNoTracking().Where(v => v.UserId == userId).ToListAsync(ct);
        var energy = await db.ActivityMetrics.AsNoTracking()
            .Where(m => m.UserId == userId && m.Day >= from && m.Day <= to && m.EnergyKj != null)
            .Select(m => new { m.Day, Kj = m.EnergyKj ?? 0, Method = m.EnergyMethod ?? string.Empty })
            .ToListAsync(ct);
        var perDay = energy.ToLookup(e => e.Day, e => new ActivityEnergySample(e.Kj, MethodCodes.Decode(e.Method)));

        var days = new List<TdeeDayEntry>();
        string? firstReason = null;
        var omitted = 0;
        var changeDates = values.Select(v => v.ValidFrom).Distinct().Order().ToList();
        ProfileInForce? profile = null;
        var nextChange = DateOnly.MinValue;
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            // Il profilo in vigore quel giorno (DEC-015): altezza, peso, eta' e sesso restano nel calcolo, mai nella risposta.
            // Si risolve una volta per tratto: il risultato cambia solo quando la data raggiunge un valid_from.
            if (profile is null || day >= nextChange)
            {
                profile = ProfileInForce.Resolve(values, day);
                var next = changeDates.FindIndex(d => d > day);
                nextChange = next < 0 ? DateOnly.MaxValue : changeDates[next];
            }

            var result = Estimates.DailyEnergyExpenditure(new DailyEnergyInput(
                profile.Number(ProfileKinds.Height), profile.Number(ProfileKinds.Weight), profile.AgeYearsAt(day), profile.Sex, [.. perDay[day]]));
            if (result.IsOmitted)
            {
                omitted++;
                firstReason ??= result.OmissionReason;
                continue;
            }

            var value = result.Value!;
            days.Add(new TdeeDayEntry(day, value.TotalKj, value.BasalKj, value.ActivityKj, value.Confidence, value.DataUsed, value.Limits));
        }

        return new TdeeEstimateEntry(
            Estimates.MethodDaily,
            "kJ",
            true,
            days.Count == 0 ? firstReason : null,
            omitted,
            days,
            AlgorithmInfo.Version);
    }
}
