namespace Metrica.Ingestion.Jobs;

/// <summary>
/// Lavoro della coda durevole (tabella <c>sync_jobs</c>, DEC-006). <see cref="Payload"/> e' JSON scelto dal tipo di lavoro
/// (<see cref="Kind"/>): contiene solo identificativi, mai token, URL con query o contenuti delle attivita'.
/// </summary>
public sealed class SyncJob
{
    public Guid Id { get; set; }

    /// <summary>Proprietario del lavoro; assente per i lavori che non appartengono a un utente (non si annullano per utente).</summary>
    public Guid? UserId { get; set; }

    /// <summary>Sincronizzazione (recupero storico) di cui il lavoro fa parte: i lavori del webhook non la portano (DEC-018).</summary>
    public Guid? SyncId { get; set; }

    /// <summary>Tipo di lavoro: sceglie l'<see cref="ISyncJobHandler"/> (al massimo 32 caratteri).</summary>
    public required string Kind { get; set; }

    public required string Payload { get; set; }

    /// <summary>Priorita': il valore piu' BASSO passa per primo (<see cref="SyncJobPriority"/>).</summary>
    public short Priority { get; set; }

    /// <summary>Uno dei valori di <see cref="SyncJobStates"/>.</summary>
    public required string State { get; set; }

    /// <summary>Tentativi consumati, compreso quello in corso (si incrementa a ogni prenotazione; una pausa per i limiti lo restituisce).</summary>
    public int Attempts { get; set; }

    /// <summary>Non prima di questo istante il lavoro in coda puo' essere prenotato (backoff, pausa del limitatore).</summary>
    public DateTimeOffset NextAttemptAt { get; set; }

    /// <summary>Scadenza della prenotazione (lease) del lavoro in corso: oltre, un altro worker puo' riprenderlo.</summary>
    public DateTimeOffset? LockedUntil { get; set; }

    /// <summary>Chiave di deduplica: due lavori <c>queued</c> con la stessa chiave non coesistono; uno <c>running</c> non blocca un nuovo accodamento.</summary>
    public string? DedupKey { get; set; }

    /// <summary>Codice breve dell'ultimo errore (tipo di eccezione o codice fisso): mai un messaggio, un URL o un token.</summary>
    public string? LastErrorCode { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Stati di un <see cref="SyncJob"/> (colonna <c>state</c>).</summary>
public static class SyncJobStates
{
    public const string Queued = "queued";

    public const string Running = "running";

    public const string Succeeded = "succeeded";

    /// <summary>Tentativi esauriti o errore non ritentabile: il lavoro non riparte da solo (nessuno strumento di reinvio: residuo di DEC-006).</summary>
    public const string Failed = "failed";

    public const string Cancelled = "cancelled";
}

/// <summary>Priorita' dei lavori: l'ordinamento e' crescente, il valore piu' basso va per primo (REQ-012).</summary>
public static class SyncJobPriority
{
    /// <summary>Eventi del webhook: passano davanti al recupero storico.</summary>
    public const short High = 0;

    /// <summary>Recupero storico.</summary>
    public const short Low = 100;
}
