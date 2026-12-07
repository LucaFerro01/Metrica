using Microsoft.EntityFrameworkCore;
using Metrica.Contracts;
using Metrica.Ingestion.Jobs;
using Metrica.Messaging;

namespace Metrica.Ingestion.Strava;

/// <summary>Limite di dimensione dell'evento pubblicato (predefinito 8 MiB, <c>max_payload</c> di NATS, DEC-012); sostituibile nei test.</summary>
public sealed record StravaImportLimits(int MaxEventBytes = 8 * 1024 * 1024);

/// <summary>
/// Gestore del lavoro <c>activity_fetch</c> (T09; REQ-009, REQ-015, REQ-016; DEC-013, DEC-017, DEC-018): scarica dettaglio e stream di
/// un'attivita', la traduce (<see cref="ActivityMapper"/>) e la pubblica come <see cref="ActivityImported"/> SOLO se non e' mai stata pubblicata o
/// il suo contenuto e' cambiato.
/// </summary>
/// <remarks>
/// <para><b>Versione.</b> <c>SourceUpdatedAt</c> e' l'istante letto dall'orologio iniettato PRIMA della prima chiamata HTTP (DEC-017); e' anche
/// <c>OccurredAt</c> della busta e l'argomento di <c>EnvelopeIds.ForActivity</c>. <c>CorrelationId</c> e' l'id del lavoro.</para>
/// <para><b>Sequenza.</b> (1) controllo senza lock (utente revocato o <c>sync_id</c> diverso: nessuna chiamata a Strava); (2) dettaglio
/// (404 = attivita' cancellata su Strava: si comporta come <c>activity_delete</c>, con <c>occurredAt</c> = istante di recupero, e solo se
/// l'attivita' risulta pubblicata) e stream (404 = solo riepilogo); (3) traduzione e <c>ContentHash</c>; (4) transazione: lock di riga su
/// <c>strava_sync_state</c> (creato <c>not_started</c> se manca), poi lavoro ancora in corso, utente non revocato, stesso <c>sync_id</c>, hash diverso o
/// riga assente in <c>strava_activity_state</c>; solo allora <c>AddIfAbsent</c> in outbox e aggiornamento dello stato, in una sola <c>SaveChanges</c>.
/// Esiti: <c>Succeeded(published|skipped)</c>; <c>Cancelled</c> se l'utente e' revocato o il lavoro e' stato annullato.</para>
/// <para><b>Errori.</b> <see cref="StravaRateLimitedException"/>: esce com'e', il worker rinvia senza consumare il tentativo. <see cref="StravaApiException"/> con
/// <c>NotLinked</c> o <c>ReauthRequired</c> (l'utente non ha un collegamento utilizzabile: riprovare non serve, un nuovo collegamento avvia un nuovo
/// recupero): il lavoro e' <c>Cancelled</c>, nulla e' pubblicato, lo stato passa a <c>error</c> con codice <c>reauth-required</c> e gli altri lavori dell'utente sono annullati
/// (<see cref="ActivityJobSupport.FailSyncAsync"/>, T10). Ogni altro
/// <see cref="StravaApiException"/> e <see cref="IdentityClientException"/> (<c>identity</c> non raggiungibile o che rifiuta il client di servizio) esce e
/// vale come tentativo fallito con backoff (dopo <c>Sync:MaxAttempts</c>: <c>failed</c>); nei log solo il nome del tipo di errore.</para>
/// <para><b>Privacy.</b> Nei log solo l'id del lavoro e testi fissi: mai nomi di attivita' o segmenti, coordinate, id di utente o attivita', token.</para>
/// </remarks>
public sealed class ActivityFetchHandler(
    IStravaApiClient api,
    IngestionDbContext db,
    IOutbox outbox,
    TimeProvider clock,
    StravaImportLimits limits,
    ILogger<ActivityFetchHandler> logger) : ISyncJobHandler
{
    public string Kind => StravaImportJobs.ActivityFetchKind;

    public async Task<JobResult> HandleAsync(SyncJob job, CancellationToken cancellationToken)
    {
        // La versione dell'attivita' e' l'istante in cui INIZIAMO a recuperarla (DEC-017): prima di qualunque chiamata HTTP.
        var fetchedAt = clock.GetUtcNow();
        var userId = job.UserId ?? throw new InvalidOperationException("Lavoro activity_fetch senza utente.");
        var activityId = StravaImportJobs.ReadActivityId(job);

        if (await ActivityJobSupport.PreCheckAsync(db, job, userId, cancellationToken) is { } early)
        {
            logger.LogDebug("Lavoro {JobId}: nulla da importare (utente revocato o sincronizzazione superata).", job.Id);
            return early;
        }

        ActivityImported activity;
        try
        {
            using var detail = await api.GetActivityAsync(userId, activityId, cancellationToken);
            if (detail is null)
            {
                logger.LogDebug("Lavoro {JobId}: attivita' non piu' presente su Strava, e' una cancellazione.", job.Id);
                return await ActivityJobSupport.PublishDeletionAsync(db, outbox, job, userId, activityId, fetchedAt, requireState: true, clock, cancellationToken);
            }

            using var streams = await api.GetStreamsAsync(userId, activityId, cancellationToken);
            activity = ActivityMapper.Map(activityId, detail, streams, fetchedAt);
        }
        catch (StravaApiException ex) when (ex.Error is StravaApiError.NotLinked or StravaApiError.ReauthRequired)
        {
            logger.LogInformation("Lavoro {JobId}: collegamento Strava non utilizzabile ({Reason}), lavoro annullato.", job.Id, ex.Error);
            await ActivityJobSupport.FailSyncAsync(db, job, userId, StravaSyncErrors.ReauthRequired, clock.GetUtcNow(), cancellationToken);   // T10: stato `error` e altri lavori annullati
            return JobResult.Cancelled();
        }
        catch (StravaApiException ex)
        {
            logger.LogDebug("Lavoro {JobId}: errore di Strava ({Reason}).", job.Id, ex.Error);
            throw;
        }
        catch (IdentityClientException ex)
        {
            logger.LogDebug("Lavoro {JobId}: errore di identity ({Reason}).", job.Id, ex.Failure);
            throw;
        }

        var hash = ActivityContentHash.Compute(activity);
        var result = await PublishAsync(job, userId, activity, hash, fetchedAt, cancellationToken);
        logger.LogDebug("Lavoro {JobId}: esito {Outcome} {Detail}.", job.Id, result.Outcome, result.Detail);
        return result;
    }

    private async Task<JobResult> PublishAsync(
        SyncJob job, Guid userId, ActivityImported activity, string hash, DateTimeOffset fetchedAt, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var sync = await ActivityJobSupport.LockSyncStateAsync(db, userId, clock.GetUtcNow(), cancellationToken);
        if (!await ActivityJobSupport.StillRunningAsync(db, job, cancellationToken))
        {
            return JobResult.Cancelled();   // annullato (revoca) o ripreso da un altro worker mentre scaricava
        }

        if (ActivityJobSupport.Verdict(sync.Status, sync.SyncId, job) is { } verdict)
        {
            return verdict;
        }

        var state = await db.StravaActivityStates.SingleOrDefaultAsync(s => s.UserId == userId && s.ExternalId == activity.ExternalId, cancellationToken);
        if (state is not null && state.ContentHash == hash)
        {
            await transaction.CommitAsync(cancellationToken);   // conserva la riga di stato creata dal lock
            return JobResult.Succeeded(JobDetails.Skipped);
        }

        var envelope = new EventEnvelope<ActivityImported>(
            EnvelopeIds.ForActivity(userId, activity.Source, activity.ExternalId, fetchedAt),
            EventNames.ActivityImported,
            Version: 1,
            fetchedAt,
            userId,
            job.Id,
            activity);
        if (!await outbox.AddIfAbsentAsync(db, EventNames.ActivityImportedSubject, envelope, cancellationToken))
        {
            // Stesso id gia' in outbox (percorso quasi solo da test: l'id dipende dall'istante di recupero): skipped, senza commit e senza
            // scrivere lo stato, cosi' un contenuto diverso non resta marcato come pubblicato senza un evento.
            return JobResult.Succeeded(JobDetails.Skipped);
        }

        // Rete di sicurezza come per i file (REQ-036): un evento che NATS rifiuterebbe resterebbe per sempre nell'outbox.
        if (db.Outbox.Local.Single(m => m.Id == envelope.Id).Payload.Length >= limits.MaxEventBytes)
        {
            throw new StravaMappingException("evento troppo grande");
        }

        if (state is null)
        {
            db.StravaActivityStates.Add(new StravaActivityState
            {
                UserId = userId,
                ExternalId = activity.ExternalId,
                ContentHash = hash,
                PublishedAt = clock.GetUtcNow(),
            });
        }
        else
        {
            state.ContentHash = hash;
            state.PublishedAt = clock.GetUtcNow();
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return JobResult.Succeeded(JobDetails.Published);
    }
}
