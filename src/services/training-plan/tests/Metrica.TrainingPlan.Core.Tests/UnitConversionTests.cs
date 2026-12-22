namespace Metrica.TrainingPlan.Core.Tests;

public sealed class UnitConversionTests
{
    [Theory]
    [InlineData(4.0, 250.0)]
    [InlineData(5.0, 200.0)]
    [InlineData(2.5, 400.0)]
    public void SpeedToSecondsPerKm_UsesThousandOverSpeed(double speed, double expected) =>
        Assert.Equal(expected, UnitConversions.MetersPerSecondToSecondsPerKm(speed));

    [Theory]
    [InlineData(1.0, 100.0)]
    [InlineData(0.8, 125.0)]
    [InlineData(2.0, 50.0)]
    public void SpeedToSecondsPer100m_UsesHundredOverSpeed(double speed, double expected) =>
        Assert.Equal(expected, UnitConversions.MetersPerSecondToSecondsPer100m(speed));

    [Fact]
    public void RoundTrips_AreStableOverARange()
    {
        for (var v = 0.2; v < 12; v += 0.137)
        {
            Assert.Equal(v, UnitConversions.SecondsPerKmToMetersPerSecond(UnitConversions.MetersPerSecondToSecondsPerKm(v)!.Value)!.Value, 1e-12);
            Assert.Equal(v, UnitConversions.SecondsPer100mToMetersPerSecond(UnitConversions.MetersPerSecondToSecondsPer100m(v)!.Value)!.Value, 1e-12);
            foreach (var unit in new[] { TargetUnit.MetersPerSecond, TargetUnit.SecondsPerKm, TargetUnit.SecondsPer100m })
            {
                Assert.Equal(v, UnitConversions.ToMetersPerSecond(unit, UnitConversions.FromMetersPerSecond(unit, v)!.Value)!.Value, 1e-12);
            }
        }
    }

    [Fact]
    public void Conversion_IsMonotonicDecreasing()
    {
        double? previous = null;
        for (var v = 0.5; v < 10; v += 0.25)
        {
            var pace = UnitConversions.MetersPerSecondToSecondsPerKm(v)!.Value;
            Assert.True(previous is null || pace < previous);
            previous = pace;
        }
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void InvalidInputs_GiveNull(double value)
    {
        Assert.Null(UnitConversions.MetersPerSecondToSecondsPerKm(value));
        Assert.Null(UnitConversions.SecondsPerKmToMetersPerSecond(value));
        Assert.Null(UnitConversions.MetersPerSecondToSecondsPer100m(value));
        Assert.Null(UnitConversions.SecondsPer100mToMetersPerSecond(value));
        Assert.Null(UnitConversions.ToMetersPerSecond(TargetUnit.MetersPerSecond, value));
    }

    [Fact]
    public void ResultsThatOverflow_GiveNull()
    {
        Assert.Null(UnitConversions.MetersPerSecondToSecondsPerKm(double.Epsilon));
        Assert.Null(UnitConversions.SecondsPerKmToMetersPerSecond(double.Epsilon));
    }

    [Fact]
    public void NonSpeedUnits_GiveNull()
    {
        Assert.Null(UnitConversions.ToMetersPerSecond(TargetUnit.Watt, 200));
        Assert.Null(UnitConversions.FromMetersPerSecond(TargetUnit.Bpm, 3));
        Assert.False(UnitConversions.IsSpeedUnit(TargetUnit.Watt));
        Assert.True(UnitConversions.IsSpeedUnit(TargetUnit.SecondsPer100m));
    }
}
