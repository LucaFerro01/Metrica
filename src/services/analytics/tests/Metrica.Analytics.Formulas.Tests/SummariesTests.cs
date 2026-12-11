namespace Metrica.Analytics.Formulas.Tests;

/// <summary>Riepiloghi settimanali e mensili e confronto tra periodi (REQ-016, REQ-017, REQ-019; AC-015, AC-016).</summary>
[Trait("Category", "Summaries")]
public sealed class SummariesTests
{
    private static SummaryActivity Act(string day, FormulaSport sport, double meters, double seconds, double? elevation, double tss) =>
        new(DateOnly.Parse(day), sport, meters, seconds, elevation, tss);

    private static DateOnly D(string day) => DateOnly.Parse(day);

    private static void AssertTotals(SummaryTotals t, double meters, double seconds, double elevation, double tss, int count)
    {
        Assert.Equal(meters, t.DistanceMeters, 6);
        Assert.Equal(seconds, t.MovingSeconds, 6);
        Assert.Equal(elevation, t.ElevationGainMeters, 6);
        Assert.Equal(tss, t.Tss, 6);
        Assert.Equal(count, t.ActivityCount);
    }

    private static SportTotals Sport(IReadOnlyList<SportTotals> list, FormulaSport sport) => list.Single(s => s.Sport == sport);

    // 2024-12-23 e' un lunedi' (25 dicembre 2024 = mercoledi'); 2025-01-06 e' un lunedi' (1 gennaio 2025 = mercoledi').
    private static readonly SummaryActivity[] WeekActivities =
    [
        Act("2024-12-29", FormulaSport.Run, 10000, 3000, 100, 50),   // domenica: ultima della settimana 23-29 dic
        Act("2024-12-30", FormulaSport.Ride, 40000, 5400, 300, 80),  // lunedi': prima della settimana 30 dic - 5 gen (a cavallo d'anno)
        Act("2025-01-01", FormulaSport.Run, 5000, 1500, null, 30),   // dislivello assente: conta 0
        Act("2025-01-05", FormulaSport.Swim, 2000, 2400, 0, 40),     // domenica: ultima della settimana a cavallo
        Act("2025-01-06", FormulaSport.Ride, 20000, 2700, 150, 60),  // lunedi': settimana successiva
        Act("2024-12-10", FormulaSport.Run, 99999, 9999, 999, 99),   // prima di `from`: non conta
        Act("2025-01-20", FormulaSport.Run, 99999, 9999, 999, 99),   // dopo `to`: non conta
    ];

    [Fact]
    public void Weeks_RunMondayToSunday_AcrossMonthAndYear_WithEmptyWeeksIncluded()
    {
        var r = Summaries.Compute(WeekActivities, SummaryPeriod.Week, D("2024-12-16"), D("2025-01-12"));

        Assert.False(r.IsOmitted);
        Assert.Equal(AlgorithmInfo.Version, r.AlgorithmVersion);
        var weeks = r.Value!.Periods;
        Assert.Equal(
            [D("2024-12-16"), D("2024-12-23"), D("2024-12-30"), D("2025-01-06")],
            weeks.Select(w => w.Start).ToArray());
        Assert.All(weeks, w => Assert.Equal(DayOfWeek.Monday, w.Start.DayOfWeek));
        Assert.All(weeks, w => Assert.Equal(w.Start.AddDays(6), w.End));
        Assert.All(weeks, w => Assert.Equal(DayOfWeek.Sunday, w.End.DayOfWeek));

        // Settimana 16-22 dic: vuota, inclusa con zeri e senza sport.
        AssertTotals(weeks[0].Total, 0, 0, 0, 0, 0);
        Assert.Empty(weeks[0].BySport);

        // Settimana 23-29 dic: la sola corsa di domenica 29.
        AssertTotals(weeks[1].Total, 10000, 3000, 100, 50, 1);

        // Settimana 30 dic - 5 gen: bici 40000 m, 5400 s, 300 m, 80; corsa 5000, 1500, (assente = 0), 30; nuoto 2000, 2400, 0, 40.
        // Totale: 47000 m, 9300 s, 300 m, 150 TSS, 3 attivita'.
        AssertTotals(weeks[2].Total, 47000, 9300, 300, 150, 3);
        Assert.Equal([FormulaSport.Run, FormulaSport.Ride, FormulaSport.Swim], weeks[2].BySport.Select(s => s.Sport).ToArray());
        AssertTotals(Sport(weeks[2].BySport, FormulaSport.Run).Totals, 5000, 1500, 0, 30, 1);
        AssertTotals(Sport(weeks[2].BySport, FormulaSport.Ride).Totals, 40000, 5400, 300, 80, 1);
        AssertTotals(Sport(weeks[2].BySport, FormulaSport.Swim).Totals, 2000, 2400, 0, 40, 1);

        // Settimana 6-12 gen: la bici di lunedi' 6.
        AssertTotals(weeks[3].Total, 20000, 2700, 150, 60, 1);

        // Totali dell'intero intervallo: 77000 m, 15000 s, 550 m, 260 TSS, 5 attivita'; per sport: corsa 15000/4500/100/80,
        // bici 60000/8100/450/140, nuoto 2000/2400/0/40.
        AssertTotals(r.Value.Total, 77000, 15000, 550, 260, 5);
        AssertTotals(Sport(r.Value.BySport, FormulaSport.Run).Totals, 15000, 4500, 100, 80, 2);
        AssertTotals(Sport(r.Value.BySport, FormulaSport.Ride).Totals, 60000, 8100, 450, 140, 2);
        AssertTotals(Sport(r.Value.BySport, FormulaSport.Swim).Totals, 2000, 2400, 0, 40, 1);
    }

    [Fact]
    public void Weeks_FirstAndLastPeriodsProtrudeFromTheRange_ButCountOnlyActivitiesInTheRange()
    {
        // Intervallo mercoledi' 1 - mercoledi' 8 gennaio 2025: settimane 30 dic - 5 gen e 6-12 gen, con estremi di calendario.
        // Nella prima conta solo il 1 gen (corsa) e il 5 gen (nuoto), non il 30 dic; nella seconda solo il 6 gen.
        var r = Summaries.Compute(WeekActivities, SummaryPeriod.Week, D("2025-01-01"), D("2025-01-08"));

        var weeks = r.Value!.Periods;
        Assert.Equal(2, weeks.Count);
        Assert.Equal(D("2024-12-30"), weeks[0].Start);
        Assert.Equal(D("2025-01-05"), weeks[0].End);
        AssertTotals(weeks[0].Total, 7000, 3900, 0, 70, 2);
        AssertTotals(weeks[1].Total, 20000, 2700, 150, 60, 1);
    }

    [Fact]
    public void Months_UseCalendarMonths_WithLeapFebruary()
    {
        // 2024 e' bisestile: febbraio finisce il 29. 15 gen - 10 mar 2024; fuori intervallo: 10 gen, 11 mar.
        SummaryActivity[] activities =
        [
            Act("2024-01-10", FormulaSport.Run, 1, 1, 1, 1),
            Act("2024-01-31", FormulaSport.Run, 8000, 2400, 50, 40),
            Act("2024-02-01", FormulaSport.Ride, 30000, 3600, 200, 70),
            Act("2024-02-29", FormulaSport.Ride, 50000, 7200, 400, 120),
            Act("2024-03-01", FormulaSport.Swim, 1500, 1800, null, 25),
            Act("2024-03-11", FormulaSport.Run, 1, 1, 1, 1),
        ];

        var r = Summaries.Compute(activities, SummaryPeriod.Month, D("2024-01-15"), D("2024-03-10"));

        var months = r.Value!.Periods;
        Assert.Equal(3, months.Count);
        Assert.Equal((D("2024-01-01"), D("2024-01-31")), (months[0].Start, months[0].End));
        Assert.Equal((D("2024-02-01"), D("2024-02-29")), (months[1].Start, months[1].End));
        Assert.Equal((D("2024-03-01"), D("2024-03-31")), (months[2].Start, months[2].End));
        AssertTotals(months[0].Total, 8000, 2400, 50, 40, 1);
        // Febbraio: 30000 + 50000 m, 3600 + 7200 s, 200 + 400 m, 70 + 120 TSS (il 29 e' dentro il mese).
        AssertTotals(months[1].Total, 80000, 10800, 600, 190, 2);
        AssertTotals(months[2].Total, 1500, 1800, 0, 25, 1);
        AssertTotals(r.Value.Total, 89500, 15000, 650, 255, 4);
    }

    [Fact]
    public void Months_FromAnyDayOfTheMonth_AndAcrossYear_IncludeEmptyMonths()
    {
        var r = Summaries.Compute(
            [Act("2025-03-20", FormulaSport.Run, 5000, 1500, 10, 30)], SummaryPeriod.Month, D("2024-12-31"), D("2025-03-31"));

        Assert.Equal(
            [D("2024-12-01"), D("2025-01-01"), D("2025-02-01"), D("2025-03-01")],
            r.Value!.Periods.Select(p => p.Start).ToArray());
        Assert.Equal(D("2025-02-28"), r.Value.Periods[2].End);
        AssertTotals(r.Value.Periods[1].Total, 0, 0, 0, 0, 0);
        AssertTotals(r.Value.Periods[3].Total, 5000, 1500, 10, 30, 1);
    }

    [Fact]
    public void NegativeElevation_CountsAsZero()
    {
        var r = Summaries.Compute([Act("2025-01-01", FormulaSport.Run, 1000, 300, -20, 10)], SummaryPeriod.Week, D("2025-01-01"), D("2025-01-01"));

        AssertTotals(r.Value!.Total, 1000, 300, 0, 10, 1);
    }

    [Fact]
    public void InvalidRangeAndInvalidInput_AreOmittedWithoutExceptions()
    {
        var oneYear = D("2025-01-01");
        Assert.Equal(OmissionReasons.InvalidRange, Summaries.Compute([], SummaryPeriod.Week, oneYear.AddDays(1), oneYear).OmissionReason);
        Assert.Equal(OmissionReasons.InvalidInput, Summaries.Compute(null, SummaryPeriod.Week, oneYear, oneYear).OmissionReason);
        Assert.Equal(
            OmissionReasons.InvalidInput,
            Summaries.Compute([Act("2025-01-01", FormulaSport.Run, -1, 1, 1, 1)], SummaryPeriod.Week, oneYear, oneYear).OmissionReason);
        Assert.Equal(
            OmissionReasons.InvalidInput,
            Summaries.Compute([Act("2025-01-01", FormulaSport.Run, 1, double.NaN, 1, 1)], SummaryPeriod.Month, oneYear, oneYear).OmissionReason);
    }

    [Fact]
    public void RangeLimit_IsEnforced_ForWeeksAndMonths()
    {
        var from = D("2020-01-01");
        var ok = Summaries.Compute([], SummaryPeriod.Month, from, from.AddDays(Fitness.MaxRangeDays - 1));
        var tooLarge = Summaries.Compute([], SummaryPeriod.Week, from, from.AddDays(Fitness.MaxRangeDays));

        Assert.False(ok.IsOmitted);
        Assert.Equal(OmissionReasons.RangeTooLarge, tooLarge.OmissionReason);
        Assert.Null(tooLarge.Value);
        Assert.Equal(AlgorithmInfo.Version, tooLarge.AlgorithmVersion);
    }

    // ---------------------------------------------------------------- Comparison

    private static readonly SummaryActivity[] ComparisonActivities =
    [
        Act("2025-01-02", FormulaSport.Run, 10000, 3000, 100, 50),
        Act("2025-01-05", FormulaSport.Ride, 20000, 3600, 200, 80),
        Act("2025-01-09", FormulaSport.Run, 12000, 3300, 50, 60),
        Act("2025-01-12", FormulaSport.Swim, 1500, 2000, null, 30),
    ];

    [Fact]
    public void Comparison_GivesBothValuesAbsoluteAndPercentDifference_TotalAndPerSport()
    {
        // A = 1-7 gen: corsa 10000 m/3000 s/100 m/50 + bici 20000/3600/200/80 = 30000, 6600, 300, 130.
        // B = 8-14 gen: corsa 12000/3300/50/60 + nuoto 1500/2000/(assente = 0)/30 = 13500, 5300, 50, 90.
        // Differenza = B - A, percentuale = (B - A) / A * 100:
        // distanza -16500 (-55%), tempo -1300 (-19,69697%), dislivello -250 (-83,33333%), TSS -40 (-30,76923%).
        var r = Comparison.Compare(ComparisonActivities, D("2025-01-01"), D("2025-01-07"), D("2025-01-08"), D("2025-01-14"));

        Assert.False(r.IsOmitted);
        Assert.Equal(AlgorithmInfo.Version, r.AlgorithmVersion);
        var total = r.Value!.Total;
        AssertMetric(total.Distance, 30000, 13500, -16500, -55);
        AssertMetric(total.MovingTime, 6600, 5300, -1300, -19.69697);
        AssertMetric(total.Elevation, 300, 50, -250, -83.33333);
        AssertMetric(total.Tss, 130, 90, -40, -30.76923);

        Assert.Equal([FormulaSport.Run, FormulaSport.Ride, FormulaSport.Swim], r.Value.BySport.Select(s => s.Sport).ToArray());

        // Corsa in entrambi: 10000 -> 12000 (+2000, +20%), 3000 -> 3300 (+300, +10%), 100 -> 50 (-50, -50%), 50 -> 60 (+10, +20%).
        var run = r.Value.BySport[0].Comparison;
        AssertMetric(run.Distance, 10000, 12000, 2000, 20);
        AssertMetric(run.MovingTime, 3000, 3300, 300, 10);
        AssertMetric(run.Elevation, 100, 50, -50, -50);
        AssertMetric(run.Tss, 50, 60, 10, 20);

        // Bici solo in A: 0 in B, differenza = -valore di A, -100%.
        var ride = r.Value.BySport[1].Comparison;
        AssertMetric(ride.Distance, 20000, 0, -20000, -100);
        AssertMetric(ride.Tss, 80, 0, -80, -100);

        // Nuoto solo in B: base zero, percentuale assente (null), differenza = valore di B; dislivello 0 -> 0: differenza 0, null.
        var swim = r.Value.BySport[2].Comparison;
        AssertMetric(swim.Distance, 0, 1500, 1500, null);
        AssertMetric(swim.MovingTime, 0, 2000, 2000, null);
        AssertMetric(swim.Elevation, 0, 0, 0, null);
        AssertMetric(swim.Tss, 0, 30, 30, null);
    }

    [Fact]
    public void Comparison_OfAnEmptyBasePeriod_HasNoPercentage()
    {
        var r = Comparison.Compare(ComparisonActivities, D("2024-01-01"), D("2024-01-07"), D("2025-01-01"), D("2025-01-07"));

        var total = r.Value!.Total;
        AssertMetric(total.Distance, 0, 30000, 30000, null);
        AssertMetric(total.Tss, 0, 130, 130, null);
        Assert.All(r.Value.BySport, s => Assert.Null(s.Comparison.Distance.PercentChange));
    }

    [Fact]
    public void Comparison_RejectsInvalidRanges_EachWithItsOwnLimit()
    {
        var from = D("2020-01-01");
        var ok = from.AddDays(Fitness.MaxRangeDays - 1);

        // Ciascun intervallo ha il suo limite di ampiezza: A al limite e B al limite sono accettati.
        Assert.False(Comparison.Compare(ComparisonActivities, from, ok, from, ok).IsOmitted);
        Assert.Equal(
            OmissionReasons.RangeTooLarge,
            Comparison.Compare(ComparisonActivities, from, ok.AddDays(1), D("2025-01-01"), D("2025-01-07")).OmissionReason);
        Assert.Equal(
            OmissionReasons.RangeTooLarge,
            Comparison.Compare(ComparisonActivities, D("2025-01-01"), D("2025-01-07"), from, ok.AddDays(1)).OmissionReason);
        Assert.Equal(
            OmissionReasons.InvalidRange,
            Comparison.Compare(ComparisonActivities, D("2025-01-07"), D("2025-01-01"), D("2025-01-01"), D("2025-01-07")).OmissionReason);
        Assert.Equal(
            OmissionReasons.InvalidInput,
            Comparison.Compare(null, D("2025-01-01"), D("2025-01-07"), D("2025-01-01"), D("2025-01-07")).OmissionReason);
    }

    private static void AssertMetric(MetricComparison m, double a, double b, double difference, double? percent)
    {
        Assert.Equal(a, m.A, 6);
        Assert.Equal(b, m.B, 6);
        Assert.Equal(difference, m.Difference, 6);
        if (percent is null)
        {
            Assert.Null(m.PercentChange);
        }
        else
        {
            Assert.Equal(percent.Value, m.PercentChange!.Value, 4);
        }
    }

    [Theory]
    [InlineData(SummaryPeriod.Week)]
    [InlineData(SummaryPeriod.Month)]
    public void Compute_NearTheCalendarLimits_DoesNotThrowAndClampsThePeriods(SummaryPeriod period)
    {
        var max = DateOnly.MaxValue;
        var r = Summaries.Compute([new SummaryActivity(max, FormulaSport.Run, 1000, 300, 10, 20)], period, max.AddDays(-3), max);

        Assert.False(r.IsOmitted, r.OmissionReason);
        Assert.Equal(max, r.Value!.Periods[^1].End);
        Assert.Equal(1, r.Value.Total.ActivityCount);

        var min = DateOnly.MinValue;
        var low = Summaries.Compute([], period, min, min.AddDays(3));
        Assert.False(low.IsOmitted, low.OmissionReason);
        Assert.Equal(min, low.Value!.Periods[0].Start);
    }
}
