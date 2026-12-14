namespace Metrica.TrainingPlan.Core;

/// <summary>Limiti e regole di compatibilita' del modello degli step (REQ-002, REQ-008, REQ-042).</summary>
public static class WorkoutLimits
{
    public const int MaxNameLength = 120;
    public const int MaxLabelLength = 200;

    /// <summary>Step totali per template, contati senza espandere le ripetizioni (REQ-042).</summary>
    public const int MaxSteps = 200;

    public const int MinRepetitions = 2;
    public const int MaxRepetitions = 99;

    /// <summary>Livelli massimi di blocchi ripetuti annidati.</summary>
    public const int MaxRepeatLevels = 2;

    public const double MaxTimeSeconds = 86_400 * 2;
    public const double MaxDistanceMeters = 1_000_000;

    /// <summary>Estremo superiore (incluso) di una percentuale di soglia; l'estremo inferiore e' escluso.</summary>
    public const double MaxPercent = 300;

    /// <summary>Numero di zone del modello di <c>analytics</c> (Formulas.Zones): FC 5, potenza 7, ritmo di corsa 5, ritmo di nuoto 5. Un test lo confronta con le formule.</summary>
    public static int ZoneCount(ZoneMetric metric) => metric switch
    {
        ZoneMetric.Hr => 5,
        ZoneMetric.Power => 7,
        ZoneMetric.RunPace => 5,
        ZoneMetric.SwimPace => 5,
        _ => 0,
    };

    /// <summary>Unita' ammesse per sport: corsa bpm, s/km, m/s; bici watt, bpm, m/s; nuoto s/100m, bpm, m/s.</summary>
    public static bool IsUnitCompatible(WorkoutSport sport, TargetUnit unit) => (sport, unit) switch
    {
        (WorkoutSport.Run, TargetUnit.Bpm or TargetUnit.SecondsPerKm or TargetUnit.MetersPerSecond) => true,
        (WorkoutSport.Ride, TargetUnit.Watt or TargetUnit.Bpm or TargetUnit.MetersPerSecond) => true,
        (WorkoutSport.Swim, TargetUnit.SecondsPer100m or TargetUnit.Bpm or TargetUnit.MetersPerSecond) => true,
        _ => false,
    };

    /// <summary>Grandezze relative ammesse per sport: FC per tutti, potenza per la bici, ritmo di corsa per la corsa, ritmo di nuoto per il nuoto.</summary>
    public static bool IsMetricCompatible(WorkoutSport sport, ZoneMetric metric) => (sport, metric) switch
    {
        (WorkoutSport.Run or WorkoutSport.Ride or WorkoutSport.Swim, ZoneMetric.Hr) => true,
        (WorkoutSport.Ride, ZoneMetric.Power) => true,
        (WorkoutSport.Run, ZoneMetric.RunPace) => true,
        (WorkoutSport.Swim, ZoneMetric.SwimPace) => true,
        _ => false,
    };
}
