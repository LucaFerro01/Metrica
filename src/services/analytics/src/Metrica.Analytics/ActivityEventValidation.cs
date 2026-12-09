using Metrica.Contracts;
using Metrica.Messaging;

namespace Metrica.Analytics;

/// <summary>
/// Validazione esplicita di <c>ActivityStored</c>, <c>ActivityUpdated</c> e <c>ActivityRemoved</c> PRIMA di toccare il database (REQ-005,
/// REQ-009; DEC-002). Un evento non valido lancia <see cref="EventValidationException"/>: il consumatore lo manda in DLQ al primo
/// tentativo, senza ritentativi (un valore che il database rifiuterebbe in modo deterministico sarebbe altrimenti un errore generico
/// ritentato fino a <c>MaxDeliver</c>).
/// </summary>
/// <remarks>
/// <para>Rifiuta: busta nulla, <c>Id</c> o <c>UserId</c> vuoti, <c>Version</c> diversa da <see cref="SupportedVersion"/>, <c>Type</c> diverso
/// dal nome dell'evento atteso dal consumatore, <c>Data</c> nulla, <c>OccurredAt</c> mancante o agli estremi del calendario (e' l'istante
/// con cui si ordinano gli eventi); <c>ActivityId</c> vuoto; <c>Source</c> nulla, vuota, solo spazi, oltre
/// <see cref="MaxSourceLength"/> caratteri (la colonna e' <c>varchar(32)</c>) o con caratteri che PostgreSQL non memorizza;
/// <c>ExternalId</c> con le stesse regole (al massimo <see cref="MaxKeyLength"/> caratteri); <c>Sport</c> non definito; istanti non
/// rappresentabili; numeri non finiti; <c>Summary</c>, <c>Laps</c> (o un suo elemento), <c>Stream</c> o <c>TimeOffsetSeconds</c> nulli;
/// piu' di <see cref="StreamLimits.MaxPoints"/> punti; scarti di tempo negativi o decrescenti; colonne di lunghezza diversa da quella
/// di <c>TimeOffsetSeconds</c>.</para>
/// <para>I messaggi riportano solo nomi di campo, indici e conteggi, mai valori (REQ-009, REQ-026).</para>
/// </remarks>
public static class ActivityEventValidation
{
    /// <summary>Lunghezza massima di <c>Source</c> (colonna <c>varchar(32)</c> di attivita' e lapidi).</summary>
    public const int MaxSourceLength = AnalyticsDbContext.MaxSourceLength;

    /// <summary>Lunghezza massima di <c>ExternalId</c> (colonna <c>varchar(256)</c>).</summary>
    public const int MaxKeyLength = AnalyticsDbContext.MaxExternalIdLength;

    /// <summary>Versione del contratto degli eventi che questi gestori sanno interpretare.</summary>
    public const int SupportedVersion = 1;

    /// <summary>
    /// Valida la busta di <c>ActivityStored</c> o <c>ActivityUpdated</c> (<paramref name="expectedType"/>); lancia
    /// <see cref="EventValidationException"/> alla prima violazione.
    /// </summary>
    public static void Validate(EventEnvelope<ActivitySnapshot>? envelope, string expectedType)
    {
        ValidateEnvelope(envelope, expectedType);
        var data = envelope!.Data;

        if (data.ActivityId == Guid.Empty)
        {
            throw Invalid("ActivityId e' vuoto.");
        }

        RequireKey(data.Source, nameof(ActivitySnapshot.Source), MaxSourceLength);
        RequireKey(data.ExternalId, nameof(ActivitySnapshot.ExternalId), MaxKeyLength);

        if (!Enum.IsDefined(data.Sport))
        {
            throw Invalid("Sport non e' un valore definito (run, ride, swim, other).");
        }

        RequireInstant(data.StartTime, nameof(ActivitySnapshot.StartTime));
        if (data.SourceUpdatedAt is { } version)
        {
            RequireInstant(version, nameof(ActivitySnapshot.SourceUpdatedAt));
        }

        RequireFinite(data.ElapsedSeconds, nameof(ActivitySnapshot.ElapsedSeconds));
        RequireFinite(data.MovingSeconds, nameof(ActivitySnapshot.MovingSeconds));
        RequireFinite(data.DistanceMeters, nameof(ActivitySnapshot.DistanceMeters));
        RequireFinite(data.ElevationGainMeters, nameof(ActivitySnapshot.ElevationGainMeters));

        if (data.Summary is not { } summary)
        {
            throw Invalid("Summary e' nullo.");
        }

        RequireFinite(summary.AvgHeartRate, nameof(ActivitySummary.AvgHeartRate));
        RequireFinite(summary.MaxHeartRate, nameof(ActivitySummary.MaxHeartRate));
        RequireFinite(summary.AvgPowerWatts, nameof(ActivitySummary.AvgPowerWatts));
        RequireFinite(summary.AvgCadence, nameof(ActivitySummary.AvgCadence));

        if (data.Laps is not { } laps)
        {
            throw Invalid("Laps e' nullo.");
        }

        for (var i = 0; i < laps.Count; i++)
        {
            if (laps[i] is not { } lap)
            {
                throw Invalid($"Il giro {i} e' nullo.");
            }

            RequireInstant(lap.StartTime, $"Laps[{i}].{nameof(LapData.StartTime)}");
            RequireFinite(lap.ElapsedSeconds, $"Laps[{i}].{nameof(LapData.ElapsedSeconds)}");
            RequireFinite(lap.DistanceMeters, $"Laps[{i}].{nameof(LapData.DistanceMeters)}");
        }

        ValidateStream(data.Stream);
    }

    /// <summary>Valida la busta di <c>ActivityRemoved</c>; lancia <see cref="EventValidationException"/> alla prima violazione.</summary>
    public static void Validate(EventEnvelope<ActivityRemoved>? envelope)
    {
        ValidateEnvelope(envelope, EventNames.ActivityRemoved);
        var data = envelope!.Data;

        if (data.ActivityId == Guid.Empty)
        {
            throw Invalid("ActivityId e' vuoto.");
        }

        RequireKey(data.Source, nameof(ActivityRemoved.Source), MaxSourceLength);
        RequireKey(data.ExternalId, nameof(ActivityRemoved.ExternalId), MaxKeyLength);
    }

    private static void ValidateEnvelope<T>(EventEnvelope<T>? envelope, string expectedType)
    {
        if (envelope is null)
        {
            throw Invalid("La busta dell'evento e' nulla.");
        }

        if (envelope.Id == Guid.Empty)
        {
            throw Invalid("L'Id della busta e' vuoto.");
        }

        if (envelope.UserId == Guid.Empty)
        {
            throw Invalid("Lo UserId della busta e' vuoto.");
        }

        // Una versione o un tipo diversi non vanno interpretati con la semantica v1 (salvataggio silenzioso di dati sbagliati).
        if (envelope.Version != SupportedVersion)
        {
            throw Invalid($"La versione della busta non e' supportata (attesa {SupportedVersion}).");
        }

        if (!string.Equals(envelope.Type, expectedType, StringComparison.Ordinal))
        {
            throw Invalid($"Il tipo della busta non e' {expectedType}.");
        }

        if (envelope.Data is null)
        {
            throw Invalid("Data e' nulla.");
        }

        RequireInstant(envelope.OccurredAt, nameof(EventEnvelope<T>.OccurredAt));
    }

    private static void ValidateStream(StreamColumns? stream)
    {
        if (stream is null)
        {
            throw Invalid("Stream e' nullo.");
        }

        if (stream.TimeOffsetSeconds is not { } offsets)
        {
            throw Invalid("TimeOffsetSeconds e' nullo.");
        }

        if (offsets.Count > StreamLimits.MaxPoints)
        {
            throw Invalid($"Lo stream ha {offsets.Count} punti: il massimo e' {StreamLimits.MaxPoints}.");
        }

        var previous = 0.0;
        for (var i = 0; i < offsets.Count; i++)
        {
            var offset = offsets[i];
            if (!double.IsFinite(offset) || offset < 0)
            {
                throw Invalid($"TimeOffsetSeconds non e' un numero finito non negativo al punto {i}.");
            }

            if (offset < previous)
            {
                throw Invalid($"TimeOffsetSeconds decresce al punto {i}.");
            }

            previous = offset;
        }

        RequireColumn(stream.Latitude, nameof(StreamColumns.Latitude), offsets.Count);
        RequireColumn(stream.Longitude, nameof(StreamColumns.Longitude), offsets.Count);
        RequireColumn(stream.AltitudeMeters, nameof(StreamColumns.AltitudeMeters), offsets.Count);
        RequireColumn(stream.HeartRate, nameof(StreamColumns.HeartRate), offsets.Count);
        RequireColumn(stream.PowerWatts, nameof(StreamColumns.PowerWatts), offsets.Count);
        RequireColumn(stream.SpeedMetersPerSecond, nameof(StreamColumns.SpeedMetersPerSecond), offsets.Count);
    }

    /// <summary>Colonna assente (<c>null</c>) ammessa; altrimenti della lunghezza di <c>TimeOffsetSeconds</c> e con valori finiti (o nulli).</summary>
    private static void RequireColumn(IReadOnlyList<double?>? column, string field, int expectedLength)
    {
        if (column is null)
        {
            return;
        }

        if (column.Count != expectedLength)
        {
            throw Invalid($"La colonna {field} ha {column.Count} valori: attesi {expectedLength}.");
        }

        for (var i = 0; i < column.Count; i++)
        {
            if (column[i] is { } value && !double.IsFinite(value))
            {
                throw Invalid($"La colonna {field} contiene un valore non finito al punto {i}.");
            }
        }
    }

    private static void RequireKey(string? value, string field, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw Invalid($"{field} e' nullo, vuoto o fatto di soli spazi.");
        }

        if (value.Length > maxLength)
        {
            throw Invalid($"{field} supera {maxLength} caratteri.");
        }

        if (!IsStorableText(value))
        {
            throw Invalid($"{field} contiene caratteri che il database non memorizza (NUL o surrogati isolati).");
        }
    }

    /// <summary>PostgreSQL rifiuta NUL nel testo e Npgsql rifiuta i surrogati UTF-16 isolati: ritentare non servirebbe.</summary>
    private static bool IsStorableText(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '\0' || char.IsLowSurrogate(c))
            {
                return false;
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    return false;
                }

                i++;
            }
        }

        return true;
    }

    /// <summary>Npgsql scrive gli istanti minimo e massimo di <c>DateTime</c> come -infinity/infinity: non sono istanti reali (e il predefinito di un campo mancante e' il minimo).</summary>
    private static void RequireInstant(DateTimeOffset value, string field)
    {
        if (value.UtcTicks <= DateTime.MinValue.Ticks || value.UtcTicks >= DateTime.MaxValue.Ticks)
        {
            throw Invalid($"{field} non e' un istante valido (mancante o agli estremi del calendario).");
        }
    }

    private static void RequireFinite(double value, string field)
    {
        if (!double.IsFinite(value))
        {
            throw Invalid($"{field} non e' un numero finito.");
        }
    }

    private static void RequireFinite(double? value, string field)
    {
        if (value is { } number)
        {
            RequireFinite(number, field);
        }
    }

    private static EventValidationException Invalid(string message) => new(message);
}
