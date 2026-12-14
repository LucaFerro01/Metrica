namespace Metrica.TrainingPlan.Core;

/// <summary>
/// Conversioni tra velocita' (m/s) e ritmi: <c>s/km = 1000 / v</c>, <c>s/100 m = 100 / v</c> (e inverse). Le funzioni sono pure e
/// protette: un ingresso non finito, zero o negativo (o un risultato non finito) da' <c>null</c>, mai infinito o NaN.
/// </summary>
public static class UnitConversions
{
    public const double MetersPerKm = 1000;
    public const double MetersPer100m = 100;

    public static double? MetersPerSecondToSecondsPerKm(double metersPerSecond) => Invert(MetersPerKm, metersPerSecond);

    public static double? SecondsPerKmToMetersPerSecond(double secondsPerKm) => Invert(MetersPerKm, secondsPerKm);

    public static double? MetersPerSecondToSecondsPer100m(double metersPerSecond) => Invert(MetersPer100m, metersPerSecond);

    public static double? SecondsPer100mToMetersPerSecond(double secondsPer100m) => Invert(MetersPer100m, secondsPer100m);

    /// <summary>Velocita' in m/s di un valore in unita' di velocita' o ritmo; <c>null</c> per watt e bpm o se il valore non e' valido.</summary>
    public static double? ToMetersPerSecond(TargetUnit unit, double value) => unit switch
    {
        TargetUnit.MetersPerSecond => double.IsFinite(value) && value > 0 ? value : null,
        TargetUnit.SecondsPerKm => SecondsPerKmToMetersPerSecond(value),
        TargetUnit.SecondsPer100m => SecondsPer100mToMetersPerSecond(value),
        _ => null,
    };

    /// <summary>Valore nell'unita' indicata di una velocita' in m/s; <c>null</c> per watt e bpm o se la velocita' non e' valida.</summary>
    public static double? FromMetersPerSecond(TargetUnit unit, double metersPerSecond) => unit switch
    {
        TargetUnit.MetersPerSecond => double.IsFinite(metersPerSecond) && metersPerSecond > 0 ? metersPerSecond : null,
        TargetUnit.SecondsPerKm => MetersPerSecondToSecondsPerKm(metersPerSecond),
        TargetUnit.SecondsPer100m => MetersPerSecondToSecondsPer100m(metersPerSecond),
        _ => null,
    };

    /// <summary>Vero per le unita' che esprimono una velocita' o un ritmo.</summary>
    public static bool IsSpeedUnit(TargetUnit unit) => unit is TargetUnit.MetersPerSecond or TargetUnit.SecondsPerKm or TargetUnit.SecondsPer100m;

    private static double? Invert(double meters, double value)
    {
        if (!double.IsFinite(value) || value <= 0)
        {
            return null;
        }

        var result = meters / value;
        return double.IsFinite(result) && result > 0 ? result : null;
    }
}
