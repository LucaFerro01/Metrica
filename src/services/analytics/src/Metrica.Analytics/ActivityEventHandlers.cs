using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Metrica.Contracts;
using Metrica.Messaging;

namespace Metrica.Analytics;

/// <summary>
/// Applica un <c>ActivityStored</c> (REQ-005, REQ-020; AC-002; DEC-002, DEC-007): salva l'attivita' con la copia dello stream e ne calcola le metriche. Regola comune a
/// salvataggio, aggiornamento e cancellazione in <see cref="ActivityEventApplier"/>.
/// </summary>
public sealed class ActivityStoredHandler(AnalyticsDbContext db, ActivityMetricsCalculator calculator) : IEventHandler<ActivitySnapshot>
{
    /// <inheritdoc />
    public Task HandleAsync(EventEnvelope<ActivitySnapshot> envelope, CancellationToken ct) =>
        ActivityEventApplier.ApplySnapshotAsync(db, calculator, envelope, EventNames.ActivityStored, nameof(ActivityStoredHandler), ct);
}

/// <summary>
/// Applica un <c>ActivityUpdated</c> (REQ-005; AC-002; DEC-002, DEC-007). Il payload e' lo stesso di <c>ActivityStored</c> e la regola
/// e' la stessa: per una chiave sconosciuta (l'evento di salvataggio non e' ancora arrivato) e' un inserimento.
/// </summary>
public sealed class ActivityUpdatedHandler(AnalyticsDbContext db, ActivityMetricsCalculator calculator) : IEventHandler<ActivitySnapshot>
{
    /// <inheritdoc />
    public Task HandleAsync(EventEnvelope<ActivitySnapshot> envelope, CancellationToken ct) =>
        ActivityEventApplier.ApplySnapshotAsync(db, calculator, envelope, EventNames.ActivityUpdated, nameof(ActivityUpdatedHandler), ct);
}

/// <summary>
/// Applica un <c>ActivityRemoved</c> (REQ-005; AC-002; DEC-001, DEC-002): toglie l'attivita' (metriche e record spariscono per
/// <c>ON DELETE CASCADE</c>) e scrive la lapide con l'istante dell'evento.
/// </summary>
public sealed class ActivityRemovedHandler(AnalyticsDbContext db, ActivityMetricsCalculator calculator) : IEventHandler<ActivityRemoved>
{
    /// <inheritdoc />
    public Task HandleAsync(EventEnvelope<ActivityRemoved> envelope, CancellationToken ct) =>
        ActivityEventApplier.ApplyRemovedAsync(db, calculator, envelope, nameof(ActivityRemovedHandler), ct);
}

/// <summary>
/// La regola di ordinamento di DEC-002, in un solo posto per i tre gestori. Gira nella transazione del consumatore (la stessa dell'inbox):
/// non apre transazioni proprie e senza una transazione attiva lancia <see cref="InvalidOperationException"/> prima di scrivere.
/// </summary>
/// <remarks>
/// <para><b>Regola.</b> Per la chiave stabile (<c>user_id</c>, <c>source</c>, <c>external_id</c>) l'ultimo istante applicato e'
/// <c>last_event_at</c> dell'attivita' o <c>deleted_at</c> della lapide. Un salvataggio o un aggiornamento si applica solo se
/// <c>OccurredAt</c> della busta (troncato al microsecondo, la risoluzione di <c>timestamptz</c>) e' STRETTAMENTE piu' recente; una
/// cancellazione si applica se non e' piu' vecchia (a parita' vince la cancellazione). Un evento ignorato non lascia traccia.</para>
/// <para><b>Stato.</b> Per ogni chiave c'e' una riga di attivita' (viva) OPPURE una lapide, mai entrambe: la cancellazione toglie la riga e
/// scrive la lapide; una nuova versione strettamente piu' recente della lapide fa rinascere l'attivita' (e' un nuovo salvataggio reale
/// di <c>activities</c>: stessa chiave importata di nuovo dopo la cancellazione) e toglie la lapide, ormai superata. Cosi' lo stato finale
/// e' quello dell'evento piu' recente della chiave, per qualunque ordine di arrivo (provato con tutte le permutazioni nei test). Due
/// salvataggi con lo STESSO istante e dati diversi non possono esistere: <c>activities</c> rende <c>OccurredAt</c> strettamente crescente
/// per (utente, fonte) con la tabella <c>event_clock</c>.</para>
/// <para><b>Serializzazione.</b> Blocco consultivo di transazione sulla coppia (utente, fonte), lo stesso meccanismo di <c>activities</c>:
/// i tre consumatori girano insieme e senza il blocco una cancellazione potrebbe non vedere un salvataggio non ancora confermato.</para>
/// <para><b>Dati.</b> <c>user_id</c> e' SEMPRE <c>envelope.UserId</c>. Dopo aver salvato o aggiornato l'attivita' si chiama SEMPRE
/// <see cref="ActivityMetricsCalculator"/> nella stessa transazione e sotto lo stesso blocco (nessun flag di rinvio): metriche e record sono
/// riscritti per intero a ogni salvataggio e aggiornamento applicati; dopo una cancellazione spariscono per cascata e si riallineano le
/// proposte di soglia. Un evento ignorato non calcola nulla. Nessun log: sono dati sulla salute (REQ-009).</para>
/// </remarks>
internal static class ActivityEventApplier
{
    public static async Task ApplySnapshotAsync(
        AnalyticsDbContext db, ActivityMetricsCalculator calculator, EventEnvelope<ActivitySnapshot> envelope, string expectedType, string handler,
        CancellationToken ct)
    {
        ActivityEventValidation.Validate(envelope, expectedType);   // prima di qualunque accesso al database
        RequireTransaction(db, handler);

        var data = envelope.Data;
        var userId = envelope.UserId;
        var at = ToStoredInstant(envelope.OccurredAt);
        await LockSourceAsync(db, userId, data.Source, ct);

        var current = await db.Activities
            .Where(a => a.UserId == userId && a.Source == data.Source && a.ExternalId == data.ExternalId)
            .Select(a => new { a.Id, a.LastEventAt })
            .FirstOrDefaultAsync(ct);

        StoredActivity saved;
        if (current is not null)
        {
            if (at <= current.LastEventAt)
            {
                return;   // duplicato, in ritardo o fuori ordine: l'attivita' ha gia' una versione uguale o piu' recente
            }

            var existing = await db.Activities.AsTracking().FirstAsync(a => a.Id == current.Id, ct);
            Copy(existing, data, at);
            saved = existing;
        }
        else
        {
            var tombstone = await db.Tombstones.AsTracking().FirstOrDefaultAsync(
                t => t.UserId == userId && t.Source == data.Source && t.ExternalId == data.ExternalId, ct);
            if (tombstone is not null)
            {
                if (at <= tombstone.DeletedAt)
                {
                    return;   // cancellata dopo (o nello stesso istante): non ricompare
                }

                db.Tombstones.Remove(tombstone);   // nuova versione piu' recente della cancellazione: l'attivita' rinasce
            }

            var created = new StoredActivity
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                Source = data.Source,
                ExternalId = data.ExternalId,
                Sport = SportText(data.Sport),
                Laps = string.Empty,
                TimeOffsetSeconds = [],
            };
            Copy(created, data, at);
            db.Activities.Add(created);
            saved = created;
        }

        await db.SaveChangesAsync(ct);

        // Sempre, nella stessa transazione e sotto lo stesso blocco: nessun rinvio (DEC-010). Se fallisce, fallisce l'evento intero
        // (inbox compresa) e il consumatore lo riprova: attivita' e metriche non si separano mai.
        await calculator.CalculateAsync(saved, ct);
        db.ChangeTracker.Clear();
    }

    public static async Task ApplyRemovedAsync(
        AnalyticsDbContext db, ActivityMetricsCalculator calculator, EventEnvelope<ActivityRemoved> envelope, string handler, CancellationToken ct)
    {
        ActivityEventValidation.Validate(envelope);
        RequireTransaction(db, handler);

        var data = envelope.Data;
        var userId = envelope.UserId;
        var at = ToStoredInstant(envelope.OccurredAt);
        await LockSourceAsync(db, userId, data.Source, ct);

        var current = await db.Activities
            .Where(a => a.UserId == userId && a.Source == data.Source && a.ExternalId == data.ExternalId)
            .Select(a => new { a.Id, a.LastEventAt })
            .FirstOrDefaultAsync(ct);

        var removedAnActivity = false;
        if (current is not null)
        {
            if (at < current.LastEventAt)
            {
                return;   // la cancellazione e' piu' vecchia dell'ultima versione applicata: ignorata (a parita' vince lei)
            }

            // Metriche e record seguono per ON DELETE CASCADE.
            await db.Activities.Where(a => a.Id == current.Id).ExecuteDeleteAsync(ct);
            db.Tombstones.Add(new ActivityTombstone { UserId = userId, Source = data.Source, ExternalId = data.ExternalId, DeletedAt = at });
            removedAnActivity = true;
        }
        else
        {
            var tombstone = await db.Tombstones.AsTracking().FirstOrDefaultAsync(
                t => t.UserId == userId && t.Source == data.Source && t.ExternalId == data.ExternalId, ct);
            if (tombstone is null)
            {
                db.Tombstones.Add(new ActivityTombstone { UserId = userId, Source = data.Source, ExternalId = data.ExternalId, DeletedAt = at });
            }
            else if (tombstone.DeletedAt < at)
            {
                tombstone.DeletedAt = at;   // la lapide non torna mai indietro
            }
        }

        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        if (removedAnActivity)
        {
            // Il carico di quel giorno e dei seguenti si ricava in lettura dalle metriche rimaste (DEC-010); le proposte di soglia
            // che si basavano sui record o sulla FC di questa attivita' vanno riallineate.
            await calculator.UpdateThresholdProposalsAsync(userId, ct);
        }
    }

    private static void Copy(StoredActivity target, ActivitySnapshot data, DateTimeOffset at)
    {
        target.ActivityId = data.ActivityId;
        target.Sport = SportText(data.Sport);
        target.StartTime = data.StartTime.ToUniversalTime();
        target.ElapsedSeconds = data.ElapsedSeconds;
        target.MovingSeconds = data.MovingSeconds;
        target.DistanceMeters = data.DistanceMeters;
        target.ElevationGainMeters = data.ElevationGainMeters;
        target.AvgHeartRate = data.Summary.AvgHeartRate;
        target.MaxHeartRate = data.Summary.MaxHeartRate;
        target.AvgPowerWatts = data.Summary.AvgPowerWatts;
        target.AvgCadence = data.Summary.AvgCadence;
        target.Laps = JsonSerializer.Serialize(data.Laps, ContractJson.Options);
        target.TimeOffsetSeconds = [.. data.Stream.TimeOffsetSeconds];
        target.HeartRate = Column(data.Stream.HeartRate);
        target.PowerWatts = Column(data.Stream.PowerWatts);
        target.SpeedMps = Column(data.Stream.SpeedMetersPerSecond);
        target.Latitude = Column(data.Stream.Latitude);
        target.Longitude = Column(data.Stream.Longitude);
        target.AltitudeMeters = Column(data.Stream.AltitudeMeters);
        target.SourceUpdatedAt = data.SourceUpdatedAt?.ToUniversalTime();
        target.LastEventAt = at;
    }

    /// <summary>Colonna assente = <c>null</c>; altrimenti una copia con i valori mancanti come <c>null</c>.</summary>
    private static double?[]? Column(IReadOnlyList<double?>? column) => column is null ? null : [.. column];

    private static string SportText(Sport sport) => sport switch
    {
        Sport.Run => "run",
        Sport.Ride => "ride",
        Sport.Swim => "swim",
        Sport.Other => "other",
        _ => throw new ArgumentOutOfRangeException(nameof(sport)),   // gia' escluso dalla validazione
    };

    /// <summary>
    /// Serializza i gestori sulla stessa coppia (utente, fonte) con un blocco consultivo di TRANSAZIONE di PostgreSQL, rilasciato da solo al
    /// commit o al rollback. La chiave e' un testo (utente in forma "N" a lunghezza fissa e fonte): nessuna ambiguita' tra coppie diverse; il
    /// prefisso <c>analytics:</c> la distingue da quelle di altri servizi. Lo stesso blocco lo prende il ricalcolo in background
    /// (<see cref="RecomputeProcessor"/>) per ogni attivita' che rielabora.
    /// </summary>
    internal static async Task LockSourceAsync(AnalyticsDbContext db, Guid userId, string source, CancellationToken ct)
    {
        var key = $"analytics:{userId:N}:{source}";
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
    }

    /// <summary>
    /// Istante UTC alla risoluzione di <c>timestamptz</c> (il microsecondo, per troncamento): confrontare istanti con 100 ns di risoluzione
    /// con valori gia' salvati darebbe un "piu' recente" spurio per lo stesso messaggio riconsegnato. Si usa PRIMA di confrontare e di scrivere.
    /// </summary>
    private static DateTimeOffset ToStoredInstant(DateTimeOffset instant)
    {
        var ticks = instant.UtcTicks;
        return new DateTimeOffset(ticks - (ticks % (TimeSpan.TicksPerMillisecond / 1000)), TimeSpan.Zero);
    }

    private static void RequireTransaction(AnalyticsDbContext db, string handler)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                $"{handler} richiede la transazione del consumatore (nessuna transazione attiva sul contesto): "
                + "senza, le scritture sarebbero confermate una per una e un guasto a meta' lascerebbe dati a meta'.");
        }
    }
}
