using Microsoft.Extensions.Options;

namespace Metrica.TrainingPlan;

/// <summary>Opzioni del confronto dei piani (sezione <c>Plans</c>).</summary>
internal sealed class PlanComparisonOptions
{
    public const string SectionName = "Plans";

    /// <summary>Tempo massimo TOTALE, in secondi, per tutte le chiamate ai riepiloghi di analytics di un confronto.</summary>
    public double SummariesDeadlineSeconds { get; set; } = 20;

    /// <summary>Tetto della scadenza complessiva, in secondi (oltre, una richiesta resterebbe appesa piu' del timeout del gateway).</summary>
    public const double MaxSummariesDeadlineSeconds = 300;
}

/// <summary>
/// Validazione di <see cref="PlanComparisonOptions"/> all'avvio (<c>ValidateOnStart</c>): <c>Plans:SummariesDeadlineSeconds</c> deve essere un numero
/// finito maggiore di 0 e al massimo <see cref="PlanComparisonOptions.MaxSummariesDeadlineSeconds"/>. Il messaggio nomina la chiave e mai il valore.
/// </summary>
internal sealed class PlanComparisonOptionsValidator : IValidateOptions<PlanComparisonOptions>
{
    public ValidateOptionsResult Validate(string? name, PlanComparisonOptions options)
    {
        var seconds = options.SummariesDeadlineSeconds;
        return double.IsFinite(seconds) && seconds > 0 && seconds <= PlanComparisonOptions.MaxSummariesDeadlineSeconds
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(
                $"{PlanComparisonOptions.SectionName}:{nameof(PlanComparisonOptions.SummariesDeadlineSeconds)} deve essere maggiore di 0 e al massimo {PlanComparisonOptions.MaxSummariesDeadlineSeconds:0} secondi.");
    }
}
