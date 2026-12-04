using Metrica.Ingestion.Jobs;
using Metrica.Messaging;

namespace Metrica.Ingestion.Strava;

/// <summary>
/// Gestore del lavoro <c>activity_delete</c> (T09; REQ-009; DEC-017): pubblica <c>ActivityDeleted</c> con
/// <c>EnvelopeIds.ForDeletion(utente, strava, id, occurredAt)</c>, dove <c>occurredAt</c> e' nel payload fissato alla creazione del lavoro (un retry
/// dopo il commit ricalcola lo stesso id e <c>AddIfAbsent</c> non duplica la riga), e cancella la riga di <c>strava_activity_state</c>. Idempotente.
/// Pubblica anche se l'attivita' non ha uno stato (l'evento e' idempotente in <c>activities</c>); non pubblica se l'utente e' revocato (<c>Cancelled</c>).
/// Esiti: <c>Succeeded(published)</c> la prima volta, <c>Succeeded(skipped)</c> se la riga di outbox c'era gia'. Non chiama Strava.
/// </summary>
public sealed class ActivityDeleteHandler(
    IngestionDbContext db,
    IOutbox outbox,
    TimeProvider clock) : ISyncJobHandler
{
    public string Kind => StravaImportJobs.ActivityDeleteKind;

    public Task<JobResult> HandleAsync(SyncJob job, CancellationToken cancellationToken)
    {
        var userId = job.UserId ?? throw new InvalidOperationException("Lavoro activity_delete senza utente.");
        var activityId = StravaImportJobs.ReadActivityId(job);
        var occurredAt = StravaImportJobs.ReadOccurredAt(job);
        return ActivityJobSupport.PublishDeletionAsync(db, outbox, job, userId, activityId, occurredAt, requireState: false, clock, cancellationToken);
    }
}
