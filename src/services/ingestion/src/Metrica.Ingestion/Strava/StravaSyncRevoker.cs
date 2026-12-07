using Microsoft.EntityFrameworkCore;
using Metrica.Contracts;
using Metrica.Ingestion.Jobs;
using Metrica.Messaging;

namespace Metrica.Ingestion.Strava;

/// <summary>Esito di <see cref="StravaSyncRevoker.RevokeAsync"/>.</summary>
public enum RevokeOutcome
{
    /// <summary>Revoca applicata: lavori annullati, stato <c>revoked</c>, stato per attivita' cancellato, evento di purga in outbox (se non gia' presente).</summary>
    Revoked,

    /// <summary>L'evento di scollegamento non e' piu' recente dell'ultimo evento di collegamento applicato (DEC-018): nessun effetto.</summary>
    Stale,
}

/// <summary>Esito di una revoca: <paramref name="Published"/> e' vero se questa chiamata ha scritto <c>ActivitySourceRevoked</c> in outbox.</summary>
public sealed record RevokeResult(RevokeOutcome Outcome, bool Published);

/// <summary>
/// Revoca della sincronizzazione Strava di un utente (T11, REQ-020, DEC-014, DEC-017, DEC-018), funzione condivisa fra il consumatore di
/// <c>ConnectionRevoked</c> e il webhook (<c>athlete</c> con <c>authorized=false</c>, T12). Nella stessa transazione: lock di riga di
/// <c>strava_sync_state</c> (PRIMA di toccare <c>sync_jobs</c>, come <c>IJobLifecycle.BeforeFinishAsync</c> e <c>StravaSyncStarter</c>: ordine opposto
/// darebbe un deadlock), annullamento dei lavori <c>queued</c>/<c>running</c> dell'utente, stato <c>revoked</c>, cancellazione di
/// <c>strava_activity_state</c> e <c>ActivitySourceRevoked</c> in outbox con <c>EnvelopeIds.ForRevocation(utente, strava, triggerId)</c>
/// e <c>AddIfAbsent</c> (idempotente).
/// </summary>
/// <remarks>
/// <para><b>Ordine degli eventi.</b> Con <c>connectionEventAt</c> (<c>OccurredAt</c> di <c>ConnectionRevoked</c>) la revoca vale solo se piu' recente
/// di <c>last_connection_event_at</c>, confrontato con la precisione di <c>timestamptz</c>; poi lo porta avanti. Senza (webhook) vale sempre e non
/// tocca <c>last_connection_event_at</c>. La riga di stato mancante si crea con la stessa regola degli altri (<c>not_started</c>, epoca Unix) e
/// diventa subito <c>revoked</c>: un <c>ConnectionLinked</c> piu' vecchio arrivato dopo e' ignorato.</para>
/// <para><b>Istante della purga.</b> <c>OccurredAt</c> di <c>ActivitySourceRevoked</c> e' l'orologio di <c>ingestion</c> a lock preso (DEC-017: un solo
/// orologio ordina recuperi, cancellazioni e revoche), non quello dell'evento di <c>identity</c>: ogni import pubblicato prima ha
/// <c>SourceUpdatedAt</c> precedente (un <c>activity_fetch</c> non pubblica sotto revoca: stesso lock) e viene purgato; il nuovo recupero dopo il
/// ricollegamento parte dopo ed e' accettato.</para>
/// <para>Se il chiamante ha una transazione aperta sul contesto (consumatore con inbox) la revoca ne fa parte e il commit e' suo; altrimenti usa una propria.
/// Nessun log (REQ-034).</para>
/// </remarks>
public sealed class StravaSyncRevoker(IngestionDbContext db, SyncJobQueue queue, IOutbox outbox, TimeProvider clock)
{
    /// <param name="userId">Utente.</param>
    /// <param name="triggerId">Identificativo dell'evento che causa la revoca: <c>Id</c> dell'envelope di <c>ConnectionRevoked</c> o id dell'evento del webhook.</param>
    /// <param name="connectionEventAt">Istante dell'evento di scollegamento, se la revoca e' soggetta all'ordine degli eventi di collegamento; <c>null</c> per il webhook.</param>
    /// <param name="correlationId">Correlazione dell'evento pubblicato.</param>
    /// <param name="cancellationToken">Annullamento.</param>
    public async Task<RevokeResult> RevokeAsync(
        Guid userId, string triggerId, DateTimeOffset? connectionEventAt, Guid correlationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(triggerId);

        var own = db.Database.CurrentTransaction is null;
        await using var transaction = own ? await db.Database.BeginTransactionAsync(cancellationToken) : null;

        var state = await ActivityJobSupport.LockSyncStateAsync(db, userId, clock.GetUtcNow(), cancellationToken);   // questo istante serve solo alla riga eventualmente creata
        var now = clock.GetUtcNow();   // letto A LOCK PRESO: e' l'istante della revoca (UpdatedAt e OccurredAt dell'evento di purga)
        var eventAt = connectionEventAt is { } at ? StoredInstants.Truncate(at) : (DateTimeOffset?)null;

        RevokeResult result;
        if (eventAt is { } instant && instant <= state.LastConnectionEventAt)
        {
            result = new RevokeResult(RevokeOutcome.Stale, false);
        }
        else
        {
            var lastEvent = eventAt is { } newer && newer > state.LastConnectionEventAt ? newer : state.LastConnectionEventAt;

            await queue.CancelForUserAsync(userId, cancellationToken);
            await db.StravaSyncStates.Where(s => s.UserId == userId).ExecuteUpdateAsync(
                s => s.SetProperty(x => x.Status, StravaSyncStatus.Revoked)
                    .SetProperty(x => x.ErrorCode, (string?)null)
                    .SetProperty(x => x.LastConnectionEventAt, lastEvent)
                    .SetProperty(x => x.UpdatedAt, now),
                cancellationToken);
            await db.StravaActivityStates.Where(s => s.UserId == userId).ExecuteDeleteAsync(cancellationToken);

            var envelope = new EventEnvelope<ActivitySourceRevoked>(
                EnvelopeIds.ForRevocation(userId, ActivityMapper.Source, triggerId),
                EventNames.ActivitySourceRevoked,
                Version: 1,
                now,
                userId,
                correlationId,
                new ActivitySourceRevoked(ActivityMapper.Source));
            var published = await outbox.AddIfAbsentAsync(db, EventNames.ActivitySourceRevokedSubject, envelope, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            result = new RevokeResult(RevokeOutcome.Revoked, published);
        }

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);   // anche senza effetti: conserva la riga creata dal lock
        }

        return result;
    }
}
