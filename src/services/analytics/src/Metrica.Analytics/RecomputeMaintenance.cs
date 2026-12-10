using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Metrica.Analytics;

/// <summary>Esito di un passaggio di <see cref="RecomputeMaintenance"/>.</summary>
/// <param name="VersionJobs">Lavori per la versione dell'algoritmo creati.</param>
/// <param name="PurgedJobs">Lavori cancellati per la scadenza della conservazione (<c>completed</c> e <c>failed</c> di versione).</param>
internal sealed record MaintenanceResult(int VersionJobs, int PurgedJobs);

/// <summary>
/// Manutenzione dei lavori di ricalcolo (REQ-022; DEC-010): crea i lavori per un aumento della versione dell'algoritmo e cancella i completati
/// vecchi. Gira all'avvio del servizio e poi ogni <see cref="RecomputeOptions.MaintenanceSeconds"/>.
/// </summary>
/// <remarks>
/// <para><b>Versione.</b> Per ogni utente che ha risultati con <c>algorithm_version</c> inferiore a quella del <see cref="IAlgorithmVersionProvider"/>
/// si crea UN lavoro <c>algorithm-version</c> su tutto lo storico, salvo che ne esista gia' uno per la stessa versione (o successiva) in coda,
/// in corso O FALLITO: un lavoro fallito resta per ispezione e blocca la creazione di un altro, cosi' un'attivita' che fallisce sempre non fa
/// ripartire il ricalcolo all'infinito (un lavoro fallito per versione e per utente). Il passaggio e' serializzato tra le istanze da un
/// blocco consultivo di transazione e rilegge l'esistenza sotto blocco: nessun lavoro doppio.</para>
/// <para><b>Conservazione.</b> I <c>completed</c> e i <c>failed</c> di ragione <c>algorithm-version</c> con <c>updated_at</c> piu' vecchio di
/// <see cref="RecomputeOptions.RetentionDays"/> giorni si cancellano: un lavoro di versione fallito resta visibile per il periodo e poi la
/// manutenzione ne crea uno nuovo (un nuovo tentativo ogni periodo). Gli altri <c>failed</c> (profilo, zone, fusi) non si cancellano mai
/// (nessun dato personale nelle righe: solo ragione, intervallo, contatori e stato).</para>
/// <para><b>Deploy a rotazione.</b> Vedi <see cref="RecomputeOptions.MaintenanceSeconds"/>: un'istanza vecchia puo' chiudere <c>completed</c> un lavoro
/// di versione nuova senza elaborare nulla; si auto-cura al giro di manutenzione successivo.</para>
/// </remarks>
internal sealed class RecomputeMaintenance(
    AnalyticsDbContext db, IAlgorithmVersionProvider versions, TimeProvider clock, IOptions<RecomputeOptions> options)
{
    public async Task<MaintenanceResult> RunAsync(CancellationToken ct)
    {
        var purged = await PurgeCompletedAsync(ct);   // prima: un lavoro di versione fallito e scaduto si sostituisce nello stesso passaggio
        var created = await EnqueueVersionJobsAsync(ct);
        return new MaintenanceResult(created, purged);
    }

    /// <summary>Crea i lavori per la versione corrente degli utenti con risultati piu' vecchi; restituisce quanti ne ha creati.</summary>
    public async Task<int> EnqueueVersionJobsAsync(CancellationToken ct)
    {
        var version = versions.Version;
        db.ChangeTracker.Clear();
        var users = await db.ActivityMetrics.AsNoTracking()
            .Where(m => m.AlgorithmVersion < version)
            .Select(m => m.UserId)
            .Distinct()
            .ToListAsync(ct);
        if (users.Count == 0)
        {
            return 0;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended('analytics:recompute-version', 0))", ct);
        var now = Microsecond(clock.GetUtcNow());
        var created = 0;
        foreach (var userId in users)
        {
            var exists = await db.RecomputeJobs.AsNoTracking().AnyAsync(
                j => j.UserId == userId && j.Reason == RecomputeReasons.AlgorithmVersion && j.AlgorithmVersion >= version
                    && (j.State == RecomputeJobStates.Queued || j.State == RecomputeJobStates.Running || j.State == RecomputeJobStates.Failed),
                ct);
            if (exists)
            {
                continue;
            }

            db.RecomputeJobs.Add(new RecomputeJob
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                Reason = RecomputeReasons.AlgorithmVersion,
                FromDate = null,
                ToDate = null,
                AlgorithmVersion = version,
                State = RecomputeJobStates.Queued,
                ProcessedCount = 0,
                CreatedAt = now,
                UpdatedAt = now,
            });
            created++;
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return created;
    }

    /// <summary>Cancella i lavori <c>completed</c> e i <c>failed</c> di versione oltre la conservazione; restituisce quanti.</summary>
    public async Task<int> PurgeCompletedAsync(CancellationToken ct)
    {
        var cutoff = Microsecond(clock.GetUtcNow()) - TimeSpan.FromDays(options.Value.RetentionDays);
        return await db.RecomputeJobs
            .Where(j => j.UpdatedAt < cutoff
                && (j.State == RecomputeJobStates.Completed
                    || (j.State == RecomputeJobStates.Failed && j.Reason == RecomputeReasons.AlgorithmVersion)))
            .ExecuteDeleteAsync(ct);
    }

    private static DateTimeOffset Microsecond(DateTimeOffset instant) =>
        new(instant.UtcTicks - (instant.UtcTicks % (TimeSpan.TicksPerMillisecond / 1000)), TimeSpan.Zero);
}
