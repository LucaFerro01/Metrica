using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Metrica.Contracts;
using Metrica.Messaging;

namespace Metrica.Activities;

/// <summary>
/// Purga le attivita' di una fonte per un <c>ActivitySourceRevoked</c> (REQ-020; AC-011; DEC-014, DEC-017): cancella le attivita'
/// dell'utente con quella fonte il cui <c>source_updated_at</c> e' nullo o non successivo alla revoca (con giri, stream e segmenti)
/// e scrive (o porta avanti) il marcatore <c>(user_id, source, revoked_at)</c>, in modo idempotente e commutativo con gli import.
/// </summary>
/// <remarks>
/// <para><b>Transazione.</b> Come <see cref="ActivityImportedHandler"/>: gira nella transazione del consumatore e senza una
/// transazione attiva lancia <see cref="InvalidOperationException"/> prima di scrivere.</para>
/// <para><b>Limite alla revoca.</b> <c>revoked_at</c> e' <c>OccurredAt</c> dell'envelope. Un import con <c>source_updated_at</c>
/// successivo (un recupero dopo il ricollegamento) NON si tocca anche se la purga arriva in ritardo: il blocco consultivo sulla
/// coppia (utente, fonte) serializza purga e import, quindi l'esito e' lo stesso in qualunque ordine. Il marcatore fa ignorare gli
/// import con <c>SourceUpdatedAt</c> non successivo (il backlog ancora da consumare) e non torna mai indietro.</para>
/// <para><b>Eventi.</b> Per ogni attivita' cancellata aggiunge all'outbox un <c>ActivityRemoved</c> (<see cref="ActivityEventPublisher"/>,
/// DEC-004) nella stessa transazione, con l'orologio di <c>activities</c> letto dopo il blocco e strettamente crescente per (utente,
/// fonte); una purga senza attivita' non pubblica nulla.</para>
/// <para><b>Costo.</b> Gli stream sono in un'ipertabella senza chiave esterna: si cancellano per <c>activity_id</c> prima delle
/// attivita' e la cancellazione visita i chunk dell'utente (limite noto, DEC-014).</para>
/// <para>Nessun log (REQ-034).</para>
/// </remarks>
public sealed class ActivitySourceRevokedHandler(ActivitiesDbContext db, ActivityEventPublisher publisher)
    : IEventHandler<ActivitySourceRevoked>
{
    /// <inheritdoc />
    public async Task HandleAsync(EventEnvelope<ActivitySourceRevoked> envelope, CancellationToken ct)
    {
        ActivitySourceEventsValidation.Validate(envelope);
        SourceEventSupport.RequireTransaction(db, nameof(ActivitySourceRevokedHandler));

        var userId = envelope.UserId;
        var source = envelope.Data.Source;
        var revokedAt = SourceEventSupport.ToStoredInstant(envelope.OccurredAt);

        await SourceEventSupport.LockSourceAsync(db, userId, source, ct);

        var purgeable = db.Activities.Where(a =>
            a.UserId == userId && a.Source == source && (a.SourceUpdatedAt == null || a.SourceUpdatedAt <= revokedAt));
        // ExternalId si legge prima di cancellare: serve agli eventi ActivityRemoved (DEC-004). Ordine fisso (id) per risultati ripetibili.
        var purged = await purgeable.OrderBy(a => a.Id).Select(a => new { a.Id, a.ExternalId }).ToArrayAsync(ct);
        if (purged.Length > 0)
        {
            var ids = purged.Select(a => a.Id).ToArray();
            await db.Database.ExecuteSqlRawAsync(
                "DELETE FROM " + StreamWriter.TableName + " WHERE activity_id = ANY(@activityIds)",
                [new NpgsqlParameter("activityIds", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = ids }],
                ct);
            await purgeable.ExecuteDeleteAsync(ct);   // giri e segmenti: ON DELETE CASCADE

            // Un ActivityRemoved per ogni attivita' cancellata, nella stessa transazione: analytics smette di contarle senza logica di fonte.
            await publisher.PublishRemovedAsync(
                userId, envelope.CorrelationId, source, [.. purged.Select(a => (a.Id, a.ExternalId))], ct);
        }

        var marker = await db.SourceRevocations.FindAsync([userId, source], ct);
        if (marker is null)
        {
            db.SourceRevocations.Add(new ActivitySourceRevocation { UserId = userId, Source = source, RevokedAt = revokedAt });
        }
        else if (marker.RevokedAt < revokedAt)
        {
            marker.RevokedAt = revokedAt;
        }

        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }
}
