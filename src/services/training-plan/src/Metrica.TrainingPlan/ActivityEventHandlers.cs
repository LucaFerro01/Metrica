using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Metrica.Contracts;
using Metrica.Messaging;

namespace Metrica.TrainingPlan;

/// <summary>
/// Applica un <c>ActivityStored</c> (REQ-022; AC-013, AC-017; DEC-010): aggiorna il fatto dell'attivita' e ricalcola gli abbinamenti nella stessa
/// transazione. La regola di ordinamento e' in <see cref="ActivityEventApplier"/>, comune ai tre gestori.
/// </summary>
internal sealed class ActivityStoredHandler(TrainingPlanDbContext db, MatchingService matching) : IEventHandler<ActivitySnapshot>
{
    /// <inheritdoc />
    public Task HandleAsync(EventEnvelope<ActivitySnapshot> envelope, CancellationToken ct) =>
        ActivityEventApplier.ApplySnapshotAsync(db, matching, envelope, EventNames.ActivityStored, nameof(ActivityStoredHandler), ct);
}

/// <summary>
/// Applica un <c>ActivityUpdated</c> (REQ-022, REQ-026; AC-015): il payload e' lo stesso di <c>ActivityStored</c> e la regola e' la stessa; per una chiave
/// sconosciuta (l'evento di salvataggio non e' ancora arrivato) e' un inserimento. Un abbinamento automatico e' rivalutato, uno manuale resta.
/// </summary>
internal sealed class ActivityUpdatedHandler(TrainingPlanDbContext db, MatchingService matching) : IEventHandler<ActivitySnapshot>
{
    /// <inheritdoc />
    public Task HandleAsync(EventEnvelope<ActivitySnapshot> envelope, CancellationToken ct) =>
        ActivityEventApplier.ApplySnapshotAsync(db, matching, envelope, EventNames.ActivityUpdated, nameof(ActivityUpdatedHandler), ct);
}

/// <summary>Applica un <c>ActivityRemoved</c> (REQ-022, REQ-026; AC-016): scrive la lapide e fa decadere gli abbinamenti dell'attivita', anche manuali.</summary>
internal sealed class ActivityRemovedHandler(TrainingPlanDbContext db, MatchingService matching) : IEventHandler<ActivityRemoved>
{
    /// <inheritdoc />
    public Task HandleAsync(EventEnvelope<ActivityRemoved> envelope, CancellationToken ct) =>
        ActivityEventApplier.ApplyRemovedAsync(db, matching, envelope, nameof(ActivityRemovedHandler), ct);
}

/// <summary>Identificatore deterministico della riga di <c>activity_facts</c> di una chiave stabile (utente, fonte, id esterno).</summary>
internal static class ActivityFactKey
{
    /// <summary>
    /// Id della riga derivato dalla chiave (come un UUID di nome: SHA-256, versione 5): lo stesso per ogni ordine di arrivo degli eventi e per ogni ripetizione.
    /// Serve a rendere deterministico lo spareggio finale del matching (che confronta gli id in modo ordinale): senza, due ordini di arrivo diversi darebbero
    /// id casuali diversi e quindi, a parita' di punteggio e di inizio, abbinamenti diversi (AC-017).
    /// </summary>
    public static Guid IdFor(Guid userId, string source, string externalId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"training_plan:activity_fact:{userId:N}:{source.Length}:{source}:{externalId}"));
        Span<byte> bytes = hash.AsSpan(0, 16);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }
}

/// <summary>
/// La regola di ordinamento di DEC-010, in un solo posto per i tre gestori. Gira nella transazione del consumatore (la stessa dell'inbox): non apre
/// transazioni proprie e senza una transazione attiva lancia <see cref="InvalidOperationException"/> prima di scrivere.
/// </summary>
/// <remarks>
/// <para><b>Regola</b> (come <c>analytics</c>). Per la chiave stabile (<c>user_id</c>, <c>source</c>, <c>external_id</c>) l'ultimo istante applicato e'
/// <c>last_event_at</c>. Un salvataggio o un aggiornamento si applica solo se <c>OccurredAt</c> della busta (troncato al microsecondo, la risoluzione di
/// <c>timestamptz</c>) e' STRETTAMENTE piu' recente; una cancellazione si applica se non e' piu' vecchia (a parita' vince la cancellazione). Un evento
/// ignorato non lascia traccia e non ricalcola nulla.</para>
/// <para><b>Stato.</b> Una sola riga per chiave. Viva: <c>deleted_at</c> nullo. LAPIDE: <c>deleted_at</c> valorizzato (con <c>last_event_at</c> uguale),
/// campi dell'attivita' azzerati (sport <c>other</c>, durate e distanza nulle, inizio e giorno dell'istante dell'evento): una nuova versione
/// strettamente piu' recente della lapide la fa rinascere (stessa chiave importata di nuovo). Cosi' lo stato finale e' quello dell'evento piu' recente
/// della chiave per qualunque ordine di arrivo, anche l'<c>activity_id</c> della lapide (quello dell'ultima rimozione).</para>
/// <para><b>Giorno.</b> Il giorno dell'attivita' e' il giorno UTC dell'inizio (<c>StartTime</c>): i requisiti ragionano in giorni UTC (REQ-023).</para>
/// <para><b>Serializzazione.</b> Blocco consultivo di transazione su (utente, fonte) (<see cref="TrainingPlanLocks.SourceAsync"/>) PRIMA di leggere la chiave:
/// i tre consumatori girano insieme. Il matching prende poi il blocco del calendario dell'utente (ordine in <see cref="TrainingPlanLocks"/>).</para>
/// <para><b>Matching.</b> Dopo aver scritto il fatto, nella stessa transazione e sotto gli stessi blocchi, si chiama <see cref="MatchingService"/> per il
/// giorno nuovo e per il vecchio (se cambiano) e per l'id del fatto. Se fallisce, fallisce l'evento intero (inbox compresa) e il consumatore lo riprova:
/// fatto e abbinamenti non si separano mai. Nessun log: sono dati sulla salute.</para>
/// </remarks>
internal static class ActivityEventApplier
{
    public static async Task ApplySnapshotAsync(
        TrainingPlanDbContext db, MatchingService matching, EventEnvelope<ActivitySnapshot> envelope, string expectedType, string handler, CancellationToken ct)
    {
        ActivityEventValidation.Validate(envelope, expectedType);   // prima di qualunque accesso al database
        RequireTransaction(db, handler);

        var data = envelope.Data;
        var userId = envelope.UserId;
        var at = ToStoredInstant(envelope.OccurredAt);
        await TrainingPlanLocks.SourceAsync(db, userId, data.Source, ct);

        var fact = await db.ActivityFacts.ForUser(userId).FirstOrDefaultAsync(f => f.Source == data.Source && f.ExternalId == data.ExternalId, ct);
        var days = new HashSet<DateOnly>();
        if (fact is null)
        {
            fact = new ActivityFact
            {
                Id = ActivityFactKey.IdFor(userId, data.Source, data.ExternalId),
                UserId = userId,
                Source = data.Source,
                ExternalId = data.ExternalId,
            };
            db.ActivityFacts.Add(fact);
        }
        else
        {
            if (at <= fact.LastEventAt)
            {
                return;   // duplicato, in ritardo o fuori ordine (o dopo/insieme a una cancellazione): non ricompare
            }

            if (fact.DeletedAt is null)
            {
                days.Add(fact.Day);   // giorno vecchio: se l'attivita' si sposta, gli abbinamenti di quel giorno si ricalcolano
            }
        }

        fact.ActivityId = data.ActivityId;
        fact.Sport = SportText(data.Sport);
        fact.StartTime = data.StartTime.ToUniversalTime();
        fact.Day = DateOnly.FromDateTime(fact.StartTime.UtcDateTime);
        fact.MovingSeconds = data.MovingSeconds;
        fact.ElapsedSeconds = data.ElapsedSeconds;
        fact.DistanceMeters = data.DistanceMeters;
        fact.LastEventAt = at;
        fact.DeletedAt = null;
        days.Add(fact.Day);

        await db.SaveChangesAsync(ct);
        var factId = fact.Id;
        db.ChangeTracker.Clear();

        await matching.ReevaluateAsync(userId, days, [factId], ct);
    }

    public static async Task ApplyRemovedAsync(
        TrainingPlanDbContext db, MatchingService matching, EventEnvelope<ActivityRemoved> envelope, string handler, CancellationToken ct)
    {
        ActivityEventValidation.Validate(envelope);
        RequireTransaction(db, handler);

        var data = envelope.Data;
        var userId = envelope.UserId;
        var at = ToStoredInstant(envelope.OccurredAt);
        await TrainingPlanLocks.SourceAsync(db, userId, data.Source, ct);

        var fact = await db.ActivityFacts.ForUser(userId).FirstOrDefaultAsync(f => f.Source == data.Source && f.ExternalId == data.ExternalId, ct);
        var days = new HashSet<DateOnly>();
        var wasAlive = false;
        if (fact is null)
        {
            fact = new ActivityFact
            {
                Id = ActivityFactKey.IdFor(userId, data.Source, data.ExternalId),
                UserId = userId,
                Source = data.Source,
                ExternalId = data.ExternalId,
            };
            db.ActivityFacts.Add(fact);
        }
        else if (fact.DeletedAt is null)
        {
            if (at < fact.LastEventAt)
            {
                return;   // la cancellazione e' piu' vecchia dell'ultima versione applicata: ignorata (a parita' vince lei)
            }

            wasAlive = true;
            days.Add(fact.Day);
        }
        else if (at <= fact.DeletedAt)
        {
            return;   // la lapide non torna mai indietro (e un duplicato non scrive nulla)
        }

        fact.ActivityId = data.ActivityId;
        fact.Sport = "other";
        fact.StartTime = at;
        fact.Day = DateOnly.FromDateTime(at.UtcDateTime);
        fact.MovingSeconds = null;
        fact.ElapsedSeconds = null;
        fact.DistanceMeters = null;
        fact.LastEventAt = at;
        fact.DeletedAt = at;

        await db.SaveChangesAsync(ct);
        var factId = fact.Id;
        db.ChangeTracker.Clear();

        if (wasAlive)
        {
            // Una lapide nuova o aggiornata di una chiave che non aveva un'attivita' viva non ha abbinamenti da far decadere.
            await matching.ReevaluateAsync(userId, days, [factId], ct);
        }
    }

    private static string SportText(Sport sport) => sport switch
    {
        Sport.Run => "run",
        Sport.Ride => "ride",
        Sport.Swim => "swim",
        Sport.Other => "other",
        _ => throw new ArgumentOutOfRangeException(nameof(sport)),   // gia' escluso dalla validazione
    };

    /// <summary>
    /// Istante UTC alla risoluzione di <c>timestamptz</c> (il microsecondo, per troncamento): confrontare istanti con 100 ns di risoluzione con valori gia'
    /// salvati darebbe un "piu' recente" spurio per lo stesso messaggio riconsegnato. Si usa PRIMA di confrontare e di scrivere.
    /// </summary>
    private static DateTimeOffset ToStoredInstant(DateTimeOffset instant)
    {
        var ticks = instant.UtcTicks;
        return new DateTimeOffset(ticks - (ticks % (TimeSpan.TicksPerMillisecond / 1000)), TimeSpan.Zero);
    }

    private static void RequireTransaction(TrainingPlanDbContext db, string handler)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                $"{handler} richiede la transazione del consumatore (nessuna transazione attiva sul contesto): "
                + "senza, le scritture sarebbero confermate una per una e un guasto a meta' lascerebbe dati a meta'.");
        }
    }
}
