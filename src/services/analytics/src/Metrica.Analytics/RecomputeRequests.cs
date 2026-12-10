namespace Metrica.Analytics;

/// <summary>
/// Richiesta di ricalcolo dello storico (REQ-021; DEC-010, DEC-015): aggiunge un lavoro <c>queued</c> a <c>recompute_jobs</c> nel contesto
/// corrente, cioe' nella STESSA transazione della modifica che lo rende necessario. L'esecuzione dei lavori e' del ricalcolo in background.
/// </summary>
/// <remarks>
/// <para><b>Intervallo.</b> <c>from_date</c> e <c>to_date</c> sono giorni UTC delle attivita' da ricalcolare, ENTRAMBI INCLUSI; <c>null</c> =
/// nessun limite da quel lato. Per un valore del profilo l'intervallo e' quello che il valore copre (DEC-015): dal suo <c>valid_from</c>
/// (da sempre se e' il primo del tipo, perche' il primo valore vale anche all'indietro) all'ULTIMO giorno prima del <c>valid_from</c> del
/// valore successivo (<c>to_date</c> = quel giorno meno uno), o senza fine se e' l'ultimo. Una cancellazione chiede l'intervallo che il
/// valore cancellato copriva. Una modifica che sposta la data non esiste come operazione unica (la chiave e' <c>(utente, tipo, data)</c>):
/// si fa cancellando il valore e scrivendone uno nuovo, e i due lavori coprono ciascuno il proprio intervallo (insieme, l'unione).</para>
/// <para><b>Ragione.</b> <c>reason</c> e' <c>profile:&lt;tipo&gt;</c> per il profilo e <c>zones:&lt;metrica&gt;</c> per i limiti delle zone. Per le
/// zone l'intervallo e' tutto lo storico (<c>null</c>/<c>null</c>) e gli sport interessati si ricavano dalla metrica (<c>hr</c>: tutti;
/// <c>power</c>: bici; <c>run_pace</c>: corsa; <c>swim_pace</c>: nuoto). Piu' modifiche ravvicinate creano piu' lavori: non si fondono.</para>
/// </remarks>
internal sealed class RecomputeRequests(AnalyticsDbContext db, IAlgorithmVersionProvider versions)
{
    public const string ProfileReasonPrefix = "profile:";

    public const string ZonesReasonPrefix = "zones:";

    public const string QueuedState = "queued";

    public void Request(Guid userId, string reason, DateOnly? from, DateOnly? to, DateTimeOffset now) =>
        db.RecomputeJobs.Add(new RecomputeJob
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Reason = reason,
            FromDate = from,
            ToDate = to,
            AlgorithmVersion = versions.Version,
            State = QueuedState,
            ProcessedCount = 0,
            CreatedAt = now,
            UpdatedAt = now,
        });

    /// <summary>
    /// Intervallo che il valore con data <paramref name="validFrom"/> copre tra i valori di un tipo (le date devono includere la sua):
    /// da sempre se e' il primo, fino al giorno prima del successivo.
    /// </summary>
    public static (DateOnly? From, DateOnly? To) CoveredBy(IEnumerable<DateOnly> allDates, DateOnly validFrom)
    {
        var sorted = allDates.Order().ToList();
        var index = sorted.IndexOf(validFrom);
        if (index < 0)
        {
            throw new InvalidOperationException("La data del valore deve far parte dell'elenco.");
        }

        DateOnly? from = index == 0 ? null : validFrom;
        DateOnly? to = index == sorted.Count - 1 ? null : sorted[index + 1].AddDays(-1);
        return (from, to);
    }
}
