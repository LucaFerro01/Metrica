namespace Metrica.Contracts;

/// <summary>
/// Nomi di eventi, subject e stream JetStream condivisi tra i servizi.
/// </summary>
public static class EventNames
{
    /// <summary>Nome dell'evento di importazione di un'attivita' (versione 1).</summary>
    public const string ActivityImported = "ActivityImported";

    /// <summary>Subject su cui ingestion pubblica <see cref="ActivityImported"/>.</summary>
    public const string ActivityImportedSubject = "ingestion.activity.imported";

    /// <summary>Nome dell'evento di cancellazione di un'attivita' nella sorgente (versione 1).</summary>
    public const string ActivityDeleted = "ActivityDeleted";

    /// <summary>Subject su cui ingestion pubblica <see cref="ActivityDeleted"/>.</summary>
    public const string ActivityDeletedSubject = "ingestion.activity.deleted";

    /// <summary>Nome dell'evento di revoca di una fonte di attivita' (versione 1).</summary>
    public const string ActivitySourceRevoked = "ActivitySourceRevoked";

    /// <summary>Subject su cui ingestion pubblica <see cref="ActivitySourceRevoked"/>.</summary>
    public const string ActivitySourceRevokedSubject = "ingestion.activity-source.revoked";

    /// <summary>Nome dell'evento di salvataggio di una nuova attivita' in activities (versione 1, payload <see cref="ActivitySnapshot"/>).</summary>
    public const string ActivityStored = "ActivityStored";

    /// <summary>Subject su cui activities pubblica <see cref="ActivityStored"/>.</summary>
    public const string ActivityStoredSubject = "activities.activity.stored";

    /// <summary>Nome dell'evento di aggiornamento di un'attivita' in activities (versione 1, payload <see cref="ActivitySnapshot"/>).</summary>
    public const string ActivityUpdated = "ActivityUpdated";

    /// <summary>Subject su cui activities pubblica <see cref="ActivityUpdated"/>.</summary>
    public const string ActivityUpdatedSubject = "activities.activity.updated";

    /// <summary>Nome dell'evento di cancellazione di un'attivita' da activities (versione 1, payload <see cref="ActivityRemoved"/>; diverso da <see cref="ActivityDeleted"/> di ingestion).</summary>
    public const string ActivityRemoved = "ActivityRemoved";

    /// <summary>Subject su cui activities pubblica <see cref="ActivityRemoved"/> (nota: termina con "deleted", distinto da <see cref="ActivityDeletedSubject"/>).</summary>
    public const string ActivityRemovedSubject = "activities.activity.deleted";

    /// <summary>Nome dell'evento di registrazione di un utente (versione 1).</summary>
    public const string UserRegistered = "UserRegistered";

    /// <summary>Subject su cui identity pubblica <see cref="UserRegistered"/>.</summary>
    public const string UserRegisteredSubject = "identity.user.registered";

    /// <summary>Nome dell'evento di collegamento di un provider esterno (versione 1).</summary>
    public const string ConnectionLinked = "ConnectionLinked";

    /// <summary>Subject su cui identity pubblica <see cref="ConnectionLinked"/>.</summary>
    public const string ConnectionLinkedSubject = "identity.connection.linked";

    /// <summary>Nome dell'evento di scollegamento di un provider esterno (versione 1).</summary>
    public const string ConnectionRevoked = "ConnectionRevoked";

    /// <summary>Subject su cui identity pubblica <see cref="ConnectionRevoked"/>.</summary>
    public const string ConnectionRevokedSubject = "identity.connection.revoked";

    /// <summary>Nome dello stream degli eventi.</summary>
    public const string EventsStream = "EVENTS";

    /// <summary>Nome dello stream dei messaggi falliti.</summary>
    public const string DlqStream = "DLQ";

    /// <summary>
    /// Subject dello stream <see cref="EventsStream"/>: prefissi espliciti dei servizi, non un pattern
    /// generico (si sovrapporrebbe a <see cref="DlqStreamSubjects"/>).
    /// </summary>
    public static readonly string[] EventsStreamSubjects =
        ["identity.>", "ingestion.>", "activities.>", "analytics.>", "training-plan.>"];

    /// <summary>Subject dello stream <see cref="DlqStream"/>.</summary>
    public static readonly string[] DlqStreamSubjects = ["dlq.>"];
}

/// <summary>
/// Limiti del contratto.
/// </summary>
public static class StreamLimits
{
    /// <summary>Numero massimo di punti dello stream in un evento (DEC-012).</summary>
    public const int MaxPoints = 100_000;
}
