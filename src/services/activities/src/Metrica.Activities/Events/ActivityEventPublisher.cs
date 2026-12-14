using Microsoft.EntityFrameworkCore;
using Metrica.Contracts;
using Metrica.Messaging;

namespace Metrica.Activities;

/// <summary>
/// Pubblica gli eventi di <c>activities</c> sulle proprie attivita' (<c>ActivityStored</c>, <c>ActivityUpdated</c>,
/// <c>ActivityRemoved</c>) nell'outbox del contesto, nella stessa transazione della modifica (REQ-001, REQ-002, REQ-003;
/// DEC-001, DEC-002, DEC-003, DEC-004).
/// </summary>
/// <remarks>
/// <para><b>Nessun commit e nessun <c>SaveChanges</c>.</b> I metodi aggiungono righe all'outbox e aggiornano l'orologio nel change
/// tracker del contesto: le scrive il <c>SaveChanges</c> del gestore, nella transazione del consumatore. Vanno chiamati DOPO
/// <see cref="SourceEventSupport.LockSourceAsync"/> e solo per le modifiche davvero accettate (mai per messaggi ignorati).</para>
/// <para><b>Istante dell'evento.</b> <c>OccurredAt</c> e' l'orologio di <c>activities</c> (<see cref="TimeProvider"/>), mai l'istante
/// della busta di <c>ingestion</c>, ridotto al microsecondo e reso strettamente crescente per (utente, fonte) con la tabella
/// <c>event_clock</c>: <c>max(orologio, ultimo + 1 us)</c>. Ogni evento, anche ognuno di una purga, consuma un istante. La lettura e
/// l'aggiornamento avvengono sotto il blocco consultivo della coppia, quindi non si sovrappongono.</para>
/// <para><b>Fotografia.</b> <c>ActivitySnapshot</c> si legge dai dati appena scritti nella stessa transazione (attivita', giri e
/// stream con <see cref="ActivityStreamReader"/>, fino a <see cref="StreamLimits.MaxPoints"/> punti: nessuna riduzione).</para>
/// <para><b>Ids.</b> Deterministici (<see cref="EnvelopeIds"/>, kind propri di <c>activities</c>) e scritti con
/// <see cref="OutboxExtensions.AddIfAbsentAsync"/>. Nessun log.</para>
/// </remarks>
public sealed class ActivityEventPublisher(ActivitiesDbContext db, IOutbox outbox, TimeProvider clock, ActivityStreamReader streamReader)
{
    private const int EventVersion = 1;

    /// <summary>Un microsecondo: la risoluzione di <c>timestamptz</c>.</summary>
    private static readonly TimeSpan Microsecond = TimeSpan.FromTicks(TimeSpan.TicksPerMillisecond / 1000);

    /// <summary>
    /// Aggiunge <c>ActivityStored</c> (<paramref name="isNew"/>) o <c>ActivityUpdated</c> con la fotografia dell'attivita'
    /// <paramref name="activityId"/> letta ora dal database. <paramref name="correlationId"/> e' quello dell'evento in ingresso.
    /// </summary>
    public async Task PublishSavedAsync(Guid userId, Guid correlationId, Guid activityId, bool isNew, CancellationToken ct)
    {
        var snapshot = await ReadSnapshotAsync(activityId, ct);
        var occurredAt = await NextInstantAsync(userId, snapshot.Source, ct);
        var (type, subject, id) = isNew
            ? (EventNames.ActivityStored, EventNames.ActivityStoredSubject,
                EnvelopeIds.ForActivityStored(userId, snapshot.Source, snapshot.ExternalId, occurredAt))
            : (EventNames.ActivityUpdated, EventNames.ActivityUpdatedSubject,
                EnvelopeIds.ForActivityUpdated(userId, snapshot.Source, snapshot.ExternalId, occurredAt));

        await outbox.AddIfAbsentAsync(
            db,
            subject,
            new EventEnvelope<ActivitySnapshot>(id, type, EventVersion, occurredAt, userId, correlationId, snapshot),
            ct);
    }

    /// <summary>
    /// Ripubblica l'attivita' <paramref name="activityId"/> come <c>ActivityStored</c> del giro <paramref name="round"/> (DEC-005): la
    /// fotografia si rilegge ORA, sotto il blocco gia' preso della coppia (<paramref name="userId"/>, <paramref name="source"/>), e
    /// <c>OccurredAt</c> = <c>max(orologio, CreatedAt, SourceUpdatedAt, ultimo + 1 us)</c> troncato al microsecondo. Restituisce la
    /// dimensione del payload aggiunto all'outbox, o <c>null</c> se l'attivita' non c'e' piu' (cancellata dopo la lettura dei candidati).
    /// </summary>
    public async Task<long?> PublishRepublishedAsync(
        Guid userId, string source, Guid activityId, int round, Guid correlationId, CancellationToken ct)
    {
        var activity = await db.Activities.AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == activityId && a.UserId == userId && a.Source == source, ct);
        if (activity is null)
        {
            return null;
        }

        var snapshot = await BuildSnapshotAsync(activity, ct);
        var notBefore = SourceEventSupport.ToStoredInstant(activity.CreatedAt);
        if (activity.SourceUpdatedAt is { } sourceUpdatedAt && sourceUpdatedAt > notBefore)
        {
            notBefore = SourceEventSupport.ToStoredInstant(sourceUpdatedAt);
        }

        var occurredAt = await NextInstantAsync(userId, source, ct, notBefore);
        var id = EnvelopeIds.ForActivityRepublished(userId, source, snapshot.ExternalId, occurredAt, round);
        var added = await outbox.AddIfAbsentAsync(
            db,
            EventNames.ActivityStoredSubject,
            new EventEnvelope<ActivitySnapshot>(id, EventNames.ActivityStored, EventVersion, occurredAt, userId, correlationId, snapshot),
            ct);
        return added ? db.Outbox.Local.Single(m => m.Id == id).Payload.Length : 0;
    }

    /// <summary>Aggiunge un <c>ActivityRemoved</c> per ogni attivita' cancellata (<paramref name="removed"/>), ciascuno con il proprio istante.</summary>
    public async Task PublishRemovedAsync(
        Guid userId, Guid correlationId, string source, IReadOnlyList<(Guid ActivityId, string ExternalId)> removed, CancellationToken ct)
    {
        foreach (var (activityId, externalId) in removed)
        {
            var occurredAt = await NextInstantAsync(userId, source, ct);
            await outbox.AddIfAbsentAsync(
                db,
                EventNames.ActivityRemovedSubject,
                new EventEnvelope<ActivityRemoved>(
                    EnvelopeIds.ForActivityRemoved(userId, source, externalId, occurredAt),
                    EventNames.ActivityRemoved,
                    EventVersion,
                    occurredAt,
                    userId,
                    correlationId,
                    new ActivityRemoved(activityId, source, externalId)),
                ct);
        }
    }

    /// <summary>
    /// Prossimo istante pubblicabile per (<paramref name="userId"/>, <paramref name="source"/>): <c>max(orologio, ultimo + 1 us)</c>
    /// troncato al microsecondo (con <paramref name="notBefore"/>: <c>max(orologio, notBefore, ultimo + 1 us)</c>); aggiorna l'orologio
    /// nel change tracker (lo scrive il <c>SaveChanges</c> del chiamante). Da chiamare sotto <see cref="SourceEventSupport.LockSourceAsync"/>.
    /// </summary>
    public async Task<DateTimeOffset> NextInstantAsync(Guid userId, string source, CancellationToken ct, DateTimeOffset? notBefore = null)
    {
        var now = SourceEventSupport.ToStoredInstant(clock.GetUtcNow());
        if (notBefore is { } floor && SourceEventSupport.ToStoredInstant(floor) > now)
        {
            now = SourceEventSupport.ToStoredInstant(floor);
        }

        var state = await db.EventClocks.FindAsync([userId, source], ct);
        if (state is null)
        {
            db.EventClocks.Add(new EventClock { UserId = userId, Source = source, LastOccurredAt = now });
            return now;
        }

        var next = now > state.LastOccurredAt ? now : state.LastOccurredAt + Microsecond;
        state.LastOccurredAt = next;
        return next;
    }

    private async Task<ActivitySnapshot> ReadSnapshotAsync(Guid activityId, CancellationToken ct)
    {
        var activity = await db.Activities.AsNoTracking().SingleAsync(a => a.Id == activityId, ct);
        return await BuildSnapshotAsync(activity, ct);
    }

    private async Task<ActivitySnapshot> BuildSnapshotAsync(Activity activity, CancellationToken ct)
    {
        var activityId = activity.Id;
        var laps = await db.Laps.AsNoTracking()
            .Where(l => l.ActivityId == activityId)
            .OrderBy(l => l.StartTime).ThenBy(l => l.DistanceMeters).ThenBy(l => l.ElapsedSeconds)
            .Select(l => new LapData(l.StartTime, l.ElapsedSeconds, l.DistanceMeters))
            .ToListAsync(ct);
        var stream = await streamReader.ReadAsync(activityId, activity.StartTime, StreamLimits.MaxPoints, ct);

        return new ActivitySnapshot(
            activity.Id,
            activity.Source,
            activity.ExternalId,
            activity.Sport,
            activity.StartTime,
            activity.ElapsedSeconds,
            activity.MovingSeconds,
            activity.DistanceMeters,
            activity.ElevationGainMeters,
            new ActivitySummary(activity.AvgHeartRate, activity.MaxHeartRate, activity.AvgPowerWatts, activity.AvgCadence),
            laps,
            stream,
            activity.SourceUpdatedAt);
    }
}
