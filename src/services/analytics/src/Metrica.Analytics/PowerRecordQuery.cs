using Microsoft.EntityFrameworkCore;
using Metrica.Analytics.Formulas;

namespace Metrica.Analytics;

/// <summary>Record di potenza a 20 minuti di un'attivita': id in <c>analytics</c>, id in <c>activities</c>, inizio e watt.</summary>
internal sealed record PowerRecordRow(Guid Id, Guid ActivityId, DateTimeOffset StartTime, double Value);

/// <summary>
/// Estrazione dei record <c>power</c>/<c>20min</c> di un utente con l'inizio dell'attivita': la base della stima della FTP, sia per le proposte
/// di soglia (<see cref="ThresholdProposalUpdater"/>) sia per <c>GET /estimates</c>. La libreria filtra poi con precisione la finestra di
/// 90 giorni; qui si limita soltanto la lettura. Solo righe dell'utente indicato; mai gli stream.
/// </summary>
internal static class PowerRecordQuery
{
    /// <summary>Record con l'attivita' iniziata da <paramref name="since"/> (incluso) fino a <paramref name="until"/> (escluso, se indicato).</summary>
    public static Task<List<PowerRecordRow>> LoadAsync(AnalyticsDbContext db, Guid userId, DateTimeOffset since, DateTimeOffset? until, CancellationToken ct)
    {
        var query =
            from b in db.BestEfforts.AsNoTracking()
            join a in db.Activities.AsNoTracking() on b.ActivityId equals a.Id
            where b.UserId == userId && a.UserId == userId && b.Kind == RecordKinds.Power && b.WindowKey == "20min" && a.StartTime >= since
            select new { a.Id, a.ActivityId, a.StartTime, b.Value };
        if (until is { } end)
        {
            query = query.Where(r => r.StartTime < end);
        }

        return query.Select(r => new PowerRecordRow(r.Id, r.ActivityId, r.StartTime, r.Value)).ToListAsync(ct);
    }
}
