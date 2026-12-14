using Microsoft.Extensions.Options;

namespace Metrica.Activities;

/// <summary>
/// Opzioni della ripubblicazione dello storico (sezione <c>Republish</c>, DEC-005): spenta di default. Validate all'avvio: una chiave
/// sconosciuta (un refuso), un valore non valido o fuori intervallo fanno fallire l'avvio con un messaggio che nomina la chiave.
/// </summary>
public sealed class RepublishOptions
{
    public const string SectionName = "Republish";

    /// <summary>Attivita' massime per lotto (tetto di <see cref="BatchSize"/>).</summary>
    public const int MaxBatchSize = 100;

    /// <summary>Valore predefinito di <see cref="BatchSize"/>.</summary>
    public const int DefaultBatchSize = 20;

    /// <summary>Valore predefinito di <see cref="MaxBatchBytes"/>: 16 MiB.</summary>
    public const long DefaultMaxBatchBytes = 16L * 1024 * 1024;

    /// <summary>Se <c>false</c> (predefinito) il servizio non fa nulla: non legge ne' scrive il database.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Numero del giro. Un valore diverso da quello salvato in <c>republish_state</c> fa ricominciare lo scorrimento da capo; lo stesso
    /// valore di un giro concluso non fa nulla. Entra negli id degli eventi (<c>ForActivityRepublished</c>): un giro nuovo pubblica id nuovi.
    /// </summary>
    public int Round { get; set; } = 1;

    /// <summary>Attivita' per lotto e per transazione, da 1 a <see cref="MaxBatchSize"/>.</summary>
    public int BatchSize { get; set; } = DefaultBatchSize;

    /// <summary>
    /// Somma dei payload degli eventi oltre la quale il lotto termina (il lotto pubblica comunque almeno una attivita'). Deve essere almeno
    /// quanto la singola attivita' piu' grande (fino a circa 8 MiB con uno stream di 100.000 punti): con un valore minore ogni lotto contiene una sola attivita'.
    /// </summary>
    public long MaxBatchBytes { get; set; } = DefaultMaxBatchBytes;
}

/// <summary>Validazione di <see cref="RepublishOptions"/>: un errore per chiave, che la nomina.</summary>
public sealed class RepublishOptionsValidator : IValidateOptions<RepublishOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, RepublishOptions options)
    {
        var failures = new List<string>();
        if (options.Round < 1)
        {
            failures.Add($"'{RepublishOptions.SectionName}:{nameof(RepublishOptions.Round)}' deve essere un intero maggiore o uguale a 1.");
        }

        if (options.BatchSize is < 1 or > RepublishOptions.MaxBatchSize)
        {
            failures.Add($"'{RepublishOptions.SectionName}:{nameof(RepublishOptions.BatchSize)}' deve essere un intero tra 1 e {RepublishOptions.MaxBatchSize}.");
        }

        if (options.MaxBatchBytes < 1)
        {
            failures.Add($"'{RepublishOptions.SectionName}:{nameof(RepublishOptions.MaxBatchBytes)}' deve essere un intero maggiore o uguale a 1.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
