namespace Metrica.TrainingPlan.Core;

/// <summary>
/// Default del taper (REQ-016): riduzione del volume del 50% su 14 giorni, massimo 21 giorni, riduzione consentita dal 30% al 70%, intensita' e frequenza invariate.
/// </summary>
public static class TaperDefaults
{
    public const double ReductionPercent = 50;
    public const int DurationDays = 14;
    public const int MaxDurationDays = 21;
    public const double MinReductionPercent = 30;
    public const double MaxReductionPercent = 70;

    /// <summary>Intensita' del taper: invariata rispetto alla fase precedente (nessuna riduzione).</summary>
    public const bool IntensityUnchanged = true;

    /// <summary>Frequenza degli allenamenti nel taper: invariata rispetto alla fase precedente.</summary>
    public const bool FrequencyUnchanged = true;

    /// <summary>Fonte e natura dei default, da mostrare nella spiegazione (REQ-016).</summary>
    public const string Explanation =
        "Taper di default: riduzione del volume del 50% su 14 giorni, con intensita' e frequenza invariate; durata massima 21 giorni, riduzione modificabile tra 30% e 70%. " +
        "Fonte: convenzione di allenamento basata sulle meta-analisi sul tapering richiamate dai requisiti del progetto (REQ-016); " +
        "e' una convenzione, non soglia di sicurezza ne' una regola validata, e non e' un consiglio medico.";
}
