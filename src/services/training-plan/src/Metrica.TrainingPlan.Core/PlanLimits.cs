namespace Metrica.TrainingPlan.Core;

/// <summary>Limiti strutturali del piano periodizzato (REQ-013, REQ-015).</summary>
public static class PlanLimits
{
    public const int MaxWeeks = 104;
    public const int MinMicrocyclesPerMesocycle = 1;
    public const int MaxMicrocyclesPerMesocycle = 6;
    public const int DaysPerMicrocycle = 7;

    public const int MaxNameLength = 120;
    public const int MaxRaceTypeLength = 60;
    public const int MaxTemplateIdLength = 64;

    /// <summary>Allenamenti per microciclo (fino a 3 al giorno): argine sulla dimensione del documento.</summary>
    public const int MaxWorkoutsPerMicrocycle = 21;

    /// <summary>Estremo superiore (incluso) del TSS settimanale obiettivo; limite di sanita' dell'input, non un consiglio.</summary>
    public const double MaxWeeklyTss = 3000;

    /// <summary>Estremo superiore (incluso) delle ore settimanali obiettivo (una settimana ha 168 ore).</summary>
    public const double MaxWeeklyHours = 100;
}
