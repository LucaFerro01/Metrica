using Microsoft.EntityFrameworkCore;
using Npgsql;
using Metrica.Contracts;
using Metrica.Messaging;

namespace Metrica.Activities;

/// <summary>
/// Cancella un'attivita' per un <c>ActivityDeleted</c> (REQ-020, REQ-021; AC-004; DEC-005, DEC-017): toglie attivita', giri,
/// stream e segmenti e scrive (o porta avanti) la lapide <c>(user_id, source, external_id, deleted_at)</c>, in modo idempotente e
/// commutativo con la creazione.
/// </summary>
/// <remarks>
/// <para><b>Transazione.</b> Come <see cref="ActivityImportedHandler"/>: gira nella transazione del consumatore, non apre transazioni
/// proprie e senza una transazione attiva lancia <see cref="InvalidOperationException"/> prima di scrivere.</para>
/// <para><b>Ordine.</b> 1) validazione (<see cref="ActivitySourceEventsValidation"/>) prima di toccare il database; 2) blocco
/// consultivo di transazione sulla coppia (utente, fonte) (<see cref="SourceEventSupport.LockSourceAsync"/>): serializza il gestore con
/// gli import e le purghe della stessa fonte; 3) stream (ipertabella, senza chiave esterna) e attivita' (giri e segmenti seguono per
/// <c>ON DELETE CASCADE</c>); 4) lapide con <c>deleted_at</c> = <c>OccurredAt</c> dell'envelope. La cancellazione di un'attivita'
/// inesistente scrive solo la lapide (e non pubblica nulla); per un'attivita' cancellata aggiunge all'outbox un <c>ActivityRemoved</c>
/// (<see cref="ActivityEventPublisher"/>) con l'orologio di <c>activities</c> letto dopo il blocco, strettamente successivo
/// agli eventi gia' pubblicati per (utente, fonte) anche se l'istante di <c>ingestion</c> e' anteriore. Una cancellazione ripetuta non cambia nulla; una consegnata in ritardo non fa tornare indietro la
/// lapide (resta l'istante piu' recente), cosi' il risultato non dipende dall'ordine di arrivo.</para>
/// <para><b>Dati.</b> <c>user_id</c> e' SEMPRE <c>envelope.UserId</c>; la cancellazione non tocca altre fonti, altri id esterni, altri
/// utenti. Istanti alla risoluzione di <c>timestamptz</c> (<see cref="SourceEventSupport.ToStoredInstant"/>).</para>
/// <para>Nessun log (REQ-034).</para>
/// </remarks>
public sealed class ActivityDeletedHandler(ActivitiesDbContext db, ActivityEventPublisher publisher) : IEventHandler<ActivityDeleted>
{
    /// <inheritdoc />
    public async Task HandleAsync(EventEnvelope<ActivityDeleted> envelope, CancellationToken ct)
    {
        ActivitySourceEventsValidation.Validate(envelope);
        SourceEventSupport.RequireTransaction(db, nameof(ActivityDeletedHandler));

        var userId = envelope.UserId;
        var source = envelope.Data.Source;
        var externalId = envelope.Data.ExternalId;
        var deletedAt = SourceEventSupport.ToStoredInstant(envelope.OccurredAt);

        await SourceEventSupport.LockSourceAsync(db, userId, source, ct);

        // ExternalId si legge prima di cancellare: serve all'evento ActivityRemoved (DEC-004).
        var removed = await db.Activities
            .Where(a => a.UserId == userId && a.Source == source && a.ExternalId == externalId)
            .Select(a => new { a.Id, a.ExternalId })
            .FirstOrDefaultAsync(ct);
        if (removed is not null)
        {
            var id = removed.Id;
            await db.Database.ExecuteSqlRawAsync(
                "DELETE FROM " + StreamWriter.TableName + " WHERE activity_id = @activityId",
                [new NpgsqlParameter("activityId", id)],
                ct);
            await db.Activities.Where(a => a.Id == id).ExecuteDeleteAsync(ct);   // giri e segmenti: ON DELETE CASCADE

            // Un ActivityRemoved per l'attivita' cancellata, nella stessa transazione; nulla se non c'era (solo la lapide).
            await publisher.PublishRemovedAsync(userId, envelope.CorrelationId, source, [(id, removed.ExternalId)], ct);
        }

        var tombstone = await db.Tombstones.FindAsync([userId, source, externalId], ct);
        if (tombstone is null)
        {
            db.Tombstones.Add(new ActivityTombstone { UserId = userId, Source = source, ExternalId = externalId, DeletedAt = deletedAt });
        }
        else if (tombstone.DeletedAt < deletedAt)
        {
            tombstone.DeletedAt = deletedAt;
        }

        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }
}
