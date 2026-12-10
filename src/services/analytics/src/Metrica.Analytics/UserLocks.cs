using Microsoft.EntityFrameworkCore;

namespace Metrica.Analytics;

/// <summary>
/// Blocco di transazione per utente (<c>pg_advisory_xact_lock</c>) che rende seriali tra loro le operazioni sulle proposte di soglia e le
/// modifiche del profilo dell'atleta: l'aggiornamento delle proposte dopo il calcolo (<see cref="ThresholdProposalUpdater"/>), la conferma e il
/// rifiuto di una proposta, le scritture e le cancellazioni dei valori del profilo, dei limiti delle zone e delle costanti di carico.
/// </summary>
/// <remarks>
/// Ordine dei blocchi (invariante dell'intero servizio): prima l'eventuale blocco per (utente, fonte) di chi calcola un'attivita', poi questo.
/// Le API non prendono mai il blocco di fonte, quindi non possono incrociarsi con il calcolo. Il blocco si rilascia da solo al commit o al
/// rollback della transazione corrente: va preso DENTRO una transazione.
/// </remarks>
internal static class UserLocks
{
    /// <summary>Prefisso della chiave (il valore e' lo stesso del blocco delle proposte da sempre: serve la stessa chiave in tutti i punti).</summary>
    private const string KeyPrefix = "analytics:proposals:";

    public static async Task AcquireAsync(AnalyticsDbContext db, Guid userId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Il blocco per utente richiede una transazione attiva: si rilascia solo alla sua fine.");
        }

        var lockKey = KeyPrefix + userId.ToString("N");
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
    }
}
