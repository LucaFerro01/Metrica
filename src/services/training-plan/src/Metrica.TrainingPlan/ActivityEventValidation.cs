using Metrica.Contracts;
using Metrica.Messaging;

namespace Metrica.TrainingPlan;

/// <summary>
/// Validazione esplicita di <c>ActivityStored</c>, <c>ActivityUpdated</c> e <c>ActivityRemoved</c> PRIMA di toccare il database (REQ-022; DEC-010).
/// Un evento non valido lancia <see cref="EventValidationException"/>: il consumatore lo manda in DLQ al primo tentativo, senza ritentativi
/// (un valore che il database rifiuterebbe in modo deterministico sarebbe altrimenti ritentato fino a <c>MaxDeliver</c>).
/// </summary>
/// <remarks>
/// <para>Le regole della busta e delle chiavi sono quelle di <c>analytics</c>: busta nulla, <c>Id</c> o <c>UserId</c> vuoti, <c>Version</c>
/// diversa da <see cref="SupportedVersion"/>, <c>Type</c> diverso dal nome dell'evento atteso, <c>Data</c> nulla, <c>OccurredAt</c> mancante o
/// agli estremi del calendario (e' l'istante con cui si ordinano gli eventi); <c>ActivityId</c> vuoto; <c>Source</c> e <c>ExternalId</c> nulle,
/// vuote, solo spazi, troppo lunghe o con caratteri che PostgreSQL non memorizza.</para>
/// <para>In piu', solo per <c>ActivityStored</c> e <c>ActivityUpdated</c> e solo sui campi che il servizio conserva: <c>Sport</c> non definito,
/// <c>StartTime</c> non rappresentabile, durate e distanza non finite o NEGATIVE. Lo stream, i giri e il riepilogo non si leggono: il servizio
/// non li conserva (DEC-010).</para>
/// <para>I messaggi riportano solo nomi di campo, mai valori (dati sulla salute).</para>
/// </remarks>
public static class ActivityEventValidation
{
    /// <summary>Lunghezza massima di <c>Source</c> (come <c>activities</c> e <c>analytics</c>: <c>varchar(32)</c>).</summary>
    public const int MaxSourceLength = 32;

    /// <summary>Lunghezza massima di <c>ExternalId</c> (come <c>activities</c> e <c>analytics</c>: <c>varchar(256)</c>).</summary>
    public const int MaxKeyLength = 256;

    /// <summary>Versione del contratto degli eventi che questi gestori sanno interpretare.</summary>
    public const int SupportedVersion = 1;

    /// <summary>Valida la busta di <c>ActivityStored</c> o <c>ActivityUpdated</c> (<paramref name="expectedType"/>); lancia <see cref="EventValidationException"/> alla prima violazione.</summary>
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
        RequireNonNegative(data.ElapsedSeconds, nameof(ActivitySnapshot.ElapsedSeconds));
        RequireNonNegative(data.MovingSeconds, nameof(ActivitySnapshot.MovingSeconds));
        RequireNonNegative(data.DistanceMeters, nameof(ActivitySnapshot.DistanceMeters));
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

    private static void RequireNonNegative(double value, string field)
    {
        if (!double.IsFinite(value) || value < 0)
        {
            throw Invalid($"{field} non e' un numero finito non negativo.");
        }
    }

    private static EventValidationException Invalid(string message) => new(message);
}
