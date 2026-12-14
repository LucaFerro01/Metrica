using Microsoft.EntityFrameworkCore;

namespace Metrica.Analytics;

/// <summary>
/// Calcola e conserva le metriche di un'attivita' (<c>activity_metrics</c> e <c>best_efforts</c>) e aggiorna le proposte di soglia
/// dell'utente (REQ-010, REQ-011, REQ-013, REQ-014, REQ-020; DEC-007, DEC-010, DEC-015, DEC-016).
/// </summary>
/// <remarks>
/// <para><b>Transazione e blocco (invariante per i chiamanti).</b> Non apre transazioni: lavora in quella gia' aperta dal chiamante (il
/// consumatore degli eventi, oggi; il ricalcolo in background, poi) e senza una transazione attiva lancia
/// <see cref="InvalidOperationException"/> prima di scrivere. Il chiamante deve avere gia' preso il blocco consultivo di transazione per
/// (utente, fonte) dell'attivita' (lo stesso dei gestori degli eventi): cosi' un evento, un ricalcolo e una cancellazione della stessa
/// attivita' non si sovrappongono e il calcolo parte sempre dai dati confermati piu' recenti. Il blocco di fonte non lo prende il
/// calcolatore: e' il chiamante a conoscere l'ordine dei blocchi e a tenerlo per tutta la transazione. Ordine fisso: prima il blocco
/// (utente, fonte) del chiamante, poi quello per utente (<see cref="UserLocks"/>), che il calcolatore prende SUBITO, prima di leggere
/// profilo e zone, e tiene fino al commit (lo riprende senza attese <see cref="ThresholdProposalUpdater"/> a fine calcolo); mai il blocco
/// per utente prima di quello per fonte (rischio di stallo).</para>
/// <para><b>Corsa con il profilo.</b> Le API del profilo e delle zone scrivono sotto lo stesso blocco per utente (valore e lavoro di
/// ricalcolo confermati insieme). Prendendolo prima della lettura, un calcolo vede sempre il profilo confermato piu' recente oppure fa
/// attendere la modifica fino al proprio commit: in quel caso il lavoro di ricalcolo nasce DOPO l'attivita' confermata e la rivede. Senza
/// questo ordine un calcolo col profilo vecchio, di un'attivita' non ancora visibile al ricalcolo, resterebbe col profilo vecchio per
/// sempre. Costo: i calcoli dello stesso utente su fonti diverse sono seriali e una modifica del profilo attende al piu' un calcolo in
/// corso (una sola attivita'); utenti diversi non si influenzano.</para>
/// <para><b>Sostituzione.</b> I risultati precedenti dell'attivita' (riga di metriche e record) sono tolti e riscritti per intero: un record
/// che non c'e' piu' sparisce, e rieseguire il calcolo sugli stessi dati da' lo stesso risultato (cambia solo <c>computed_at</c>).</para>
/// <para><b>Profilo.</b> I valori sono quelli in vigore alla data UTC dell'inizio dell'attivita' (DEC-015, <see cref="ProfileInForce"/>),
/// le zone sono quelle predefinite dalle soglie o i limiti sostituiti dell'utente (<c>zone_overrides</c>). Una metrica che manca di dati o
/// soglie e' omessa con il motivo, mai stimata in silenzio (REQ-013).</para>
/// <para><b>Riservatezza.</b> Profilo, stream e risultati sono dati sulla salute (REQ-009): nessun log, e le eccezioni non riportano valori.</para>
/// </remarks>
public sealed class ActivityMetricsCalculator(AnalyticsDbContext db, IAlgorithmVersionProvider versions, TimeProvider clock)
{
    /// <summary>
    /// Ricalcola l'attivita' gia' salvata (con lo stream) e poi le proposte di soglia dell'utente. Le entita' scritte non restano nel
    /// tracciamento del contesto.
    /// </summary>
    public async Task CalculateAsync(StoredActivity activity, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(activity);
        RequireTransaction();

        var userId = activity.UserId;
        await UserLocks.AcquireAsync(db, userId, ct);   // prima di leggere profilo e zone: vedi "Corsa con il profilo"
        var day = DateOnly.FromDateTime(activity.StartTime.UtcDateTime);
        var values = await db.ProfileValues.AsNoTracking().Where(v => v.UserId == userId).ToListAsync(ct);
        var overrides = (await db.ZoneOverrides.AsNoTracking().Where(z => z.UserId == userId).ToListAsync(ct))
            .ToDictionary(z => z.Metric, z => z.Boundaries, StringComparer.Ordinal);

        var now = Microsecond(clock.GetUtcNow());
        var computed = ActivityMetricsComputation.Compute(activity, ProfileInForce.Resolve(values, day), overrides, versions.Version, now);

        await db.ActivityMetrics.Where(m => m.ActivityId == activity.Id).ExecuteDeleteAsync(ct);
        await db.BestEfforts.Where(b => b.ActivityId == activity.Id).ExecuteDeleteAsync(ct);
        db.ActivityMetrics.Add(computed.Metric);
        db.BestEfforts.AddRange(computed.BestEfforts);
        await db.SaveChangesAsync(ct);
        db.Entry(computed.Metric).State = EntityState.Detached;
        foreach (var effort in computed.BestEfforts)
        {
            db.Entry(effort).State = EntityState.Detached;
        }

        await ThresholdProposalUpdater.UpdateAsync(db, userId, now, ct);
    }

    /// <summary>
    /// Come <see cref="CalculateAsync(StoredActivity, CancellationToken)"/> per l'attivita' di <c>analytics</c> con l'identificatore di
    /// riga indicato (non quello di <c>activities</c>). Restituisce <c>false</c>, senza fare nulla, se l'attivita' non esiste piu'.
    /// </summary>
    public async Task<bool> CalculateAsync(Guid analyticsActivityId, CancellationToken ct)
    {
        var activity = await db.Activities.AsNoTracking().FirstOrDefaultAsync(a => a.Id == analyticsActivityId, ct);
        if (activity is null)
        {
            return false;
        }

        await CalculateAsync(activity, ct);
        return true;
    }

    /// <summary>
    /// Riallinea le proposte di soglia dell'utente ai dati salvati (dopo una cancellazione, ad esempio): i record e le FC massime di cui
    /// una proposta in attesa si basava possono non esserci piu'.
    /// </summary>
    public Task UpdateThresholdProposalsAsync(Guid userId, CancellationToken ct)
    {
        RequireTransaction();
        return ThresholdProposalUpdater.UpdateAsync(db, userId, Microsecond(clock.GetUtcNow()), ct);
    }

    private static DateTimeOffset Microsecond(DateTimeOffset instant) =>
        new(instant.UtcTicks - (instant.UtcTicks % (TimeSpan.TicksPerMillisecond / 1000)), TimeSpan.Zero);

    private void RequireTransaction()
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                $"{nameof(ActivityMetricsCalculator)} richiede la transazione del chiamante (nessuna transazione attiva sul contesto): "
                + "senza, metriche e record sarebbero confermati uno per uno e un guasto a meta' lascerebbe risultati a meta'.");
        }
    }
}
