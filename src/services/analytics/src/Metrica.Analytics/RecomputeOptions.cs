using Microsoft.Extensions.Options;

namespace Metrica.Analytics;

/// <summary>
/// Opzioni del ricalcolo in background (sezione <c>Recompute</c>; REQ-021, REQ-022; DEC-010). Validate all'avvio: una chiave sconosciuta
/// (un refuso), un valore non valido o fuori intervallo fanno fallire l'avvio con un messaggio che nomina la chiave.
/// </summary>
public sealed class RecomputeOptions
{
    public const string SectionName = "Recompute";

    public const int DefaultBatchSize = 25;
    public const int MaxBatchSize = 500;
    public const int DefaultPollSeconds = 5;
    public const int MaxPollSeconds = 3600;
    public const int DefaultLeaseSeconds = 120;
    public const int MinLeaseSeconds = 30;
    public const int MaxLeaseSeconds = 86_400;
    public const int DefaultRetentionDays = 30;
    public const int MaxRetentionDays = 3650;
    public const int DefaultMaintenanceSeconds = 3600;
    public const int MinMaintenanceSeconds = 10;
    public const int MaxMaintenanceSeconds = 86_400;

    /// <summary>Se <c>false</c> il servizio non fa nulla: non legge ne' scrive il database. Predefinito: acceso.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Attivita' per lotto, da 1 a <see cref="MaxBatchSize"/>. Il lotto e' l'unita' di lettura dei candidati e di ripresa dopo
    /// un'interruzione; ogni attivita' ha comunque una transazione propria (vedi <see cref="RecomputeProcessor"/>).
    /// </summary>
    public int BatchSize { get; set; } = DefaultBatchSize;

    /// <summary>Attesa tra due controlli quando non c'e' lavoro, da 1 a <see cref="MaxPollSeconds"/> secondi.</summary>
    public int PollSeconds { get; set; } = DefaultPollSeconds;

    /// <summary>
    /// Durata del lease: un lavoro <c>running</c> il cui <c>updated_at</c> (battito, aggiornato a ogni attivita') e' piu' vecchio di cosi'
    /// e' considerato abbandonato (crash) e puo' essere ripreso da un altro ciclo. Deve superare con ampio margine il tempo della singola
    /// attivita' piu' grande e il battito tra due attivita' (minimo 30 s: sotto, una GC o un picco di carico farebbero scadere un lease vivo);
    /// da <see cref="MinLeaseSeconds"/> a <see cref="MaxLeaseSeconds"/> secondi.
    /// </summary>
    public int LeaseSeconds { get; set; } = DefaultLeaseSeconds;

    /// <summary>
    /// Giorni dopo i quali si cancellano i lavori <c>completed</c> e i <c>failed</c> di tipo <c>algorithm-version</c> (questi ultimi cosi' si ritentano
    /// una volta ogni periodo, restando visibili nel frattempo); da 1 a <see cref="MaxRetentionDays"/>. Gli altri <c>failed</c> non si cancellano.
    /// </summary>
    public int RetentionDays { get; set; } = DefaultRetentionDays;

    /// <summary>
    /// Intervallo tra due passaggi di manutenzione (lavori per la versione dell'algoritmo, pulizia dei lavori scaduti), da
    /// <see cref="MinMaintenanceSeconds"/> a <see cref="MaxMaintenanceSeconds"/> secondi; il primo passaggio e' all'avvio, poi una volta all'ora.
    /// </summary>
    /// <remarks>
    /// <b>Deploy a rotazione.</b> Durante un rilascio con istanze di versioni diverse, un'istanza ANCORA VECCHIA (algoritmo v1) puo' prendere un lavoro
    /// <c>algorithm-version</c> creato da una nuova (v2): per lei le attivita' hanno gia' la versione corrente, quindi non elabora nulla e lo chiude
    /// <c>completed</c>. Nessun danno: alla manutenzione successiva (al massimo <see cref="MaintenanceSeconds"/> dopo, quando l'istanza nuova
    /// controlla di nuovo) le metriche v1 ancora presenti producono un nuovo lavoro, che si auto-cura.
    /// </remarks>
    public int MaintenanceSeconds { get; set; } = DefaultMaintenanceSeconds;
}

/// <summary>Validazione di <see cref="RecomputeOptions"/>: un errore per chiave, che la nomina.</summary>
public sealed class RecomputeOptionsValidator : IValidateOptions<RecomputeOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, RecomputeOptions options)
    {
        var failures = new List<string>();
        Check(failures, nameof(RecomputeOptions.BatchSize), options.BatchSize, 1, RecomputeOptions.MaxBatchSize);
        Check(failures, nameof(RecomputeOptions.PollSeconds), options.PollSeconds, 1, RecomputeOptions.MaxPollSeconds);
        Check(failures, nameof(RecomputeOptions.LeaseSeconds), options.LeaseSeconds, RecomputeOptions.MinLeaseSeconds, RecomputeOptions.MaxLeaseSeconds);
        Check(failures, nameof(RecomputeOptions.RetentionDays), options.RetentionDays, 1, RecomputeOptions.MaxRetentionDays);
        Check(
            failures, nameof(RecomputeOptions.MaintenanceSeconds), options.MaintenanceSeconds,
            RecomputeOptions.MinMaintenanceSeconds, RecomputeOptions.MaxMaintenanceSeconds);
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void Check(List<string> failures, string key, int value, int min, int max)
    {
        if (value < min || value > max)
        {
            failures.Add($"'{RecomputeOptions.SectionName}:{key}' deve essere un intero tra {min} e {max}.");
        }
    }
}
