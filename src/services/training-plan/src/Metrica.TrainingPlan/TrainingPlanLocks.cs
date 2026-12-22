using Microsoft.EntityFrameworkCore;

namespace Metrica.TrainingPlan;

/// <summary>
/// Blocchi consultivi di TRANSAZIONE di PostgreSQL del servizio (<c>pg_advisory_xact_lock</c>), rilasciati da soli al commit o al rollback.
/// Le chiavi sono testi con prefisso <c>training_plan:</c> (nessuna collisione con altri servizi) e l'utente in forma "N" a lunghezza fissa.
/// </summary>
/// <remarks>
/// <para><b>ORDINE DI ACQUISIZIONE (uno solo, mai invertito).</b> Sorgente (utente, fonte) &lt; calendario (utente) &lt; riga del piano
/// (<c>FOR UPDATE</c>) &lt; righe di voci, abbinamenti e fatti. Un percorso prende solo un SOTTOINSIEME in questo ordine:</para>
/// <list type="bullet">
/// <item>consumatore degli eventi: sorgente, poi (nel matching) calendario; non prende mai la riga di un piano. Le righe dei FATTI le scrive dopo il blocco della sorgente ma PRIMA
/// di quello del calendario (l'ordine «righe di fatti per ultime» vale per i percorsi che le leggono o le scrivono dopo il calendario): e' sicuro perche' nessun percorso che tiene
/// il blocco del calendario aspetta la scrittura di una riga di fatti del consumatore (i fatti sono solo letti, senza blocco di riga) e il consumatore non ha ancora preso il calendario;</item>
/// <item>scritture del calendario, cancellazione di un piano e matching manuale (T28, <see cref="MatchApiService"/>: blocco del calendario PRIMA del controllo di <c>If-Match</c>, poi
/// <see cref="MatchingService"/> con la transazione e il blocco gia' presi): calendario, poi eventualmente la riga del piano;</item>
/// <item><c>apply</c> di un piano: calendario, poi la riga del piano.</item>
/// </list>
/// <para>Nessun percorso che tiene il blocco del calendario chiede quello di una sorgente, quindi non esistono cicli. Il blocco del calendario
/// serializza per utente tutte le scritture di voci e di abbinamenti (il matching e' una funzione dello stato di tutto l'utente).</para>
/// </remarks>
internal static class TrainingPlanLocks
{
    /// <summary>Blocco per utente delle scritture di voci e abbinamenti (stessa chiave che il calendario usa per il limite delle voci).</summary>
    public static Task CalendarAsync(TrainingPlanDbContext db, Guid userId, CancellationToken ct)
    {
        var key = "training_plan:calendar:" + userId.ToString("N");
        return db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
    }

    /// <summary>Blocco per (utente, fonte) dei gestori degli eventi: serializza i tre consumatori sulla stessa chiave stabile.</summary>
    public static Task SourceAsync(TrainingPlanDbContext db, Guid userId, string source, CancellationToken ct)
    {
        var key = $"training_plan:source:{userId:N}:{source}";
        return db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
    }
}
