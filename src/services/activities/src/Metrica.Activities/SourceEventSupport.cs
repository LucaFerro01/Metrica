using Microsoft.EntityFrameworkCore;

namespace Metrica.Activities;

/// <summary>
/// Parti comuni ai gestori che toccano le attivita' di una fonte di un utente: <c>ActivityImported</c>,
/// <c>ActivityDeleted</c> e <c>ActivitySourceRevoked</c> (DEC-005, DEC-014, DEC-017).
/// </summary>
internal static class SourceEventSupport
{
    /// <summary>
    /// Serializza i gestori sulla stessa coppia (utente, fonte) con un blocco consultivo di TRANSAZIONE di PostgreSQL, rilasciato
    /// da solo al commit o al rollback. I tre eventi arrivano da consumatori diversi, quindi possono girare insieme: senza il
    /// blocco un import potrebbe leggere "nessuna lapide" prima del commit di una cancellazione, e salvare un'attivita' gia'
    /// cancellata (o una purga potrebbe non vedere un import non ancora confermato). Con il blocco l'esito non dipende dall'ordine
    /// di esecuzione: il secondo gestore parte quando il primo ha confermato e ne legge gli effetti.
    /// </summary>
    /// <remarks>La chiave e' un testo (utente in forma "N" a lunghezza fissa e fonte): nessuna ambiguita' tra coppie diverse.</remarks>
    public static async Task LockSourceAsync(ActivitiesDbContext db, Guid userId, string source, CancellationToken ct)
    {
        var key = $"activities:{userId:N}:{source}";
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
    }

    /// <summary>
    /// Istante UTC alla risoluzione di <c>timestamptz</c> (il microsecondo, per troncamento): confrontare istanti con 100 ns di
    /// risoluzione con valori gia' salvati darebbe un "piu' recente" spurio per lo stesso messaggio riconsegnato. Si usa PRIMA
    /// di confrontare e di scrivere.
    /// </summary>
    public static DateTimeOffset ToStoredInstant(DateTimeOffset instant)
    {
        var ticks = instant.UtcTicks;
        return new DateTimeOffset(ticks - (ticks % (TimeSpan.TicksPerMillisecond / 1000)), TimeSpan.Zero);
    }

    /// <summary>Lancia <see cref="InvalidOperationException"/> senza una transazione attiva sul contesto (vedi i gestori).</summary>
    public static void RequireTransaction(ActivitiesDbContext db, string handler)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                $"{handler} richiede la transazione del consumatore (nessuna transazione attiva sul contesto): "
                + "senza, le scritture sarebbero confermate una per una e un guasto a meta' lascerebbe dati a meta'.");
        }
    }
}
