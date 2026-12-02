using Metrica.Contracts;
using Metrica.Messaging;

namespace Metrica.Activities;

/// <summary>
/// Validazione esplicita di <c>ActivityDeleted</c> e <c>ActivitySourceRevoked</c> PRIMA di toccare il database (REQ-020, REQ-021,
/// REQ-034; DEC-005, DEC-014). Un evento non valido lancia <see cref="EventValidationException"/>: il consumatore lo manda in DLQ al
/// primo tentativo, senza ritentativi (un valore che il database rifiuterebbe in modo deterministico sarebbe altrimenti un errore
/// generico ritentato fino a <c>MaxDeliver</c>).
/// </summary>
/// <remarks>
/// <para>Rifiuta: busta nulla, <c>Id</c> o <c>UserId</c> vuoti, <c>Version</c> diversa da
/// <see cref="ActivityImportedValidation.SupportedVersion"/>, <c>Type</c> diverso dal nome dell'evento, <c>Data</c> nulla,
/// <c>OccurredAt</c> mancante o agli estremi del calendario (e' l'istante di cancellazione o di revoca che si confronta con
/// <c>SourceUpdatedAt</c>), <c>Source</c> nulla, vuota, solo spazi, oltre <see cref="MaxSourceLength"/> caratteri (la colonna di
/// lapidi e marcatori e' <c>varchar(32)</c>) o con caratteri che PostgreSQL non memorizza, <c>ExternalId</c> con le regole di
/// <see cref="ActivityImportedValidation"/> (al massimo <see cref="ActivityImportedValidation.MaxKeyLength"/> caratteri).</para>
/// <para>I messaggi riportano solo nomi di campo, mai valori (REQ-034).</para>
/// </remarks>
public static class ActivitySourceEventsValidation
{
    /// <summary>Lunghezza massima di <c>Source</c> negli eventi di cancellazione e revoca (colonna <c>varchar(32)</c>).</summary>
    public const int MaxSourceLength = ActivitiesDbContext.MaxSourceLength;

    /// <summary>Valida la busta di <see cref="ActivityDeleted"/>; lancia <see cref="EventValidationException"/> alla prima violazione.</summary>
    public static void Validate(EventEnvelope<ActivityDeleted>? envelope)
    {
        ValidateEnvelope(envelope, EventNames.ActivityDeleted);
        var data = envelope!.Data;
        ActivityImportedValidation.RequireKey(data.Source, nameof(ActivityDeleted.Source), MaxSourceLength);
        ActivityImportedValidation.RequireKey(data.ExternalId, nameof(ActivityDeleted.ExternalId));
    }

    /// <summary>Valida la busta di <see cref="ActivitySourceRevoked"/>; lancia <see cref="EventValidationException"/> alla prima violazione.</summary>
    public static void Validate(EventEnvelope<ActivitySourceRevoked>? envelope)
    {
        ValidateEnvelope(envelope, EventNames.ActivitySourceRevoked);
        ActivityImportedValidation.RequireKey(envelope!.Data.Source, nameof(ActivitySourceRevoked.Source), MaxSourceLength);
    }

    private static void ValidateEnvelope<T>(EventEnvelope<T>? envelope, string expectedType)
    {
        if (envelope is null)
        {
            throw ActivityImportedValidation.Invalid("La busta dell'evento e' nulla.");
        }

        if (envelope.Id == Guid.Empty)
        {
            throw ActivityImportedValidation.Invalid("L'Id della busta e' vuoto.");
        }

        if (envelope.UserId == Guid.Empty)
        {
            throw ActivityImportedValidation.Invalid("Lo UserId della busta e' vuoto.");
        }

        // Come per ActivityImported (DEC-005): una versione o un tipo diversi non vanno interpretati con la semantica v1.
        if (envelope.Version != ActivityImportedValidation.SupportedVersion)
        {
            throw ActivityImportedValidation.Invalid($"La versione della busta non e' supportata (attesa {ActivityImportedValidation.SupportedVersion}).");
        }

        if (!string.Equals(envelope.Type, expectedType, StringComparison.Ordinal))
        {
            throw ActivityImportedValidation.Invalid($"Il tipo della busta non e' {expectedType}.");
        }

        if (envelope.Data is null)
        {
            throw ActivityImportedValidation.Invalid("Data e' nulla.");
        }

        ActivityImportedValidation.RequireInstant(envelope.OccurredAt, nameof(EventEnvelope<T>.OccurredAt));
    }
}
