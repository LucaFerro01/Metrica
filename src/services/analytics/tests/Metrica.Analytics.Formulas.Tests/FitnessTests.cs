namespace Metrica.Analytics.Formulas.Tests;

/// <summary>CTL, ATL e TSB: carico giornaliero e medie mobili esponenziali (REQ-015, REQ-019; AC-014; DEC-017).</summary>
[Trait("Category", "Fitness")]
public sealed class FitnessTests
{
    private static readonly DateOnly Day0 = new(2025, 1, 1);

    private const int Precision = 4;

    private static ActivityLoad On(int dayOffset, double tss) => new(Day0.AddDays(dayOffset), tss);

    private static IReadOnlyList<FitnessDay> Curve(
        IEnumerable<ActivityLoad> activities, int from, int to, int ctl = Fitness.DefaultCtlDays, int atl = Fitness.DefaultAtlDays)
    {
        var r = Fitness.Compute(activities, Day0.AddDays(from), Day0.AddDays(to), ctl, atl);
        Assert.False(r.IsOmitted, r.OmissionReason);
        return r.Value!;
    }

    private static void AssertDay(FitnessDay d, int offset, double load, double ctl, double atl, double tsb)
    {
        Assert.Equal(Day0.AddDays(offset), d.Day);
        Assert.Equal(load, d.Load, Precision);
        Assert.Equal(ctl, d.Ctl, Precision);
        Assert.Equal(atl, d.Atl, Precision);
        Assert.Equal(tsb, d.Tsb, Precision);
    }

    [Fact]
    public void SingleImpulse_DecaysWithTheOneOverNFactor()
    {
        // 420 TSS il giorno 0, poi niente, 60 giorni. ctl_0 = 420/42 = 10, atl_0 = 420/7 = 60; poi ogni giorno senza carico
        // ctl *= 41/42 e atl *= 6/7: ctl_1 = 9,761905, atl_1 = 51,428571; ctl_2 = 9,529478, atl_2 = 44,081633.
        // TSB_t = ctl_{t-1} - atl_{t-1}: 0 il primo giorno, 10 - 60 = -50 il secondo, 9,761905 - 51,428571 = -41,666667 il terzo.
        var days = Curve([On(0, 420)], 0, 59);

        Assert.Equal(60, days.Count);
        AssertDay(days[0], 0, 420, 10, 60, 0);
        AssertDay(days[1], 1, 0, 9.761905, 51.428571, -50);
        AssertDay(days[2], 2, 0, 9.529478, 44.081633, -41.666667);

        // Ultimo giorno (t = 59): ctl = 10 * (41/42)^59 = 2,412900, atl = 60 * (6/7)^59 = 0,006734.
        Assert.Equal(2.412900, days[59].Ctl, Precision);
        Assert.Equal(0.006734, days[59].Atl, Precision);
    }

    [Fact]
    public void ConstantLoad_ApproachesTheLoadWithDefaultConstants()
    {
        // 100 TSS ogni giorno per 60 giorni: ctl_t = 100 * (1 - (41/42)^(t+1)), atl_t = 100 * (1 - (6/7)^(t+1)).
        // t=0: 2,380952 e 14,285714. t=1: 4,705215 e 26,530612 (TSB 2,380952 - 14,285714 = -11,904762).
        // t=2: 6,974139 e 37,026239 (TSB 4,705215 - 26,530612 = -21,825397). t=59: 76,445495 e 99,990380 (TSB -24,117781).
        var days = Curve(Enumerable.Range(0, 60).Select(d => On(d, 100)), 0, 59);

        AssertDay(days[0], 0, 100, 2.380952, 14.285714, 0);
        AssertDay(days[1], 1, 100, 4.705215, 26.530612, -11.904762);
        AssertDay(days[2], 2, 100, 6.974139, 37.026239, -21.825397);
        AssertDay(days[59], 59, 100, 76.445495, 99.990380, -24.117781);
    }

    [Fact]
    public void ConstantLoad_WithTheOtherConstants_ChangesTheCurve()
    {
        // Stessa serie con 28 e 5: ctl_t = 100 * (1 - (27/28)^(t+1)), atl_t = 100 * (1 - (4/5)^(t+1)).
        // t=0: 3,571429 e 20. t=59: ctl = 88,719094, atl = 99,999847.
        var loads = Enumerable.Range(0, 60).Select(d => On(d, 100)).ToList();
        var standard = Curve(loads, 0, 59);
        var custom = Curve(loads, 0, 59, 28, 5);

        AssertDay(custom[0], 0, 100, 3.571429, 20, 0);
        Assert.Equal(88.719094, custom[59].Ctl, Precision);
        Assert.Equal(99.999847, custom[59].Atl, Precision);
        Assert.NotEqual(standard[59].Ctl, custom[59].Ctl, Precision);
        Assert.NotEqual(standard[59].Atl, custom[59].Atl, Precision);
    }

    [Fact]
    public void DaysWithoutActivity_CountAsZeroLoad_DefaultConstants()
    {
        // 100 TSS il giorno 0 e 200 il giorno 3, giorni 1 e 2 senza attivita' (carico 0).
        // g0: ctl 2,380952, atl 14,285714. g1: ctl = 2,380952 * 41/42 = 2,324263, atl = 14,285714 * 6/7 = 12,244898.
        // g2: 2,268923 e 10,495627. g3 (+200): ctl = 2,268923 + (200 - 2,268923)/42 = 6,976806,
        // atl = 10,495627 + (200 - 10,495627)/7 = 37,567680. TSB: g1 = 2,380952 - 14,285714 = -11,904762,
        // g2 = 2,324263 - 12,244898 = -9,920635, g3 = 2,268923 - 10,495627 = -8,226703.
        var days = Curve([On(0, 100), On(3, 200)], 0, 4);

        AssertDay(days[0], 0, 100, 2.380952, 14.285714, 0);
        AssertDay(days[1], 1, 0, 2.324263, 12.244898, -11.904762);
        AssertDay(days[2], 2, 0, 2.268923, 10.495627, -9.920635);
        AssertDay(days[3], 3, 200, 6.976806, 37.567680, -8.226703);
        AssertDay(days[4], 4, 0, 6.810692, 32.200869, -30.590874);
    }

    [Fact]
    public void DaysWithoutActivity_CountAsZeroLoad_ConstantsTwentyEightAndFive()
    {
        // Stessi carichi con 28 e 5. g0: ctl 100/28 = 3,571429, atl 100/5 = 20. g1: ctl 3,571429 * 27/28 = 3,443878, atl 20 * 4/5 = 16.
        // g2: 3,320882 e 12,8. g3 (+200): ctl = 3,320882 + (200 - 3,320882)/28 = 10,345136, atl = 12,8 + (200 - 12,8)/5 = 50,24.
        // TSB g3 = 3,320882 - 12,8 = -9,479118.
        var days = Curve([On(0, 100), On(3, 200)], 0, 3, 28, 5);

        AssertDay(days[0], 0, 100, 3.571429, 20, 0);
        AssertDay(days[1], 1, 0, 3.443878, 16, -16.428571);
        AssertDay(days[2], 2, 0, 3.320882, 12.8, -12.556122);
        AssertDay(days[3], 3, 200, 10.345136, 50.24, -9.479118);
    }

    [Fact]
    public void ActivitiesOfTheSameDay_AreSummed()
    {
        // 60 + 40 TSS lo stesso giorno = carico 100, come un'attivita' sola.
        var split = Curve([On(0, 60), On(0, 40)], 0, 2);
        var single = Curve([On(0, 100)], 0, 2);

        Assert.Equal(100, split[0].Load);
        Assert.Equal(single, split);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(30)]
    [InlineData(59)]
    public void ValueOfADay_DoesNotDependOnFrom(int from)
    {
        // DEC-017: la curva parte dal primo giorno con attivita', non da `from`: la stessa data ha lo stesso valore (esatto).
        var loads = Enumerable.Range(0, 60).Where(d => d % 3 != 2).Select(d => On(d, 20 + d)).ToList();
        var full = Curve(loads, 0, 59);
        var partial = Curve(loads, from, 59);

        Assert.Equal(60 - from, partial.Count);
        Assert.Equal(full.Skip(from).ToList(), partial.ToList());
    }

    [Fact]
    public void ValueOfADay_DoesNotDependOnFrom_EvenWhenTheHistoryStartsBeforeFrom()
    {
        // Storico che parte 100 giorni prima di `from`: il valore al giorno 59 e' lo stesso per from = 50 e from = 59.
        var loads = Enumerable.Range(-100, 160).Select(d => On(d, 50)).ToList();
        var a = Curve(loads, 50, 59);
        var b = Curve(loads, 59, 59);

        Assert.Equal(a[^1], b[0]);
        // Dopo 160 giorni a 50 TSS: ctl = 50 * (1 - (41/42)^160) = 48,941964, ben oltre
        // il 50/42 = 1,19 che si avrebbe ripartendo da zero a `from`.
        Assert.Equal(48.941964, b[0].Ctl, Precision);
    }

    [Fact]
    public void DaysBeforeTheFirstActivity_AreZero_AndTheFirstDayHasZeroTsb()
    {
        // Prima attivita' il giorno 5, richiesta da -3 a 7: giorni -3...4 a zero; giorno 5 (80 TSS): ctl 80/42 = 1,904762,
        // atl 80/7 = 11,428571, TSB 0 (valori del giorno prima = 0); giorno 6: TSB = 1,904762 - 11,428571 = -9,523810.
        var days = Curve([On(5, 80)], -3, 7);

        Assert.Equal(11, days.Count);
        for (var i = 0; i < 8; i++)
        {
            AssertDay(days[i], -3 + i, 0, 0, 0, 0);
        }

        AssertDay(days[8], 5, 80, 1.904762, 11.428571, 0);
        AssertDay(days[9], 6, 0, 1.859410, 9.795918, -9.523810);
    }

    [Fact]
    public void ActivitiesAfterTo_AreIgnored_AndNoActivityGivesZeros()
    {
        var onlyFuture = Curve([On(10, 100)], 0, 5);
        Assert.All(onlyFuture, d => AssertDay(d, (d.Day.DayNumber - Day0.DayNumber), 0, 0, 0, 0));
        Assert.Equal(6, onlyFuture.Count);

        var none = Curve([], 0, 2);
        Assert.All(none, d => Assert.Equal((0d, 0d, 0d, 0d), (d.Load, d.Ctl, d.Atl, d.Tsb)));
    }

    [Theory]
    [InlineData(0, 7)]
    [InlineData(-1, 7)]
    [InlineData(42, 0)]
    [InlineData(42, -5)]
    [InlineData(Fitness.MaxConstantDays + 1, 7)]
    [InlineData(42, Fitness.MaxConstantDays + 1)]
    public void InvalidConstants_AreOmitted(int ctl, int atl)
    {
        var r = Fitness.Compute([On(0, 100)], Day0, Day0.AddDays(10), ctl, atl);

        Assert.True(r.IsOmitted);
        Assert.Equal(OmissionReasons.InvalidConstant, r.OmissionReason);
        Assert.Null(r.Value);
        Assert.Equal(AlgorithmInfo.Version, r.AlgorithmVersion);
    }

    [Fact]
    public void MaximumConstants_AreAccepted()
    {
        var r = Fitness.Compute([On(0, 100)], Day0, Day0, Fitness.MaxConstantDays, 1);

        Assert.False(r.IsOmitted);
        // 1 giorno di costante: atl = carico del giorno (100); ctl = 100/365.
        Assert.Equal(100, r.Value![0].Atl, Precision);
        Assert.Equal(100.0 / 365, r.Value[0].Ctl, Precision);
    }

    [Fact]
    public void RangeOfExactlyTheLimit_IsAccepted_OneDayMoreIsRejected()
    {
        var ok = Fitness.Compute([On(0, 100)], Day0, Day0.AddDays(Fitness.MaxRangeDays - 1));
        var tooLarge = Fitness.Compute([On(0, 100)], Day0, Day0.AddDays(Fitness.MaxRangeDays));

        Assert.False(ok.IsOmitted);
        Assert.Equal(Fitness.MaxRangeDays, ok.Value!.Count);
        Assert.True(tooLarge.IsOmitted);
        Assert.Equal(OmissionReasons.RangeTooLarge, tooLarge.OmissionReason);
        Assert.Equal("range-too-large", tooLarge.OmissionReason);
        Assert.Equal(AlgorithmInfo.Version, tooLarge.AlgorithmVersion);
    }

    [Fact]
    public void InvertedRange_NegativeOrNonFiniteTss_AndNullInput_AreOmittedWithoutExceptions()
    {
        Assert.Equal(OmissionReasons.InvalidRange, Fitness.Compute([On(0, 1)], Day0.AddDays(2), Day0).OmissionReason);
        Assert.Equal(OmissionReasons.InvalidInput, Fitness.Compute([On(0, -1)], Day0, Day0.AddDays(2)).OmissionReason);
        Assert.Equal(OmissionReasons.InvalidInput, Fitness.Compute([On(0, double.NaN)], Day0, Day0.AddDays(2)).OmissionReason);
        Assert.Equal(OmissionReasons.InvalidInput, Fitness.Compute(null, Day0, Day0.AddDays(2)).OmissionReason);
    }

    [Fact]
    public void EveryResult_CarriesTheAlgorithmVersionAndMethod()
    {
        var r = Fitness.Compute([On(0, 100)], Day0, Day0.AddDays(2));

        Assert.Equal(AlgorithmInfo.Version, r.AlgorithmVersion);
        Assert.Equal(Fitness.Method, r.Method);
        Assert.Null(r.OmissionReason);
    }
}
