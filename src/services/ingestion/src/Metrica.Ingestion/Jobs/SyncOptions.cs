namespace Metrica.Ingestion.Jobs;

/// <summary>
/// Opzioni della sincronizzazione (sezione <c>Sync</c>), validate all'avvio: una chiave sconosciuta (un refuso) o un valore fuori
/// intervallo fanno fallire l'avvio con un messaggio che nomina la chiave, mai ignorati in silenzio.
/// </summary>
/// <remarks>
/// <see cref="Enabled"/> vale <c>false</c> se non configurato: finche' non e' acceso esplicitamente, il <c>JobWorker</c> non
/// preleva alcun lavoro e nessun altro servizio della sincronizzazione parte (gli host esistenti e i loro test non cambiano
/// comportamento). I file <c>appsettings*.json</c> non lo accendono: va attivato dalla configurazione dell'ambiente.
/// </remarks>
public sealed class SyncOptions
{
    public const string SectionName = "Sync";

    public const int DefaultHistoryMonths = 12;
    public const int MaxHistoryMonths = 12;
    public const int DefaultPageSize = 100;
    public const int MaxPageSize = 200;
    public const int DefaultMaxAttempts = 5;
    public const int MaxMaxAttempts = 20;
    public const int DefaultBackoffBaseSeconds = 30;
    public const int DefaultBackoffMaxSeconds = 3_600;
    public const int MaxBackoffSeconds = 86_400;
    public const int DefaultLeaseSeconds = 120;
    public const int MinLeaseSeconds = 3;
    public const int MaxLeaseSeconds = 3_600;
    public const int DefaultPollIntervalMs = 1_000;
    public const int MaxPollIntervalMs = 60_000;

    /// <summary>Accende il <c>JobWorker</c> (<c>Sync:Enabled</c>, predefinito <c>false</c>).</summary>
    public bool Enabled { get; set; }

    /// <summary>Mesi di storico da recuperare (<c>Sync:HistoryMonths</c>, da 1 a 12, predefinito 12).</summary>
    public int HistoryMonths { get; set; } = DefaultHistoryMonths;

    /// <summary>Attivita' per pagina dell'elenco di Strava (<c>Sync:PageSize</c>, da 1 a 200, predefinito 100).</summary>
    public int PageSize { get; set; } = DefaultPageSize;

    /// <summary>Tentativi massimi di un lavoro prima dello stato <c>failed</c> (<c>Sync:MaxAttempts</c>, da 1 a 20, predefinito 5).</summary>
    public int MaxAttempts { get; set; } = DefaultMaxAttempts;

    /// <summary>Attesa dopo il primo tentativo fallito; raddoppia a ogni tentativo (<c>Sync:BackoffBaseSeconds</c>, da 1 a 86.400, predefinito 30).</summary>
    public int BackoffBaseSeconds { get; set; } = DefaultBackoffBaseSeconds;

    /// <summary>Tetto dell'attesa tra due tentativi (<c>Sync:BackoffMaxSeconds</c>, non meno della base, fino a 86.400, predefinito 3.600).</summary>
    public int BackoffMaxSeconds { get; set; } = DefaultBackoffMaxSeconds;

    /// <summary>Durata della prenotazione di un lavoro (<c>Sync:LeaseSeconds</c>, da 3 a 3.600, predefinito 120): il worker la rinnova ogni terzo della durata finche' lavora (con meno di 3 s il rinnovo non farebbe in tempo).</summary>
    public int LeaseSeconds { get; set; } = DefaultLeaseSeconds;

    /// <summary>Pausa tra due letture della coda vuota (<c>Sync:PollIntervalMs</c>, da 10 a 60.000, predefinito 1.000).</summary>
    public int PollIntervalMs { get; set; } = DefaultPollIntervalMs;
}
