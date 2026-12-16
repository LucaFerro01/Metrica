namespace Metrica.TrainingPlan;

/// <summary>Opzioni del confronto dei piani (sezione <c>Plans</c>).</summary>
internal sealed class PlanComparisonOptions
{
    public const string SectionName = "Plans";

    /// <summary>Tempo massimo TOTALE, in secondi, per tutte le chiamate ai riepiloghi di analytics di un confronto.</summary>
    public double SummariesDeadlineSeconds { get; set; } = 20;
}
