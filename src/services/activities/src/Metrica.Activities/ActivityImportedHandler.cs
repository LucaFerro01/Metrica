using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;
using Metrica.Contracts;
using Metrica.Messaging;

namespace Metrica.Activities;

/// <summary>
/// Salva un <c>ActivityImported</c> (REQ-014, REQ-015, REQ-016, REQ-017, REQ-019; AC-006, AC-003, AC-012, AC-014; DEC-001, DEC-005,
/// DEC-017): attivita', giri, punti dello stream e segmenti, in modo idempotente e atomico; se l'attivita' esiste gia' e il messaggio
/// e' piu' recente (<c>SourceUpdatedAt</c>) la aggiorna al posto di ignorarlo.
/// </summary>
/// <remarks>
/// <para><b>Transazione.</b> Il gestore gira dentro la transazione che il consumatore apre sul contesto (la stessa dell'inbox):
/// non apre transazioni proprie e non fa commit. Senza una transazione attiva lancia <see cref="InvalidOperationException"/>
/// prima di scrivere (altrimenti l'<c>INSERT</c> dell'attivita' sarebbe confermata da sola e un guasto successivo lascerebbe
/// un'attivita' senza giri e punti). Qualunque errore dopo la validazione annulla tutto (attivita', giri, punti, segmenti, riga di
/// inbox) e fa ritentare il messaggio: anche un aggiornamento a meta' lascia lo stato precedente.</para>
/// <para><b>Ordine.</b> 1) validazione completa (<see cref="ActivityImportedValidation"/>) PRIMA di toccare il database: un
/// evento non valido finisce in DLQ senza ritentativi; 2) blocco consultivo di transazione sulla coppia (utente, fonte)
/// (<see cref="SourceEventSupport.LockSourceAsync"/>): import, cancellazioni e purghe della stessa fonte non si sovrappongono,
/// quindi il risultato non dipende dall'ordine di esecuzione; 3) se il messaggio ha <c>SourceUpdatedAt</c> e una lapide
/// dell'attivita' o un marcatore di revoca della fonte hanno un istante non anteriore, il messaggio e' ignorato (vale anche per
/// un aggiornamento); 4) <c>INSERT ... ON CONFLICT (user_id, source, external_id) DO NOTHING</c> con SQL parametrizzato (righe
/// inserite 1 = nuova, 0 = gia' presente: nessun errore, nessun ritentativo); 5) attivita' nuova: giri (<c>SaveChanges</c>), segmenti
/// e punti (<see cref="StreamWriter"/>, COPY binario nella stessa connessione); 6) attivita' gia' presente: se il messaggio ha
/// <c>SourceUpdatedAt</c> e quello memorizzato e' nullo o anteriore, aggiorna il riepilogo e sostituisce giri, stream e segmenti
/// (cancella e riscrive); altrimenti non fa nulla (comportamento di sempre per i file). Lo stesso evento (stesso <c>Id</c>) non
/// arriva nemmeno qui: lo ferma l'inbox del consumatore, nel database.</para>
/// <para><b>Istanti.</b> <c>SourceUpdatedAt</c> e' ridotto alla risoluzione di <c>timestamptz</c> (il microsecondo) prima di
/// confrontarlo e di scriverlo (<see cref="SourceEventSupport.ToStoredInstant"/>): un messaggio riconsegnato non risulta mai
/// "piu' recente" di se' stesso. Senza <c>SourceUpdatedAt</c> non c'e' un ordine da confrontare: lapidi e marcatori non si
/// consultano e un'attivita' esistente non si aggiorna.</para>
/// <para><b>Eventi.</b> Per ogni modifica accettata, nella stessa transazione e dopo la scrittura dei figli, <see cref="ActivityEventPublisher"/>
/// aggiunge all'outbox <c>ActivityStored</c> (attivita' nuova) o <c>ActivityUpdated</c> (sostituita) con la fotografia letta dai dati
/// appena scritti (stream compreso); <c>OccurredAt</c> e' l'orologio di <c>activities</c> letto dopo il blocco, mai l'istante di
/// <c>ingestion</c> (REQ-001, REQ-002; DEC-002, DEC-003). Un messaggio ignorato (lapide, revoca, versione non piu' recente,
/// duplicato) non pubblica nulla.</para>
/// <para><b>Dati.</b> <c>user_id</c> e' SEMPRE <c>envelope.UserId</c>; <c>sport</c> e' il testo minuscolo di <see cref="SportConverter"/>;
/// <c>created_at</c> e' l'ora UTC dell'elaborazione (non cambia negli aggiornamenti); gli istanti sono scritti in UTC (un
/// <c>DateTimeOffset</c> con offset non zero non e' scrivibile cosi' com'e' su <c>timestamptz</c>). Nomi di tabella e colonne
/// dell'<c>INSERT</c> vengono dal modello EF (nessun nome scritto a mano).</para>
/// <para>Nessun log (REQ-034): ne' coordinate, ne' frequenza cardiaca, ne' nomi di segmenti, ne' identificativi dell'evento.</para>
/// </remarks>
public sealed class ActivityImportedHandler(ActivitiesDbContext db, StreamWriter streamWriter, ActivityEventPublisher publisher)
    : IEventHandler<ActivityImported>
{
    /// <summary>Colonna dell'<c>INSERT</c>: proprieta' del modello (da cui si ricava il nome), tipo Npgsql e valore.</summary>
    private sealed record InsertColumn(string Property, NpgsqlDbType Type, Func<InsertValues, object?> Value);

    private sealed record InsertValues(Guid Id, Guid UserId, ActivityImported Data, DateTime CreatedAt, DateTimeOffset? SourceUpdatedAt);

    private static readonly InsertColumn[] InsertColumns =
    [
        new(nameof(Activity.Id), NpgsqlDbType.Uuid, v => v.Id),
        new(nameof(Activity.UserId), NpgsqlDbType.Uuid, v => v.UserId),
        new(nameof(Activity.Source), NpgsqlDbType.Text, v => v.Data.Source),
        new(nameof(Activity.ExternalId), NpgsqlDbType.Text, v => v.Data.ExternalId),
        new(nameof(Activity.Sport), NpgsqlDbType.Text, v => SportConverter.ToText(v.Data.Sport)),
        new(nameof(Activity.StartTime), NpgsqlDbType.TimestampTz, v => v.Data.StartTime.UtcDateTime),
        new(nameof(Activity.ElapsedSeconds), NpgsqlDbType.Double, v => v.Data.ElapsedSeconds),
        new(nameof(Activity.MovingSeconds), NpgsqlDbType.Double, v => v.Data.MovingSeconds),
        new(nameof(Activity.DistanceMeters), NpgsqlDbType.Double, v => v.Data.DistanceMeters),
        new(nameof(Activity.ElevationGainMeters), NpgsqlDbType.Double, v => v.Data.ElevationGainMeters),
        new(nameof(Activity.AvgHeartRate), NpgsqlDbType.Double, v => v.Data.Summary.AvgHeartRate),
        new(nameof(Activity.MaxHeartRate), NpgsqlDbType.Double, v => v.Data.Summary.MaxHeartRate),
        new(nameof(Activity.AvgPowerWatts), NpgsqlDbType.Double, v => v.Data.Summary.AvgPowerWatts),
        new(nameof(Activity.AvgCadence), NpgsqlDbType.Double, v => v.Data.Summary.AvgCadence),
        new(nameof(Activity.CreatedAt), NpgsqlDbType.TimestampTz, v => v.CreatedAt),
        new(nameof(Activity.SourceUpdatedAt), NpgsqlDbType.TimestampTz, v => v.SourceUpdatedAt?.UtcDateTime),
    ];

    /// <summary>Proprieta' della chiave di deduplicazione (<c>ux_activities_user_source_external</c>).</summary>
    private static readonly string[] ConflictProperties =
        [nameof(Activity.UserId), nameof(Activity.Source), nameof(Activity.ExternalId)];

    private static string? _insertSql;

    /// <inheritdoc />
    public async Task HandleAsync(EventEnvelope<ActivityImported> envelope, CancellationToken ct)
    {
        // 1) Validazione completa PRIMA di qualunque accesso al database (EventValidationException = DLQ, nessun retry).
        ActivityImportedValidation.Validate(envelope);
        SourceEventSupport.RequireTransaction(db, nameof(ActivityImportedHandler));

        var data = envelope.Data;
        var userId = envelope.UserId;
        var version = data.SourceUpdatedAt is { } instant ? SourceEventSupport.ToStoredInstant(instant) : (DateTimeOffset?)null;

        // 2) Serializza con cancellazioni e purghe della stessa fonte dello stesso utente (consumatori diversi, stesso database).
        await SourceEventSupport.LockSourceAsync(db, userId, data.Source, ct);

        // 3) Lapide o marcatore di revoca non anteriori alla versione del messaggio: l'attivita' e' stata cancellata (o la fonte
        //    revocata) dopo, il messaggio e' vecchio. Vale per l'inserimento e per l'aggiornamento.
        if (version is { } messageVersion && await IsSupersededAsync(userId, data, messageVersion, ct))
        {
            return;
        }

        // 4) INSERT ... ON CONFLICT DO NOTHING: la riga dice se l'attivita' e' nuova. user_id viene solo dalla busta.
        var values = new InsertValues(Guid.NewGuid(), userId, data, DateTime.UtcNow, version);
        var inserted = await db.Database.ExecuteSqlRawAsync(
            InsertSql(db),
            [.. InsertColumns.Select(c => c.Value(values) switch
            {
                null => new NpgsqlParameter(c.Property, c.Type) { Value = DBNull.Value },
                var value => new NpgsqlParameter(c.Property, c.Type) { Value = value },
            })],
            ct);
        if (inserted == 1)
        {
            // 5) Attivita' nuova: giri, segmenti e punti nella stessa transazione, poi l'evento ActivityStored.
            await WriteChildrenAsync(values.Id, data, ct);
            await PublishAsync(userId, envelope.CorrelationId, values.Id, isNew: true, ct);
            return;
        }

        // 6) Gia' presente (stessa chiave): senza versione nel messaggio nulla cambia (nessun errore, nessun figlio in piu').
        if (version is not { } newVersion)
        {
            return;
        }

        var existing = await db.Activities
            .Where(a => a.UserId == userId && a.Source == data.Source && a.ExternalId == data.ExternalId)
            .Select(a => new { a.Id, a.SourceUpdatedAt })
            .FirstOrDefaultAsync(ct);
        if (existing is null || (existing.SourceUpdatedAt is { } stored && stored >= newVersion))
        {
            return;   // non piu' recente di quanto memorizzato: nessuna regressione
        }

        await ReplaceAsync(existing.Id, data, newVersion, ct);
        await PublishAsync(userId, envelope.CorrelationId, existing.Id, isNew: false, ct);   // ActivityUpdated
    }

    /// <summary>
    /// Pubblica l'evento con la fotografia letta dai dati appena scritti e conferma nel contesto (stessa transazione del consumatore)
    /// attivita' gia' scritte, riga dell'outbox e orologio degli eventi. Solo per modifiche accettate: i rami che ignorano il
    /// messaggio escono prima e non pubblicano nulla.
    /// </summary>
    private async Task PublishAsync(Guid userId, Guid correlationId, Guid activityId, bool isNew, CancellationToken ct)
    {
        await publisher.PublishSavedAsync(userId, correlationId, activityId, isNew, ct);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }

    /// <summary>Esiste una lapide dell'attivita' o un marcatore di revoca della fonte con istante non anteriore a <paramref name="version"/>?</summary>
    private async Task<bool> IsSupersededAsync(Guid userId, ActivityImported data, DateTimeOffset version, CancellationToken ct)
    {
        var source = data.Source;
        var externalId = data.ExternalId;
        return await db.Tombstones.AnyAsync(
                t => t.UserId == userId && t.Source == source && t.ExternalId == externalId && t.DeletedAt >= version, ct)
            || await db.SourceRevocations.AnyAsync(
                r => r.UserId == userId && r.Source == source && r.RevokedAt >= version, ct);
    }

    /// <summary>
    /// Sostituisce riepilogo, giri, stream e segmenti di un'attivita' esistente (REQ-019): tutto nella transazione del consumatore,
    /// quindi o si vede lo stato nuovo per intero o resta il precedente. <c>id</c>, chiave e <c>created_at</c> non cambiano.
    /// </summary>
    private async Task ReplaceAsync(Guid activityId, ActivityImported data, DateTimeOffset version, CancellationToken ct)
    {
        var sport = data.Sport;
        var startTime = data.StartTime.ToUniversalTime();
        var summary = data.Summary;
        await db.Activities.Where(a => a.Id == activityId).ExecuteUpdateAsync(
            set => set
                .SetProperty(a => a.Sport, sport)
                .SetProperty(a => a.StartTime, startTime)
                .SetProperty(a => a.ElapsedSeconds, data.ElapsedSeconds)
                .SetProperty(a => a.MovingSeconds, data.MovingSeconds)
                .SetProperty(a => a.DistanceMeters, data.DistanceMeters)
                .SetProperty(a => a.ElevationGainMeters, data.ElevationGainMeters)
                .SetProperty(a => a.AvgHeartRate, summary.AvgHeartRate)
                .SetProperty(a => a.MaxHeartRate, summary.MaxHeartRate)
                .SetProperty(a => a.AvgPowerWatts, summary.AvgPowerWatts)
                .SetProperty(a => a.AvgCadence, summary.AvgCadence)
                .SetProperty(a => a.SourceUpdatedAt, version),
            ct);

        // Figli vecchi via (i punti dello stream non hanno chiave esterna), poi quelli nuovi.
        await db.Laps.Where(l => l.ActivityId == activityId).ExecuteDeleteAsync(ct);
        await db.SegmentEfforts.Where(s => s.ActivityId == activityId).ExecuteDeleteAsync(ct);
        await db.Database.ExecuteSqlRawAsync(
            "DELETE FROM " + StreamWriter.TableName + " WHERE activity_id = @activityId",
            [new NpgsqlParameter("activityId", activityId)],
            ct);

        await WriteChildrenAsync(activityId, data, ct);
    }

    /// <summary>Scrive giri, segmenti (<c>SaveChanges</c>) e punti dello stream (COPY) di un'attivita' appena inserita o svuotata.</summary>
    private async Task WriteChildrenAsync(Guid activityId, ActivityImported data, CancellationToken ct)
    {
        if (data.Laps.Count > 0)
        {
            db.Laps.AddRange(data.Laps.Select(lap => new ActivityLap
            {
                Id = Guid.NewGuid(),
                ActivityId = activityId,
                StartTime = lap.StartTime.ToUniversalTime(),
                ElapsedSeconds = lap.ElapsedSeconds,
                DistanceMeters = lap.DistanceMeters,
            }));
        }

        if (data.Segments is { Count: > 0 } segments)
        {
            db.SegmentEfforts.AddRange(segments.Select(segment => new ActivitySegmentEffort
            {
                Id = Guid.NewGuid(),
                ActivityId = activityId,
                ExternalSegmentId = segment.ExternalSegmentId,
                Name = segment.Name,
                DistanceMeters = segment.DistanceMeters,
                ElapsedSeconds = segment.ElapsedSeconds,
                StartOffsetSeconds = segment.StartOffsetSeconds,
                EndOffsetSeconds = segment.EndOffsetSeconds,
                PrRank = (short?)segment.PrRank,
                KomRank = (short?)segment.KomRank,
            }));
        }

        if (db.ChangeTracker.HasChanges())
        {
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }

        await streamWriter.WriteAsync(activityId, data.StartTime, data.Stream, ct);
    }

    /// <summary>
    /// SQL dell'<c>INSERT</c> costruito dai metadati del modello EF (schema, tabella e colonne non sono scritti a mano) e messo in
    /// cache: il modello e' lo stesso per tutta la vita del processo. I parametri si chiamano come le proprieta'.
    /// </summary>
    private static string InsertSql(ActivitiesDbContext db)
    {
        if (_insertSql is { } cached)
        {
            return cached;
        }

        var entity = db.Model.FindEntityType(typeof(Activity))
            ?? throw new InvalidOperationException($"{nameof(Activity)} non e' mappata nel modello di {nameof(ActivitiesDbContext)}.");
        var tableName = entity.GetTableName() ?? throw new InvalidOperationException($"{nameof(Activity)} non e' mappata su una tabella.");
        var store = StoreObjectIdentifier.Table(tableName, entity.GetSchema());
        var sql = db.GetService<ISqlGenerationHelper>();

        string Column(string propertyName)
        {
            IProperty property = entity.FindProperty(propertyName)
                ?? throw new InvalidOperationException($"Proprieta' {propertyName} non mappata.");
            return sql.DelimitIdentifier(
                property.GetColumnName(store) ?? throw new InvalidOperationException($"Proprieta' {propertyName} senza colonna."));
        }

        var table = sql.DelimitIdentifier(tableName, entity.GetSchema());
        _insertSql =
            $"INSERT INTO {table} ({string.Join(", ", InsertColumns.Select(c => Column(c.Property)))}) "
            + $"VALUES ({string.Join(", ", InsertColumns.Select(c => "@" + c.Property))}) "
            + $"ON CONFLICT ({string.Join(", ", ConflictProperties.Select(Column))}) DO NOTHING";
        return _insertSql;
    }
}
