using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Metrica.Analytics;

/// <summary>Stati di un lavoro di ricalcolo (colonna <c>state</c> di <c>recompute_jobs</c>).</summary>
internal static class RecomputeJobStates
{
    public const string Queued = "queued";

    public const string Running = "running";

    public const string Completed = "completed";

    public const string Failed = "failed";
}

/// <summary>Ragioni dei lavori create dal ricalcolo stesso (quelle del profilo e delle zone sono in <see cref="RecomputeRequests"/>).</summary>
internal static class RecomputeReasons
{
    /// <summary>Lavoro per un aumento della versione dell'algoritmo (REQ-022): tutto lo storico dell'utente.</summary>
    public const string AlgorithmVersion = "algorithm-version";

    /// <summary>Lavoro nato dalla fusione di lavori con ragioni diverse.</summary>
    public const string Merged = "merged";
}

/// <summary>Quali attivita' un lavoro deve rivedere: l'intervallo e gli sport si ricavano dalla ragione (REQ-021).</summary>
internal static class RecomputeScope
{
    /// <summary>
    /// Sport interessati: <c>zones:power</c> solo bici, <c>zones:run_pace</c> solo corsa, <c>zones:swim_pace</c> solo nuoto; ogni altra ragione
    /// (<c>zones:hr</c>, tutti i tipi di profilo, versione, fusione) tutti gli sport (<c>null</c>). I tipi di profilo non sono ristretti
    /// per sport di proposito: una soglia puo' entrare in piu' metriche (FC di riserva, stime, carico) e rivedere un'attivita' in piu'
    /// costa meno di lasciarne una vecchia.
    /// </summary>
    public static string[]? SportsOf(string reason) => reason switch
    {
        RecomputeRequests.ZonesReasonPrefix + ZoneMetrics.Power => ["ride"],
        RecomputeRequests.ZonesReasonPrefix + ZoneMetrics.RunPace => ["run"],
        RecomputeRequests.ZonesReasonPrefix + ZoneMetrics.SwimPace => ["swim"],
        _ => null,
    };

    /// <summary>Chiave dell'insieme di sport: due lavori si fondono solo se hanno la stessa (vedi <see cref="RecomputeProcessor"/>).</summary>
    public static string KeyOf(string reason) => SportsOf(reason) is { } sports ? string.Join(',', sports) : "*";

    /// <summary>Gli intervalli (giorni inclusi, <c>null</c> = nessun limite) si sovrappongono o sono adiacenti (nessun giorno in mezzo).</summary>
    public static bool Touches(DateOnly? fromA, DateOnly? toA, DateOnly? fromB, DateOnly? toB) =>
        !GapBetween(toA, fromB) && !GapBetween(toB, fromA);

    public static DateOnly? UnionFrom(DateOnly? a, DateOnly? b) => a is null || b is null ? null : a < b ? a : b;

    public static DateOnly? UnionTo(DateOnly? a, DateOnly? b) => a is null || b is null ? null : a > b ? a : b;

    /// <summary>Tra la fine <paramref name="to"/> e l'inizio <paramref name="nextFrom"/> c'e' almeno un giorno scoperto.</summary>
    private static bool GapBetween(DateOnly? to, DateOnly? nextFrom) =>
        to is { } end && nextFrom is { } start && end.DayNumber + 1 < start.DayNumber;
}

/// <summary>Classificazione degli errori di un'attivita' del ricalcolo.</summary>
internal static class RecomputeErrors
{
    /// <summary>
    /// <c>true</c> per un guasto dell'infrastruttura (connessione, timeout, stallo o interruzione del server, risorse): non dipende
    /// dall'attivita' e si riprova piu' tardi, senza contarlo come attivita' non riuscita. Ogni altro errore (un dato che il calcolo o il
    /// database rifiutano) e' dell'attivita': si salta, si conta e il lavoro prosegue.
    /// </summary>
    public static bool IsInfrastructure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case PostgresException postgres:
                    return postgres.SqlState is { } state
                        && (state.StartsWith("08", StringComparison.Ordinal) || state.StartsWith("40", StringComparison.Ordinal)
                            || state.StartsWith("53", StringComparison.Ordinal) || state.StartsWith("57", StringComparison.Ordinal)
                            || state.StartsWith("58", StringComparison.Ordinal));
                case NpgsqlException:
                case TimeoutException:
                case IOException:
                case System.Net.Sockets.SocketException:
                    return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Guasti dell'infrastruttura consecutivi per lavoro, in memoria (singleton del processo): un guasto che si ripete SULLA STESSA attivita' non
/// deve fermare per sempre il lavoro (e con lui la coda degli altri utenti). Un'attivita' riuscita azzera il conteggio del lavoro; alla
/// <see cref="Threshold"/>-esima volta di fila la prima attivita' non fatta e' trattata come errore dell'attivita' (vedi <see cref="RecomputeProcessor"/>).
/// Il conteggio e' per istanza: con piu' istanze la soglia puo' richiedere piu' tentativi complessivi, mai meno.
/// </summary>
internal sealed class RecomputeInfrastructureFailures
{
    /// <summary>Guasti consecutivi dopo i quali l'attivita' si salta come non riuscita.</summary>
    public const int Threshold = 5;

    private readonly ConcurrentDictionary<Guid, int> _counts = new();

    /// <summary>Registra un guasto per il lavoro e restituisce i consecutivi (questo compreso).</summary>
    public int Record(Guid jobId) => _counts.AddOrUpdate(jobId, 1, (_, count) => count + 1);

    public int CountOf(Guid jobId) => _counts.TryGetValue(jobId, out var count) ? count : 0;

    public void Clear(Guid jobId) => _counts.TryRemove(jobId, out _);
}

/// <summary>Punto di aggancio per i test: chiamato dopo ogni attivita' ricalcolata e confermata. Nel servizio vero non fa nulla.</summary>
internal interface IRecomputeProbe
{
    Task AfterActivityAsync(Guid jobId, int processedInJob, CancellationToken ct);
}

internal sealed class NoRecomputeProbe : IRecomputeProbe
{
    public Task AfterActivityAsync(Guid jobId, int processedInJob, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Un lavoro preso in lease da questo processo (stato in memoria: la fonte di verita' e' la riga di <c>recompute_jobs</c>).</summary>
internal sealed class LeasedJob
{
    public required Guid Id { get; init; }

    public required Guid UserId { get; init; }

    public required string Reason { get; init; }

    public DateOnly? FromDate { get; init; }

    public DateOnly? ToDate { get; init; }

    public int AlgorithmVersion { get; init; }

    /// <summary>Creazione del lavoro: un'attivita' in ambito con risultati calcolati prima di questo istante non e' stata rivista (vedi controllo finale).</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Cursore dell'ultima attivita' passata (confermato nella stessa transazione del suo calcolo); <c>null</c> = nessuna.</summary>
    public DateTimeOffset? CursorStartTime { get; set; }

    public Guid? CursorActivityId { get; set; }

    public int Processed { get; set; }

    /// <summary>Attivita' non riuscite (errore dell'attivita', non dell'infrastruttura) in questa esecuzione: vedi <see cref="RecomputeProcessor"/>.</summary>
    public int Failed { get; set; }

    /// <summary>
    /// Valore di <c>updated_at</c> scritto dall'ultimo aggiornamento di questo processo: e' il battito del lease E il gettone di
    /// controllo (<i>fencing</i>): ogni aggiornamento del lavoro vale solo se la riga lo ha ancora, cosi' un processo che ha perso il lease
    /// (ripreso da un altro dopo la scadenza) non puo' piu' scrivere.
    /// </summary>
    public DateTimeOffset Token { get; set; }
}

internal enum BatchOutcome
{
    /// <summary>Il lavoro ha altre attivita': richiamare <see cref="RecomputeProcessor.RunBatchAsync"/>.</summary>
    Continue,

    /// <summary>Concluso senza attivita' non riuscite.</summary>
    Completed,

    /// <summary>Concluso con almeno un'attivita' non riuscita (stato <c>failed</c>).</summary>
    Failed,

    /// <summary>Il lease e' passato ad altri: questo processo non scrive piu' sul lavoro.</summary>
    LeaseLost,
}

/// <param name="Outcome">Esito del lotto.</param>
/// <param name="Processed">Attivita' ricalcolate in questo lotto.</param>
/// <param name="Skipped">Attivita' cancellate prima del blocco (saltate, il cursore avanza).</param>
/// <param name="Failed">Attivita' non riuscite in questo lotto.</param>
internal sealed record BatchResult(BatchOutcome Outcome, int Processed, int Skipped, int Failed);

/// <summary>
/// Esegue i lavori di <c>recompute_jobs</c> (REQ-021, REQ-022; DEC-002, DEC-010): lease con <c>FOR UPDATE SKIP LOCKED</c>, fusione dei lavori
/// non ancora iniziati, lotti con cursore <c>(start_time, activity_id)</c> persistito, ripresa e rilascio.
/// </summary>
/// <remarks>
/// <para><b>Granularita' delle transazioni.</b> UNA TRANSAZIONE PER ATTIVITA', non per lotto: blocco di fonte (utente, fonte) come i gestori degli
/// eventi, lettura dell'attivita' SOTTO il blocco, <see cref="ActivityMetricsCalculator.CalculateAsync(StoredActivity, CancellationToken)"/>
/// (che prende subito il blocco per utente) e aggiornamento di cursore, conteggio e battito del lavoro, confermati INSIEME: avanzamento e
/// risultati sono atomici, un arresto o un guasto a meta' non lasciano ne' un risultato senza cursore ne' un cursore senza risultato. Con
/// una transazione per lotto l'ordine dei blocchi (fonte, poi utente) sarebbe violato dal secondo blocco di fonte, preso mentre si tiene gia'
/// quello per utente (stallo con un consumatore); in alternativa i blocchi andrebbero tenuti per tutto il lotto, bloccando eventi e API per
/// tempi lunghi. Cosi' ogni blocco dura quanto il calcolo di UNA attivita' (la piu' grande, 100.000 punti, in pochi secondi), nessun
/// consumatore o API attende piu' di cosi' e le letture non prendono blocchi (READ COMMITTED). Il <b>lotto</b> resta l'unita' di
/// lettura dei candidati (una query sola), di controllo dell'interruzione e di ritorno al ciclo del servizio.</para>
/// <para><b>Lease senza colonna dedicata.</b> Prendere un lavoro = portare <c>state</c> a <c>running</c> e <c>updated_at</c> a un nuovo valore
/// (il gettone); ogni attivita' lo rinnova (battito). Un lavoro <c>running</c> con <c>updated_at</c> piu' vecchio di
/// <see cref="RecomputeOptions.LeaseSeconds"/> e' abbandonato (crash) e viene ripreso dal cursore. Il gettone e' anche il controllo di
/// concorrenza: gli aggiornamenti hanno <c>WHERE state='running' AND updated_at = gettone</c>; se non toccano la riga il lease e' perso, la
/// transazione dell'attivita' si annulla e il processo smette senza scrivere (nessun cursore che torna indietro). La scelta del lavoro usa
/// <c>FOR UPDATE SKIP LOCKED</c> e un blocco consultivo per utente (preso solo per la durata della scelta): due processi non prendono mai
/// lo stesso lavoro, ne' due lavori dello stesso utente insieme (la fusione e l'ordine per utente restano semplici). L'orologio e'
/// quello del processo (<see cref="TimeProvider"/>): con piu' istanze la scadenza tollera lo scarto tra orologi.</para>
/// <para><b>Fusione.</b> Alla presa di un lavoro NON ancora iniziato (<c>queued</c>, nessun cursore, nessuna attivita' elaborata), gli altri
/// lavori <c>queued</c> non iniziati dello stesso utente con LO STESSO INSIEME DI SPORT (<see cref="RecomputeScope.KeyOf"/>) e intervallo
/// sovrapposto o adiacente (anche per catena) sono assorbiti: l'intervallo diventa l'unione, la ragione resta se uguale altrimenti
/// diventa <c>merged</c>, le righe assorbite si cancellano. Un lavoro gia' iniziato o <c>running</c> non si fonde mai: i lavori nuovi che
/// lo coprono restano in coda e, quando partono (uno alla volta per utente, in ordine di creazione), rielaborano la loro parte con il
/// profilo allora confermato, cosi' nessun risultato resta vecchio. Una rielaborazione doppia di attivita' gia' fresche e' possibile e
/// innocua (stesso risultato, cambia solo <c>computed_at</c>); non si tenta di evitarla con gli orologi.</para>
/// <para><b>Concorrenza con eventi e API.</b> La rielaborazione non tocca <c>last_event_at</c> ne' le lapidi (lavora solo su metriche, record e
/// proposte): un evento piu' recente prevale (DEC-002) perche' il calcolatore parte dalla riga corrente sotto il blocco di fonte, e un
/// evento che arriva dopo ricalcola per conto suo. Se l'attivita' e' sparita prima del blocco si salta e il cursore avanza. Una modifica
/// del profilo concorrente e' chiusa dal blocco per utente preso all'inizio del calcolo (vedi <see cref="ActivityMetricsCalculator"/>).</para>
/// <para><b>Errori per attivita'.</b> Un errore dell'attivita' (<see cref="RecomputeErrors.IsInfrastructure"/> falso) annulla la sua transazione, si
/// conta (<see cref="LeasedJob.Failed"/>), si registra solo il TIPO dell'eccezione, il cursore avanza con un aggiornamento a parte e il lavoro
/// prosegue con le altre attivita': ognuna e' tentata UNA volta per lavoro, quindi nessun ciclo infinito. A fine lavoro lo stato e'
/// <c>failed</c> se ce n'e' stata almeno una (i lavori <c>failed</c> restano per ispezione), altrimenti <c>completed</c>. Il conteggio
/// e' in memoria (nessuna colonna): dopo un riavvio a meta' lavoro non include le non riuscite prima dell'interruzione, percio' a fine
/// scansione si ricontano nel database le attivita' in ambito senza risultato aggiornato (senza metriche o calcolate prima della creazione del
/// lavoro; per il lavoro di versione, con versione inferiore): se ce ne sono il lavoro e' <c>failed</c> (si logga solo il numero). Un guasto
/// dell'infrastruttura propaga l'eccezione: il servizio rilascia il lavoro e riprova dopo una pausa (e il lavoro, appena rilasciato, passa dietro
/// gli altri nell'ordine di presa). Se lo stesso guasto si ripete <see cref="RecomputeInfrastructureFailures.Threshold"/> volte di fila, la
/// prima attivita' non fatta e' trattata come non riuscita (cursore avanti, <see cref="LeasedJob.Failed"/> in piu'): nessuna coda bloccata per sempre.
/// Il controllo finale confronta <c>computed_at</c> con la creazione del lavoro: vale se gli orologi delle istanze sono allineati (scarti piccoli
/// rispetto alla durata di un lavoro); con orologi molto sfasati puo' segnare <c>failed</c> un lavoro riuscito (visibile, mai silenzioso).</para>
/// <para>Nessun dato sulla salute ne' identificativo di utente nei log.</para>
/// </remarks>
internal sealed class RecomputeProcessor(
    AnalyticsDbContext db,
    ActivityMetricsCalculator calculator,
    IAlgorithmVersionProvider versions,
    TimeProvider clock,
    IOptions<RecomputeOptions> options,
    RecomputeInfrastructureFailures infrastructureFailures,
    IRecomputeProbe probe,
    ILogger<RecomputeProcessor> logger)
{
    private const int ClaimCandidates = 20;

    private static readonly TimeSpan ReleaseTimeout = TimeSpan.FromSeconds(10);

    private sealed class ActivityCandidate
    {
        public Guid Id { get; set; }

        public required string Source { get; set; }

        public DateTimeOffset StartTime { get; set; }
    }

    /// <summary>
    /// Prende in lease il lavoro disponibile aggiornato da piu' tempo (in coda, o <c>running</c> con lease scaduto) il cui utente non ha un altro lavoro
    /// in corso; <c>null</c> se non ce n'e'. L'ordine e' per <c>updated_at</c> (poi creazione): un lavoro appena rilasciato per un guasto va in
    /// fondo e non resta sempre in testa davanti agli altri utenti.
    /// </summary>
    public async Task<LeasedJob?> ClaimAsync(CancellationToken ct)
    {
        var now = Microsecond(clock.GetUtcNow());
        var cutoff = now - TimeSpan.FromSeconds(options.Value.LeaseSeconds);
        db.ChangeTracker.Clear();
        var candidates = await db.RecomputeJobs.FromSql(
            $"""
            SELECT j.* FROM analytics.recompute_jobs j
            WHERE (j.state = 'queued' OR (j.state = 'running' AND j.updated_at < {cutoff}))
              AND NOT EXISTS (
                  SELECT 1 FROM analytics.recompute_jobs r
                  WHERE r.user_id = j.user_id AND r.id <> j.id AND r.state = 'running' AND r.updated_at >= {cutoff})
            """)
            .AsNoTracking()
            .OrderBy(j => j.UpdatedAt).ThenBy(j => j.CreatedAt).ThenBy(j => j.Id)
            .Take(ClaimCandidates)
            .Select(j => new { j.Id, j.UserId })
            .ToListAsync(ct);

        foreach (var candidate in candidates)
        {
            if (await TryClaimAsync(candidate.Id, candidate.UserId, now, cutoff, ct) is { } job)
            {
                return job;
            }
        }

        return null;
    }

    private async Task<LeasedJob?> TryClaimAsync(Guid id, Guid userId, DateTimeOffset now, DateTimeOffset cutoff, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.ChangeTracker.Clear();

        // Un solo "scegli e prendi" per utente alla volta: chi non ottiene il blocco passa oltre (lo sta prendendo un altro).
        var key = $"analytics:recompute-claim:{userId:N}";
        var acquired = await db.Database.SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock(hashtextextended({key}, 0)) AS \"Value\"").SingleAsync(ct);
        if (!acquired)
        {
            return null;
        }

        var row = (await db.RecomputeJobs.FromSql(
            $"""
            SELECT * FROM analytics.recompute_jobs
            WHERE id = {id} AND (state = 'queued' OR (state = 'running' AND updated_at < {cutoff}))
            FOR UPDATE SKIP LOCKED
            """)
            .AsNoTracking()
            .ToListAsync(ct)).SingleOrDefault();
        if (row is null)
        {
            return null;   // preso da un altro o non piu' disponibile
        }

        var busy = await db.RecomputeJobs.AsNoTracking()
            .AnyAsync(r => r.UserId == userId && r.Id != id && r.State == RecomputeJobStates.Running && r.UpdatedAt >= cutoff, ct);
        if (busy)
        {
            return null;
        }

        var (fromDay, toDay, reason, version) = (row.FromDate, row.ToDate, row.Reason, row.AlgorithmVersion);
        var notStarted = row.State == RecomputeJobStates.Queued && row.CursorStartTime is null && row.ProcessedCount == 0;
        if (notStarted)
        {
            (fromDay, toDay, reason, version) = await AbsorbOverlappingAsync(row, ct);
        }

        var token = Microsecond(now > row.UpdatedAt ? now : row.UpdatedAt.AddTicks(TimeSpan.TicksPerMillisecond / 1000));
        await db.Database.ExecuteSqlAsync(
            $"""
            UPDATE analytics.recompute_jobs
            SET state = 'running', updated_at = {token}, from_date = {fromDay}, to_date = {toDay}, reason = {reason}, algorithm_version = {version}
            WHERE id = {id}
            """,
            ct);
        await transaction.CommitAsync(ct);

        return new LeasedJob
        {
            Id = id,
            UserId = userId,
            Reason = reason,
            FromDate = fromDay,
            ToDate = toDay,
            AlgorithmVersion = version,
            CreatedAt = row.CreatedAt,
            CursorStartTime = row.CursorStartTime,
            CursorActivityId = row.CursorActivityId,
            Processed = row.ProcessedCount,
            Token = token,
        };
    }

    /// <summary>Assorbe i lavori in coda non iniziati dello stesso utente e insieme di sport che toccano l'intervallo (anche a catena).</summary>
    private async Task<(DateOnly? From, DateOnly? To, string Reason, int Version)> AbsorbOverlappingAsync(RecomputeJob row, CancellationToken ct)
    {
        var key = RecomputeScope.KeyOf(row.Reason);
        var pool = (await db.RecomputeJobs.AsNoTracking()
            .Where(j => j.UserId == row.UserId && j.Id != row.Id && j.State == RecomputeJobStates.Queued
                && j.CursorStartTime == null && j.ProcessedCount == 0)
            .ToListAsync(ct))
            .Where(j => RecomputeScope.KeyOf(j.Reason) == key)
            .OrderBy(j => j.CreatedAt).ThenBy(j => j.Id)
            .ToList();

        var (fromDay, toDay, reason, version) = (row.FromDate, row.ToDate, row.Reason, row.AlgorithmVersion);
        List<Guid> absorbed = [];
        bool grew;
        do
        {
            grew = false;
            foreach (var other in pool.Where(j => !absorbed.Contains(j.Id)))
            {
                if (!RecomputeScope.Touches(fromDay, toDay, other.FromDate, other.ToDate))
                {
                    continue;
                }

                (fromDay, toDay) = (RecomputeScope.UnionFrom(fromDay, other.FromDate), RecomputeScope.UnionTo(toDay, other.ToDate));
                reason = reason == other.Reason ? reason : RecomputeReasons.Merged;
                version = Math.Max(version, other.AlgorithmVersion);
                absorbed.Add(other.Id);
                grew = true;
            }
        }
        while (grew);

        if (absorbed.Count > 0)
        {
            Guid[] ids = [.. absorbed];
            await db.RecomputeJobs.Where(j => ids.Contains(j.Id) && j.State == RecomputeJobStates.Queued).ExecuteDeleteAsync(ct);
        }

        return (fromDay, toDay, reason, version);
    }

    /// <summary>
    /// Esegue un lotto del lavoro: legge le prossime attivita' dopo il cursore e le ricalcola una per volta (una transazione ciascuna). Se
    /// <paramref name="ct"/> viene annullato, il lavoro torna <c>queued</c> con cursore e avanzamento confermati fin li' e l'annullamento si propaga.
    /// </summary>
    public async Task<BatchResult> RunBatchAsync(LeasedJob job, CancellationToken ct)
    {
        try
        {
            return await RunBatchCoreAsync(job, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await ReleaseAsync(job);
            throw;
        }
    }

    private async Task<BatchResult> RunBatchCoreAsync(LeasedJob job, CancellationToken ct)
    {
        var batchSize = options.Value.BatchSize;
        var candidates = await ListCandidatesAsync(job, batchSize, ct);
        int processed = 0, skipped = 0, failed = 0;
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var calculated = false;
            try
            {
                switch (await ProcessOneAsync(job, candidate, ct))
                {
                    case ActivityStep.Calculated:
                        processed++;
                        calculated = true;
                        break;
                    case ActivityStep.Vanished:
                        skipped++;
                        break;
                    default:
                        return new BatchResult(BatchOutcome.LeaseLost, processed, skipped, failed);
                }

                infrastructureFailures.Clear(job.Id);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Un guasto dell'infrastruttura propaga (il servizio rilascia il lavoro e riprova), ma solo finche' non si e' ripetuto
                // Threshold volte di fila: oltre, l'attivita' e' trattata come non riuscita, cosi' un guasto che dipende da lei non blocca la coda.
                var infrastructure = RecomputeErrors.IsInfrastructure(exception);
                if (infrastructure && infrastructureFailures.Record(job.Id) < RecomputeInfrastructureFailures.Threshold)
                {
                    throw;
                }

                // L'errore e' dell'attivita': la sua transazione e' annullata (nessun risultato a meta'). Solo il tipo nel log: il
                // messaggio potrebbe contenere valori. Il cursore passa oltre, cosi' l'attivita' non si ritenta in questo lavoro.
                infrastructureFailures.Clear(job.Id);
                failed++;
                job.Failed++;
                logger.LogWarning(
                    "Ricalcolo: un'attivita' non e' stata ricalcolata ({ErrorType}, causa {RootCauseType}, guasto ripetuto: {Repeated}, {Failed} non riuscite nel lavoro).",
                    exception.GetType().Name, exception.GetBaseException().GetType().Name, infrastructure, job.Failed);
                if (!await AdvanceAsync(job, candidate, increment: 0, ct))
                {
                    return new BatchResult(BatchOutcome.LeaseLost, processed, skipped, failed);
                }
            }

            if (calculated)
            {
                await probe.AfterActivityAsync(job.Id, job.Processed, ct);
            }
        }

        if (candidates.Count >= batchSize)
        {
            return new BatchResult(BatchOutcome.Continue, processed, skipped, failed);
        }

        // Meno attivita' del lotto: lo scorrimento e' finito. Il conteggio delle non riuscite e' in memoria e dopo un riavvio a meta' lavoro
        // non include quelle prima dell'interruzione: si ricontano nel database le attivita' in ambito rimaste senza risultato aggiornato.
        if (job.Failed == 0)
        {
            var unfinished = await CountUnfinishedAsync(job, ct);
            if (unfinished > 0)
            {
                logger.LogWarning("Ricalcolo: a fine scansione {Unfinished} attivita' in ambito non risultano aggiornate: lavoro non riuscito.", unfinished);
                job.Failed = unfinished;
            }
        }

        var final = job.Failed > 0 ? RecomputeJobStates.Failed : RecomputeJobStates.Completed;
        var finished = await FinishAsync(job, final, ct);
        infrastructureFailures.Clear(job.Id);
        var outcome = !finished ? BatchOutcome.LeaseLost : job.Failed > 0 ? BatchOutcome.Failed : BatchOutcome.Completed;
        return new BatchResult(outcome, processed, skipped, failed);
    }

    private enum ActivityStep
    {
        Calculated,
        Vanished,
        LeaseLost,
    }

    private async Task<ActivityStep> ProcessOneAsync(LeasedJob job, ActivityCandidate candidate, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.ChangeTracker.Clear();

        // Stesso ordine dei gestori degli eventi: blocco (utente, fonte), poi (nel calcolatore) blocco per utente.
        await ActivityEventApplier.LockSourceAsync(db, job.UserId, candidate.Source, ct);
        var activity = await db.Activities.AsNoTracking().FirstOrDefaultAsync(a => a.Id == candidate.Id && a.UserId == job.UserId, ct);
        if (activity is not null)
        {
            await calculator.CalculateAsync(activity, ct);
        }

        var calculated = activity is not null;
        var increment = calculated ? 1 : 0;
        if (await WriteProgressAsync(job, candidate, increment, ct) is not { } token)
        {
            return ActivityStep.LeaseLost;   // la transazione si annulla: nessun risultato di chi non ha piu' il lease
        }

        await transaction.CommitAsync(ct);
        Advanced(job, candidate, increment, token);
        return calculated ? ActivityStep.Calculated : ActivityStep.Vanished;
    }

    private DateTimeOffset NextToken(LeasedJob job)
    {
        var now = Microsecond(clock.GetUtcNow());
        return now > job.Token ? now : job.Token.AddTicks(TimeSpan.TicksPerMillisecond / 1000);
    }

    /// <summary>
    /// Aggiorna cursore, conteggio e battito se il lease e' ancora nostro e restituisce il nuovo gettone; <c>null</c> se il lease e' perso.
    /// Va chiamato dentro la transazione dell'attivita'; il gettone si adotta (<see cref="Advanced"/>) solo dopo il commit.
    /// </summary>
    private async Task<DateTimeOffset?> WriteProgressAsync(LeasedJob job, ActivityCandidate candidate, int increment, CancellationToken ct)
    {
        var token = NextToken(job);
        var rows = await db.Database.ExecuteSqlAsync(
            $"""
            UPDATE analytics.recompute_jobs
            SET cursor_start_time = {candidate.StartTime}, cursor_activity_id = {candidate.Id},
                processed_count = processed_count + {increment}, updated_at = {token}
            WHERE id = {job.Id} AND state = 'running' AND updated_at = {job.Token}
            """,
            ct);
        return rows == 1 ? token : null;
    }

    private static void Advanced(LeasedJob job, ActivityCandidate candidate, int increment, DateTimeOffset token)
    {
        job.Token = token;
        job.CursorStartTime = candidate.StartTime;
        job.CursorActivityId = candidate.Id;
        job.Processed += increment;
    }

    /// <summary>Come <see cref="WriteProgressAsync"/> in una transazione propria (attivita' non riuscita: il cursore passa oltre).</summary>
    private async Task<bool> AdvanceAsync(LeasedJob job, ActivityCandidate candidate, int increment, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.ChangeTracker.Clear();
        if (await WriteProgressAsync(job, candidate, increment, ct) is not { } token)
        {
            return false;
        }

        await transaction.CommitAsync(ct);
        Advanced(job, candidate, increment, token);
        return true;
    }

    private async Task<bool> FinishAsync(LeasedJob job, string state, CancellationToken ct)
    {
        var token = NextToken(job);
        var rows = await db.Database.ExecuteSqlAsync(
            $"UPDATE analytics.recompute_jobs SET state = {state}, updated_at = {token} WHERE id = {job.Id} AND state = 'running' AND updated_at = {job.Token}",
            ct);
        if (rows == 1)
        {
            job.Token = token;
        }

        return rows == 1;
    }

    /// <summary>
    /// Rimette in coda un lavoro (arresto ordinato): cursore e conteggio restano quelli confermati. Non usa il token annullato: ha un tempo
    /// massimo proprio; se fallisce, la scadenza del lease lo riporta comunque in gioco.
    /// </summary>
    public async Task ReleaseAsync(LeasedJob job)
    {
        try
        {
            using var timeout = new CancellationTokenSource(ReleaseTimeout);
            db.ChangeTracker.Clear();
            var token = NextToken(job);
            await db.Database.ExecuteSqlAsync(
                $"UPDATE analytics.recompute_jobs SET state = 'queued', updated_at = {token} WHERE id = {job.Id} AND state = 'running' AND updated_at = {job.Token}",
                timeout.Token);
        }
        catch (Exception exception)
        {
            logger.LogWarning("Ricalcolo: lavoro non rilasciato ({ErrorType}, causa {RootCauseType}), riprendera' alla scadenza del lease.",
                exception.GetType().Name, exception.GetBaseException().GetType().Name);
        }
    }

    private async Task<List<ActivityCandidate>> ListCandidatesAsync(LeasedJob job, int batchSize, CancellationToken ct)
    {
        var hasFrom = job.FromDate is not null;
        var fromTime = hasFrom ? new DateTimeOffset(job.FromDate!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : DateTimeOffset.UnixEpoch;
        var hasTo = job.ToDate is not null;
        var toExclusive = hasTo ? new DateTimeOffset(job.ToDate!.Value.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : DateTimeOffset.UnixEpoch;
        var sports = RecomputeScope.SportsOf(job.Reason);
        var hasCursor = job.CursorStartTime is not null && job.CursorActivityId is not null;
        var cursorTime = job.CursorStartTime ?? DateTimeOffset.UnixEpoch;
        var cursorId = job.CursorActivityId ?? Guid.Empty;

        // Il lavoro per la versione rivede solo chi non ha ancora la versione corrente (ripartenza e consumatori concorrenti).
        var onlyOutdated = job.Reason == RecomputeReasons.AlgorithmVersion;
        var currentVersion = versions.Version;
        var restrictSports = sports is not null;
        string[] sportList = sports ?? [];

        db.ChangeTracker.Clear();
        return await db.Database.SqlQuery<ActivityCandidate>(
            $"""
            SELECT a.id, a.source, a.start_time
            FROM analytics.activities a
            LEFT JOIN analytics.activity_metrics m ON m.activity_id = a.id
            WHERE a.user_id = {job.UserId}
              AND (NOT {hasFrom} OR a.start_time >= {fromTime})
              AND (NOT {hasTo} OR a.start_time < {toExclusive})
              AND (NOT {restrictSports} OR a.sport = ANY({sportList}))
              AND (NOT {hasCursor} OR (a.start_time, a.id) > ({cursorTime}, {cursorId}))
              AND (NOT {onlyOutdated} OR m.algorithm_version IS NULL OR m.algorithm_version < {currentVersion})
            ORDER BY a.start_time, a.id
            LIMIT {batchSize}
            """).ToListAsync(ct);
    }

    /// <summary>
    /// Attivita' nell'ambito del lavoro (stessi filtri di <see cref="ListCandidatesAsync"/>, senza cursore) senza un risultato aggiornato dal
    /// lavoro: senza metriche, o calcolate prima della creazione del lavoro; per il lavoro di versione, con versione inferiore alla corrente.
    /// </summary>
    private async Task<int> CountUnfinishedAsync(LeasedJob job, CancellationToken ct)
    {
        var hasFrom = job.FromDate is not null;
        var fromTime = hasFrom ? new DateTimeOffset(job.FromDate!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : DateTimeOffset.UnixEpoch;
        var hasTo = job.ToDate is not null;
        var toExclusive = hasTo ? new DateTimeOffset(job.ToDate!.Value.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : DateTimeOffset.UnixEpoch;
        var sports = RecomputeScope.SportsOf(job.Reason);
        var restrictSports = sports is not null;
        string[] sportList = sports ?? [];
        var byVersion = job.Reason == RecomputeReasons.AlgorithmVersion;
        var currentVersion = versions.Version;
        var createdAt = job.CreatedAt;

        db.ChangeTracker.Clear();
        return await db.Database.SqlQuery<int>(
            $"""
            SELECT count(*)::int AS "Value"
            FROM analytics.activities a
            LEFT JOIN analytics.activity_metrics m ON m.activity_id = a.id
            WHERE a.user_id = {job.UserId}
              AND (NOT {hasFrom} OR a.start_time >= {fromTime})
              AND (NOT {hasTo} OR a.start_time < {toExclusive})
              AND (NOT {restrictSports} OR a.sport = ANY({sportList}))
              AND (m.activity_id IS NULL
                   OR ({byVersion} AND m.algorithm_version < {currentVersion})
                   OR (NOT {byVersion} AND m.computed_at < {createdAt}))
            """).SingleAsync(ct);
    }

    private static DateTimeOffset Microsecond(DateTimeOffset instant) =>
        new(instant.UtcTicks - (instant.UtcTicks % (TimeSpan.TicksPerMillisecond / 1000)), TimeSpan.Zero);
}
