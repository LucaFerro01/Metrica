using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Metrica.Activities;

/// <summary>Esito di un lotto di <see cref="RepublishRunner"/>.</summary>
/// <param name="Published">Eventi aggiunti all'outbox nel lotto.</param>
/// <param name="SkippedDeleted">Attivita' cancellate prima del blocco della coppia: saltate, il cursore avanza.</param>
/// <param name="SkippedLongSource">Attivita' con <c>source</c> oltre il limite, saltate (contate solo nel lotto che conclude il giro).</param>
/// <param name="PayloadBytes">Somma dei payload degli eventi del lotto.</param>
/// <param name="Completed">Il giro e' concluso (o gia' concluso): non resta altro da fare.</param>
public sealed record RepublishBatchResult(int Published, int SkippedDeleted, int SkippedLongSource, long PayloadBytes, bool Completed);

/// <summary>
/// Un lotto della ripubblicazione dello storico (REQ-004; DEC-005): in UNA transazione prende il blocco del lavoro, legge lo stato
/// (<c>republish_state</c>, riga unica creata qui), scorre le attivita' ordinate per <c>(user_id, id)</c> dopo il cursore e, per ciascuna,
/// prende <see cref="SourceEventSupport.LockSourceAsync"/>, la rilegge, aggiunge un <c>ActivityStored</c> all'outbox
/// (<see cref="ActivityEventPublisher.PublishRepublishedAsync"/>) e avanza il cursore; conferma tutto insieme. Il lotto termina a
/// <see cref="RepublishOptions.BatchSize"/> attivita' o quando la somma dei payload supera <see cref="RepublishOptions.MaxBatchBytes"/>
/// (sempre almeno una attivita').
/// </summary>
/// <remarks>
/// <para><b>Blocchi.</b> Prima il blocco consultivo di transazione del lavoro (un solo ripubblicatore alla volta, anche con piu' istanze:
/// il secondo rilegge lo stato aggiornato), poi, uno alla volta e fino al commit, quelli delle coppie (utente, fonte). I gestori degli
/// eventi prendono un solo blocco di coppia e mai quello del lavoro: nessun ciclo possibile. Una coppia resta bloccata fino al commit del
/// lotto, quindi i gestori di quella coppia attendono al piu' la durata di un lotto.</para>
/// <para><b>Cancellazioni.</b> L'elenco dei candidati si legge prima dei blocchi; sotto il blocco l'attivita' si rilegge e, se non c'e' piu',
/// si salta e il cursore avanza (l'<c>ActivityRemoved</c> l'ha gia' pubblicato chi l'ha cancellata).</para>
/// <para><b>Fonte lunga.</b> Le righe con <c>source</c> oltre <see cref="ActivitiesDbContext.MaxSourceLength"/> (anteriori al limite sulle
/// fonti) non possono avere una riga in <c>event_clock</c>: si escludono dallo scorrimento e si contano a fine giro (log senza valori).</para>
/// <para><b>Costo.</b> Nessun indice su <c>(user_id, id)</c> (nessuna migrazione): ogni lotto ordina la tabella delle attivita'. Accettabile per
/// un lavoro una tantum; non e' pensato per girare di continuo.</para>
/// <para>Nessun dato sensibile nei log.</para>
/// </remarks>
public sealed class RepublishRunner(
    ActivitiesDbContext db,
    ActivityEventPublisher publisher,
    TimeProvider clock,
    IOptions<RepublishOptions> options,
    ILogger<RepublishRunner> logger)
{
    private const string RunningStatus = "running";

    /// <summary>Stato di un giro concluso.</summary>
    public const string CompletedStatus = "completed";

    /// <summary>Esegue un lotto e restituisce l'esito. Se il giro e' gia' concluso non scrive nulla.</summary>
    public async Task<RepublishBatchResult> RunBatchAsync(CancellationToken ct)
    {
        var settings = options.Value;
        var round = settings.Round;

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.ChangeTracker.Clear();
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended('activities:republish', 0))", ct);

        var now = SourceEventSupport.ToStoredInstant(clock.GetUtcNow());
        var state = await db.RepublishStates.FindAsync([RepublishState.SingleRowId], ct);
        if (state is null)
        {
            state = new RepublishState { Id = RepublishState.SingleRowId, Round = round, Status = RunningStatus, UpdatedAt = now };
            db.RepublishStates.Add(state);
        }
        else if (state.Round != round)
        {
            state.Round = round;
            state.Status = RunningStatus;
            state.LastUserId = null;
            state.LastActivityId = null;
        }
        else if (state.Status == CompletedStatus)
        {
            await transaction.CommitAsync(ct);
            return new RepublishBatchResult(0, 0, 0, 0, Completed: true);
        }

        var candidates = await ReadCandidatesAsync(state, settings.BatchSize, ct);
        int published = 0, skipped = 0, processed = 0;
        long bytes = 0;
        var correlationId = Guid.NewGuid();
        foreach (var candidate in candidates)
        {
            await SourceEventSupport.LockSourceAsync(db, candidate.UserId, candidate.Source, ct);
            var payload = await publisher.PublishRepublishedAsync(candidate.UserId, candidate.Source, candidate.Id, round, correlationId, ct);
            if (payload is null)
            {
                skipped++;
            }
            else
            {
                published++;
                bytes += payload.Value;
            }

            state.LastUserId = candidate.UserId;
            state.LastActivityId = candidate.Id;
            processed++;
            if (bytes > settings.MaxBatchBytes)
            {
                break;   // almeno una attivita' per lotto: il controllo segue la pubblicazione
            }
        }

        var completed = processed == candidates.Count && candidates.Count < settings.BatchSize;
        var skippedLongSource = 0;
        if (completed)
        {
            state.Status = CompletedStatus;
            skippedLongSource = await db.Activities.AsNoTracking().CountAsync(a => a.Source.Length > ActivitiesDbContext.MaxSourceLength, ct);
        }

        state.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();

        if (completed && skippedLongSource > 0)
        {
            logger.LogWarning(
                "Ripubblicazione, giro {Round}: {Count} attivita' saltate perche' la fonte supera {Max} caratteri.",
                round, skippedLongSource, ActivitiesDbContext.MaxSourceLength);
        }

        return new RepublishBatchResult(published, skipped, skippedLongSource, bytes, completed);
    }

    private async Task<List<Candidate>> ReadCandidatesAsync(RepublishState state, int batchSize, CancellationToken ct)
    {
        var query = state.LastUserId is { } userId && state.LastActivityId is { } activityId
            ? db.Activities.FromSql($"SELECT * FROM activities.activities WHERE (user_id, id) > ({userId}, {activityId})")
            : db.Activities;

        return await query
            .AsNoTracking()
            .Where(a => a.Source.Length <= ActivitiesDbContext.MaxSourceLength)
            .OrderBy(a => a.UserId).ThenBy(a => a.Id)
            .Take(batchSize)
            .Select(a => new Candidate(a.Id, a.UserId, a.Source))
            .ToListAsync(ct);
    }

    private sealed record Candidate(Guid Id, Guid UserId, string Source);
}
