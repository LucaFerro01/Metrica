namespace Metrica.Analytics.Formulas.Tests;

/// <summary>Stime di VO2max, energia, TDEE e FTP (REQ-018, REQ-019; AC-017; DEC-011, DEC-016). Valori calcolati a mano.</summary>
[Trait("Category", "Estimates")]
public sealed class EstimatesTests
{
    private static readonly DateOnly Today = new(2025, 6, 30);

    /// <summary>Istanti 0..last a passo di 1 s (last + 1 campioni).</summary>
    private static double[] Seconds(int last) => Enumerable.Range(0, last + 1).Select(i => (double)i).ToArray();

    private static double?[] Const(int count, double value) => Enumerable.Repeat<double?>(value, count).ToArray();

    private static Vo2maxInput Run(int seconds, double speed, double hr, double? rest = 50, double? max = 190) =>
        new(FormulaSport.Run, Seconds(seconds), Const(seconds + 1, speed), Const(seconds + 1, hr), null, null, rest, max);

    private static Vo2maxInput Ride(int seconds, double watts, double? weight = 75) =>
        new(FormulaSport.Ride, Seconds(seconds), null, null, Const(seconds + 1, watts), weight, null, null);

    private static EstimateValue Ok(MetricResult<EstimateValue> r)
    {
        Assert.False(r.IsOmitted, r.OmissionReason);
        return r.Value!;
    }

    // ---------------------------------------------------------------- Metabolismo basale (Mifflin-St Jeor)

    [Fact]
    public void Mifflin_Man_MatchesTheHandComputation()
    {
        // Uomo 30 anni, 80 kg, 180 cm: 10*80 + 6,25*180 - 5*30 + 5 = 800 + 1125 - 150 + 5 = 1780 kcal/die.
        var r = Estimates.BasalMetabolicRateKcal(180, 80, 30, FormulaSex.Male);

        Assert.Equal(1780, Ok(r).Value, 6);
        Assert.Equal(Estimates.MethodMifflin, r.Method);
        Assert.Equal(AlgorithmInfo.Version, r.AlgorithmVersion);
    }

    [Fact]
    public void Mifflin_Woman_MatchesTheHandComputation()
    {
        // Donna 30 anni, 60 kg, 165 cm: 600 + 1031,25 - 150 - 161 = 1320,25 kcal/die.
        Assert.Equal(1320.25, Ok(Estimates.BasalMetabolicRateKcal(165, 60, 30, FormulaSex.Female)).Value, 6);
    }

    [Fact]
    public void Mifflin_MissingOrInvalidProfile_IsOmittedWithTheReason()
    {
        Assert.Equal(OmissionReasons.MissingThreshold, Estimates.BasalMetabolicRateKcal(null, 80, 30, FormulaSex.Male).OmissionReason);
        Assert.Equal(OmissionReasons.MissingThreshold, Estimates.BasalMetabolicRateKcal(180, null, 30, FormulaSex.Male).OmissionReason);
        Assert.Equal(OmissionReasons.MissingThreshold, Estimates.BasalMetabolicRateKcal(180, 80, null, FormulaSex.Male).OmissionReason);
        Assert.Equal(OmissionReasons.MissingThreshold, Estimates.BasalMetabolicRateKcal(180, 80, 30, null).OmissionReason);
        Assert.Equal(OmissionReasons.InvalidThreshold, Estimates.BasalMetabolicRateKcal(180, 0, 30, FormulaSex.Male).OmissionReason);
        Assert.Equal(OmissionReasons.InvalidThreshold, Estimates.BasalMetabolicRateKcal(180, double.NaN, 30, FormulaSex.Male).OmissionReason);
    }

    // ---------------------------------------------------------------- FTP

    [Fact]
    public void Ftp_Is95PercentOfTheBest20Minutes()
    {
        // 300 W * 0,95 = 285 W.
        var id = Guid.NewGuid();
        var r = Estimates.FtpEstimate([new PowerRecord(id, Today.AddDays(-10), 300)], Today);

        Assert.False(r.IsOmitted, r.OmissionReason);
        Assert.Equal(285, r.Value!.Watts, 6);
        Assert.Equal(300, r.Value.Best20MinWatts);
        Assert.Equal(id, r.Value.ActivityId);
        Assert.Equal(Today.AddDays(-10), r.Value.Day);
        Assert.Equal(Estimates.MethodFtp, r.Method);
        Assert.Equal(AlgorithmInfo.Version, r.AlgorithmVersion);
        Assert.Contains(Estimates.LimitIndicative, r.Value.Limits);
        Assert.NotEmpty(r.Value.DataUsed);
    }

    [Fact]
    public void Ftp_Window_Includes90DaysAndExcludes91()
    {
        // Il record di 400 W e' a 91 giorni: escluso. Quello di 300 W e' a 90 giorni: incluso. FTP = 285.
        var old = new PowerRecord(Guid.NewGuid(), Today.AddDays(-91), 400);
        var edge = new PowerRecord(Guid.NewGuid(), Today.AddDays(-90), 300);

        var r = Estimates.FtpEstimate([old, edge], Today);

        Assert.Equal(285, r.Value!.Watts, 6);
        Assert.Equal(edge.ActivityId, r.Value.ActivityId);
        Assert.Equal(OmissionReasons.InsufficientData, Estimates.FtpEstimate([old], Today).OmissionReason);
    }

    [Fact]
    public void Ftp_IgnoresFutureAndInvalidRecords_AndWithoutDataIsOmitted()
    {
        var good = new PowerRecord(Guid.NewGuid(), Today.AddDays(-1), 250);
        var future = new PowerRecord(Guid.NewGuid(), Today.AddDays(1), 500);
        var zero = new PowerRecord(Guid.NewGuid(), Today, 0);
        var absurd = new PowerRecord(Guid.NewGuid(), Today, 9000);

        Assert.Equal(237.5, Estimates.FtpEstimate([good, future, zero, absurd], Today).Value!.Watts, 6);
        Assert.Equal(OmissionReasons.InsufficientData, Estimates.FtpEstimate([], Today).OmissionReason);
        Assert.Equal(OmissionReasons.InsufficientData, Estimates.FtpEstimate(null, Today).OmissionReason);
    }

    [Fact]
    public void Ftp_Confidence_HighWithThreeNearBestEffortsAndRecentBest()
    {
        // Sforzi vicini al migliore = almeno il 90% del migliore (270 W): 300, 295, 290 -> 3, il migliore e' di 10 giorni fa.
        var r = Estimates.FtpEstimate(
        [
            new PowerRecord(Guid.NewGuid(), Today.AddDays(-10), 300),
            new PowerRecord(Guid.NewGuid(), Today.AddDays(-20), 295),
            new PowerRecord(Guid.NewGuid(), Today.AddDays(-30), 290),
            new PowerRecord(Guid.NewGuid(), Today.AddDays(-40), 200),
        ], Today);

        Assert.Equal(ConfidenceLevels.High, r.Value!.Confidence);
        Assert.Equal(3, r.Value.NearBestCount);
        Assert.Equal(4, r.Value.EffortCount);
    }

    [Fact]
    public void Ftp_Confidence_MediumWithTwoNearBestEfforts_OrThreeButOldBest()
    {
        var two = Estimates.FtpEstimate(
        [
            new PowerRecord(Guid.NewGuid(), Today.AddDays(-10), 300),
            new PowerRecord(Guid.NewGuid(), Today.AddDays(-20), 280),
            new PowerRecord(Guid.NewGuid(), Today.AddDays(-30), 200),
        ], Today);
        var oldBest = Estimates.FtpEstimate(
        [
            new PowerRecord(Guid.NewGuid(), Today.AddDays(-46), 300),
            new PowerRecord(Guid.NewGuid(), Today.AddDays(-50), 295),
            new PowerRecord(Guid.NewGuid(), Today.AddDays(-60), 290),
        ], Today);

        Assert.Equal(ConfidenceLevels.Medium, two.Value!.Confidence);
        Assert.Equal(ConfidenceLevels.Medium, oldBest.Value!.Confidence);   // 46 giorni: oltre i 45 della fascia alta
    }

    [Fact]
    public void Ftp_Confidence_LowWithASingleNearBestEffort()
    {
        var r = Estimates.FtpEstimate(
        [
            new PowerRecord(Guid.NewGuid(), Today.AddDays(-5), 300),
            new PowerRecord(Guid.NewGuid(), Today.AddDays(-15), 200),
        ], Today);

        Assert.Equal(ConfidenceLevels.Low, r.Value!.Confidence);
        Assert.Equal(1, r.Value.NearBestCount);
    }

    // ---------------------------------------------------------------- VO2max (ACSM)

    [Fact]
    public void Vo2Run_AcsmWithReserveScaling_MatchesTheHandComputation()
    {
        // 3,0 m/s = 180 m/min: VO2 = 0,2*180 + 3,5 = 39,5. FC 150 con riposo 50 e massima 190: %HRR = 100/140 = 0,714286 (>= 0,7).
        // VO2max = (39,5 - 3,5) / 0,714286 + 3,5 = 36 / 0,714286 + 3,5 = 50,4 + 3,5 = 53,9 ml/kg/min.
        // 900 s = 3 blocchi costanti da 300 s.
        var r = Estimates.Vo2maxSample(Run(900, 3.0, 150));

        var v = Ok(r);
        Assert.Equal(53.9, v.Value, 4);
        Assert.Equal(Estimates.MethodVo2Run, r.Method);
        Assert.Equal(AlgorithmInfo.Version, r.AlgorithmVersion);
        Assert.Equal(ConfidenceLevels.High, v.Confidence);
        Assert.Contains(Estimates.LimitIndicative, v.Limits);
        Assert.Contains(Estimates.LimitNoGrade, v.Limits);
        Assert.Contains("steady-blocks=3", v.DataUsed);
    }

    [Fact]
    public void Vo2Run_Confidence_FollowsTheNumberOfSteadyBlocks()
    {
        Assert.Equal(ConfidenceLevels.Low, Ok(Estimates.Vo2maxSample(Run(300, 3.0, 150))).Confidence);      // 1 blocco
        Assert.Equal(ConfidenceLevels.Medium, Ok(Estimates.Vo2maxSample(Run(600, 3.0, 150))).Confidence);   // 2 blocchi
        Assert.Equal(ConfidenceLevels.High, Ok(Estimates.Vo2maxSample(Run(900, 3.0, 150))).Confidence);     // 3 blocchi
    }

    [Fact]
    public void Vo2Run_HeartRateBelow70PercentOfReserve_HasInsufficientData()
    {
        // FC 100: %HRR = 50/140 = 0,357 < 0,7.
        Assert.Equal(OmissionReasons.InsufficientData, Estimates.Vo2maxSample(Run(900, 3.0, 100)).OmissionReason);
    }

    [Fact]
    public void Vo2Run_WalkingSpeedAndIrregularPace_AreNotSteadyBlocks()
    {
        // 2,0 m/s = 120 m/min < 134 m/min (limite di validita' dell'equazione di corsa).
        Assert.Equal(OmissionReasons.InsufficientData, Estimates.Vo2maxSample(Run(900, 2.0, 150)).OmissionReason);

        // Ritmo a minuti alterni 2,4 e 3,6 m/s: le medie al minuto si scostano di oltre il 5% dalla media del blocco.
        var t = Seconds(900);
        var speed = t.Select(s => (double?)((int)s / 60 % 2 == 0 ? 2.4 : 3.6)).ToArray();
        var irregular = new Vo2maxInput(FormulaSport.Run, t, speed, Const(t.Length, 150), null, null, 50, 190);
        Assert.Equal(OmissionReasons.InsufficientData, Estimates.Vo2maxSample(irregular).OmissionReason);
    }

    [Fact]
    public void Vo2Run_MissingData_IsOmittedWithTheReason()
    {
        Assert.Equal(OmissionReasons.MissingThreshold, Estimates.Vo2maxSample(Run(900, 3.0, 150, rest: null)).OmissionReason);
        Assert.Equal(OmissionReasons.MissingThreshold, Estimates.Vo2maxSample(Run(900, 3.0, 150, max: null)).OmissionReason);
        Assert.Equal(OmissionReasons.InvalidThreshold, Estimates.Vo2maxSample(Run(900, 3.0, 150, rest: 50, max: 50)).OmissionReason);

        var noStream = new Vo2maxInput(FormulaSport.Run, null, null, null, null, null, 50, 190);
        Assert.Equal(OmissionReasons.MissingStream, Estimates.Vo2maxSample(noStream).OmissionReason);

        var noHr = new Vo2maxInput(FormulaSport.Run, Seconds(900), Const(901, 3.0), null, null, null, 50, 190);
        Assert.Equal(OmissionReasons.MissingStream, Estimates.Vo2maxSample(noHr).OmissionReason);
    }

    [Fact]
    public void Vo2Ride_AcsmOnTheBest5Minutes_MatchesTheHandComputation()
    {
        // 300 W / 75 kg = 4 W/kg: VO2 = 10,8 * 4 + 7 = 43,2 + 7 = 50,2 ml/kg/min.
        var r = Estimates.Vo2maxSample(Ride(400, 300));

        var v = Ok(r);
        Assert.Equal(50.2, v.Value, 6);
        Assert.Equal(Estimates.MethodVo2Ride, r.Method);
        Assert.Equal(ConfidenceLevels.Medium, v.Confidence);
        Assert.Contains(Estimates.LimitIndicative, v.Limits);
    }

    [Fact]
    public void Vo2Ride_MissingData_IsOmittedWithTheReason()
    {
        Assert.Equal(OmissionReasons.MissingThreshold, Estimates.Vo2maxSample(Ride(400, 300, weight: null)).OmissionReason);
        Assert.Equal(OmissionReasons.InvalidThreshold, Estimates.Vo2maxSample(Ride(400, 300, weight: -1)).OmissionReason);
        Assert.Equal(OmissionReasons.InsufficientData, Estimates.Vo2maxSample(Ride(200, 300)).OmissionReason);   // meno di 5 minuti
        Assert.Equal(
            OmissionReasons.MissingStream,
            Estimates.Vo2maxSample(new Vo2maxInput(FormulaSport.Ride, Seconds(400), null, null, null, 75, null, null)).OmissionReason);
    }

    [Theory]
    [InlineData(FormulaSport.Swim)]
    [InlineData(FormulaSport.Other)]
    public void Vo2_UncoveredSport_IsOmitted(FormulaSport sport)
    {
        var r = Estimates.Vo2maxSample(new Vo2maxInput(sport, Seconds(900), Const(901, 1.0), Const(901, 150), Const(901, 200), 75, 50, 190));

        Assert.Equal(OmissionReasons.UnsupportedSport, r.OmissionReason);
    }

    // ---------------------------------------------------------------- Energia per attivita'

    private static EnergyInput Energy(
        FormulaSport sport, int seconds, double? power = null, double? speed = null, double? hr = null,
        double? weight = 70, double? age = 30, FormulaSex? sex = FormulaSex.Male) =>
        new(
            sport, Seconds(seconds),
            power is null ? null : Const(seconds + 1, power.Value),
            speed is null ? null : Const(seconds + 1, speed.Value),
            null, null,
            hr is null ? null : Const(seconds + 1, hr.Value),
            weight, age, sex);

    [Fact]
    public void Energy_Ride_FromPower_UsesTheEfficiency()
    {
        // 200 W per 3600 s = 720.000 J = 720 kJ meccanici; con efficienza 24%: 720 / 0,24 = 3000 kJ netti (circa 717 kcal).
        var r = Estimates.ActivityEnergy(Energy(FormulaSport.Ride, 3600, power: 200, weight: null, age: null, sex: null));

        var v = Ok(r);
        Assert.Equal(3000, v.Value, 6);
        Assert.Equal(Estimates.MethodEnergyPower, r.Method);
        Assert.Equal(ConfidenceLevels.High, v.Confidence);
        Assert.Contains(Estimates.LimitIndicative, v.Limits);
    }

    [Fact]
    public void Energy_Ride_PowerCoverage_LowersTheConfidence()
    {
        // Potenza valida solo per una parte dell'attivita' (poi senza valore): copertura 0,5 -> medium; 0,2 -> low.
        double?[] Part(double fraction) => Seconds(3600).Select(s => s < 3600 * fraction ? (double?)200 : null).ToArray();
        EnergyInput With(double?[] p) => new(FormulaSport.Ride, Seconds(3600), p, null, null, null, null, null, null, null);

        Assert.Equal(ConfidenceLevels.Medium, Ok(Estimates.ActivityEnergy(With(Part(0.5)))).Confidence);
        Assert.Equal(ConfidenceLevels.Low, Ok(Estimates.ActivityEnergy(With(Part(0.2)))).Confidence);
    }

    [Fact]
    public void Energy_Run_FromPace_UsesTheNetCostPerKilometre()
    {
        // 3 m/s per 3600 s = 10,8 km. Costo netto 1 kcal/kg/km: 70 kg * 10,8 km = 756 kcal = 756 * 4,184 = 3163,104 kJ.
        var r = Estimates.ActivityEnergy(Energy(FormulaSport.Run, 3600, speed: 3.0));

        var v = Ok(r);
        Assert.Equal(3163.104, v.Value, 3);
        Assert.Equal(Estimates.MethodEnergyPace, r.Method);
        Assert.Equal(ConfidenceLevels.Medium, v.Confidence);
    }

    [Fact]
    public void Energy_Keytel_Man_MatchesTheHandComputation()
    {
        // Uomo 30 anni, 70 kg, FC 150: -55,0969 + 0,6309*150 + 0,1988*70 + 0,2017*30 = -55,0969 + 94,635 + 13,916 + 6,051
        // = 59,5051 kJ/min lordi; in 60 min 3570,306 kJ. Si toglie il metabolismo a riposo (1 kcal/kg/h): 4,184 * 70 = 292,88 kJ/h.
        // Netti: 3570,306 - 292,88 = 3277,426 kJ.
        var r = Estimates.ActivityEnergy(Energy(FormulaSport.Other, 3600, hr: 150));

        var v = Ok(r);
        Assert.Equal(3277.426, v.Value, 3);
        Assert.Equal(Estimates.MethodEnergyKeytelMale, r.Method);
        Assert.Equal(ConfidenceLevels.Low, v.Confidence);
    }

    [Fact]
    public void Energy_Keytel_Woman_MatchesTheHandComputation()
    {
        // Donna 30 anni, 60 kg, FC 150: -20,4022 + 0,4472*150 - 0,1263*60 + 0,074*30 = -20,4022 + 67,08 - 7,578 + 2,22 = 41,3198 kJ/min;
        // in 60 min 2479,188 kJ; meno 4,184 * 60 = 251,04 kJ: 2228,148 kJ netti.
        var r = Estimates.ActivityEnergy(Energy(FormulaSport.Swim, 3600, hr: 150, weight: 60, sex: FormulaSex.Female));

        Assert.Equal(2228.148, Ok(r).Value, 3);
        Assert.Equal(Estimates.MethodEnergyKeytelFemale, r.Method);
    }

    [Fact]
    public void Energy_FallsBackToKeytelWhenThePrimaryMethodHasNoData()
    {
        // Bici senza potenza ma con FC; corsa senza velocita' ne' posizione ma con FC.
        Assert.Equal(Estimates.MethodEnergyKeytelMale, Estimates.ActivityEnergy(Energy(FormulaSport.Ride, 600, hr: 150)).Method);
        Assert.Equal(Estimates.MethodEnergyKeytelMale, Estimates.ActivityEnergy(Energy(FormulaSport.Run, 600, hr: 150)).Method);
    }

    [Fact]
    public void Energy_NegativeNetKeytelIntervals_CountAsZero()
    {
        // FC 60 bpm: lordi (-55,0969 + 37,854 + 13,916 + 6,051) = 2,7241 kJ/min, sotto il riposo di 4,884 kJ/min: l'energia netta non e' negativa.
        Assert.Equal(0, Ok(Estimates.ActivityEnergy(Energy(FormulaSport.Other, 600, hr: 60))).Value, 6);
    }

    [Fact]
    public void Energy_MissingData_IsOmittedWithTheReason()
    {
        Assert.Equal(OmissionReasons.MissingStream, Estimates.ActivityEnergy(Energy(FormulaSport.Ride, 600)).OmissionReason);
        Assert.Equal(OmissionReasons.MissingStream, Estimates.ActivityEnergy(Energy(FormulaSport.Other, 600)).OmissionReason);
        Assert.Equal(OmissionReasons.MissingThreshold, Estimates.ActivityEnergy(Energy(FormulaSport.Run, 600, speed: 3.0, weight: null)).OmissionReason);   // peso mancante
        Assert.Equal(OmissionReasons.MissingThreshold, Estimates.ActivityEnergy(Energy(FormulaSport.Other, 600, hr: 150, age: null)).OmissionReason);
        Assert.Equal(OmissionReasons.MissingThreshold, Estimates.ActivityEnergy(Energy(FormulaSport.Other, 600, hr: 150, sex: null)).OmissionReason);
        Assert.Equal(OmissionReasons.InvalidThreshold, Estimates.ActivityEnergy(Energy(FormulaSport.Other, 600, hr: 150, weight: 0)).OmissionReason);
    }

    // ---------------------------------------------------------------- VO2max nel tempo

    [Fact]
    public void Vo2Trend_UsesA28DayWindowForEachMethod_MeanForRunMaxForRide()
    {
        // Finestra di 28 giorni (giorno e i 27 precedenti). Corsa: 50 (g0), 52 (g10), 56 (g40). Bici: 48 (g10).
        // g0: 50; g10: (50+52)/2 = 51; g40: finestra g13..g40 = solo 56. La bici non si mescola con la corsa (e usa il massimo, qui un solo campione).
        var d0 = new DateOnly(2025, 1, 1);
        var r = Estimates.Vo2maxTrend(
        [
            new Vo2maxPoint(d0.AddDays(40), 56, Estimates.MethodVo2Run),
            new Vo2maxPoint(d0, 50, Estimates.MethodVo2Run),
            new Vo2maxPoint(d0.AddDays(10), 52, Estimates.MethodVo2Run),
            new Vo2maxPoint(d0.AddDays(10), 48, Estimates.MethodVo2Ride),
        ]);

        Assert.False(r.IsOmitted, r.OmissionReason);
        var p = r.Value!.Points;
        Assert.Equal(4, p.Count);
        Assert.Equal([d0, d0.AddDays(10), d0.AddDays(10), d0.AddDays(40)], p.Select(x => x.Day));
        Assert.Equal(50, p[0].Smoothed, 6);
        Assert.Equal(51, p.Single(x => x.Day == d0.AddDays(10) && x.Method == Estimates.MethodVo2Run).Smoothed, 6);
        Assert.Equal(48, p.Single(x => x.Method == Estimates.MethodVo2Ride).Smoothed, 6);
        Assert.Equal(56, p[3].Smoothed, 6);
        Assert.Equal(56, r.Value.Latest, 6);
        Assert.Equal(Estimates.MethodVo2Trend, r.Method);
        Assert.Equal(AlgorithmInfo.Version, r.AlgorithmVersion);
        Assert.Contains(Estimates.LimitIndicative, r.Value.Limits);
    }

    [Fact]
    public void Vo2Trend_Ride_IsTheMaxOfTheWindow_OneHardRideAndFourEasyOnesDoNotLowerIt()
    {
        // 1 uscita dura (58) e 4 facili (40, 42, 41, 39): in bici il VO2max e' un massimo, quindi la finestra vale 58 per tutta la durata
        // dell'uscita dura; la media (44) lo sottostimerebbe. La corsa con gli stessi valori resta una media.
        var d0 = new DateOnly(2025, 1, 1);
        double[] values = [40, 58, 42, 41, 39];
        var ride = Estimates.Vo2maxTrend([.. values.Select((v, i) => new Vo2maxPoint(d0.AddDays(i * 3), v, Estimates.MethodVo2Ride))]);
        var run = Estimates.Vo2maxTrend([.. values.Select((v, i) => new Vo2maxPoint(d0.AddDays(i * 3), v, Estimates.MethodVo2Run))]);

        Assert.Equal([40, 58, 58, 58, 58], ride.Value!.Points.Select(x => x.Smoothed));
        Assert.Equal(58, ride.Value.Latest, 6);
        Assert.Equal(44, run.Value!.Latest, 6);
        Assert.Equal(5, ride.Value.Points[^1].WindowCount);
    }

    [Fact]
    public void Vo2Trend_Ride_MaxLeavesTheWindowAfter28Days()
    {
        var d0 = new DateOnly(2025, 1, 1);
        double Latest(int lastDay) => Estimates.Vo2maxTrend(
            [new Vo2maxPoint(d0, 60, Estimates.MethodVo2Ride), new Vo2maxPoint(d0.AddDays(lastDay), 45, Estimates.MethodVo2Ride)]).Value!.Latest;

        Assert.Equal(60, Latest(27), 6);
        Assert.Equal(45, Latest(28), 6);
    }

    [Fact]
    public void Vo2Trend_Ride_ConfidenceNeverExceedsMedium_RunKeepsHigh()
    {
        var d0 = new DateOnly(2025, 1, 1);
        string Confidence(string method) => Estimates.Vo2maxTrend(
            [.. Enumerable.Range(0, 6).Select(i => new Vo2maxPoint(d0.AddDays(i), 50, method))]).Value!.Confidence;

        Assert.Equal(ConfidenceLevels.Medium, Confidence(Estimates.MethodVo2Ride));
        Assert.Equal(ConfidenceLevels.High, Confidence(Estimates.MethodVo2Run));
    }

    [Fact]
    public void Vo2Trend_SameDaySamples_AreAllInTheWindowOfEachOther()
    {
        var d0 = new DateOnly(2025, 1, 1);
        var r = Estimates.Vo2maxTrend([new Vo2maxPoint(d0, 50, Estimates.MethodVo2Run), new Vo2maxPoint(d0, 54, Estimates.MethodVo2Run)]);

        Assert.Equal([52, 52], r.Value!.Points.Select(x => x.Smoothed));
        Assert.Equal([2, 2], r.Value.Points.Select(x => x.WindowCount));
    }

    [Fact]
    public void Vo2Trend_ManySamples_RunsInLinearTime()
    {
        // 1830 giorni x 2 uscite per metodo: con una scansione per punto sarebbero ~36 milioni di confronti per metodo; soglia molto larga.
        var d0 = new DateOnly(2020, 1, 1);
        var samples = Enumerable.Range(0, 1830).SelectMany(d => new[]
        {
            new Vo2maxPoint(d0.AddDays(d), 40 + d % 17, Estimates.MethodVo2Run),
            new Vo2maxPoint(d0.AddDays(d), 45 + d % 13, Estimates.MethodVo2Ride),
            new Vo2maxPoint(d0.AddDays(d), 41 + d % 11, Estimates.MethodVo2Run),
            new Vo2maxPoint(d0.AddDays(d), 46 + d % 7, Estimates.MethodVo2Ride),
        }).ToList();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var r = Estimates.Vo2maxTrend(samples);
        watch.Stop();

        Assert.Equal(samples.Count, r.Value!.Points.Count);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"troppo lento: {watch.Elapsed}");
        // Il risultato resta quello della definizione: ultimo punto bici = massimo dei campioni bici degli ultimi 28 giorni.
        var lastDay = d0.AddDays(1829);
        var expectedMax = samples.Where(s => s.Method == Estimates.MethodVo2Ride && lastDay.DayNumber - s.Day.DayNumber < 28).Max(s => s.Value);
        Assert.Equal(expectedMax, r.Value.Points.Last(p => p.Method == Estimates.MethodVo2Ride).Smoothed, 9);
    }

    [Fact]
    public void Vo2Trend_WindowBoundary_Includes27DaysAndExcludes28()
    {
        var d0 = new DateOnly(2025, 1, 1);
        double Smoothed(int lastDay) => Estimates.Vo2maxTrend(
            [new Vo2maxPoint(d0, 50, "m"), new Vo2maxPoint(d0.AddDays(lastDay), 60, "m")]).Value!.Latest;

        Assert.Equal(55, Smoothed(27), 6);
        Assert.Equal(60, Smoothed(28), 6);
    }

    [Fact]
    public void Vo2Trend_Confidence_FollowsTheSamplesInTheLatestWindow()
    {
        var d0 = new DateOnly(2025, 1, 1);
        string Confidence(int samples) => Estimates.Vo2maxTrend(
            Enumerable.Range(0, samples).Select(i => new Vo2maxPoint(d0.AddDays(i), 50, "m")).ToList()).Value!.Confidence;

        Assert.Equal(ConfidenceLevels.Low, Confidence(1));
        Assert.Equal(ConfidenceLevels.Medium, Confidence(2));
        Assert.Equal(ConfidenceLevels.Medium, Confidence(4));
        Assert.Equal(ConfidenceLevels.High, Confidence(5));
    }

    [Fact]
    public void Vo2Trend_WithoutSamplesOrWithInvalidValues_IsOmitted()
    {
        Assert.Equal(OmissionReasons.InsufficientData, Estimates.Vo2maxTrend([]).OmissionReason);
        Assert.Equal(OmissionReasons.InsufficientData, Estimates.Vo2maxTrend(null).OmissionReason);
        Assert.Equal(OmissionReasons.InvalidInput, Estimates.Vo2maxTrend([new Vo2maxPoint(Today, 0, "m")]).OmissionReason);
    }

    // ---------------------------------------------------------------- TDEE giornaliero

    private static DailyEnergyInput Day(
        IReadOnlyList<ActivityEnergySample>? activities = null, double? height = 180, double? weight = 80, double? age = 30, FormulaSex? sex = FormulaSex.Male) =>
        new(height, weight, age, sex, activities ?? []);

    [Fact]
    public void DailyEnergy_IsTheBasalRatePlusTheNetEnergyOfTheDay()
    {
        // Mifflin 1780 kcal = 1780 * 4,184 = 7447,52 kJ; attivita' 3000 + 500 kJ netti: 7447,52 + 3500 = 10947,52 kJ.
        var r = Estimates.DailyEnergyExpenditure(Day([
            new ActivityEnergySample(3000, Estimates.MethodEnergyPower),
            new ActivityEnergySample(500, Estimates.MethodEnergyPace),
        ]));

        Assert.False(r.IsOmitted, r.OmissionReason);
        Assert.Equal(7447.52, r.Value!.BasalKj, 4);
        Assert.Equal(3500, r.Value.ActivityKj, 6);
        Assert.Equal(10947.52, r.Value.TotalKj, 4);
        Assert.Equal(Estimates.MethodDaily, r.Method);
        Assert.Equal(AlgorithmInfo.Version, r.AlgorithmVersion);
        Assert.Equal(ConfidenceLevels.Medium, r.Value.Confidence);
        Assert.Contains(Estimates.LimitIndicative, r.Value.Limits);
    }

    [Fact]
    public void DailyEnergy_WithoutActivities_IsTheBasalRateAlone()
    {
        var r = Estimates.DailyEnergyExpenditure(Day());

        Assert.Equal(7447.52, r.Value!.TotalKj, 4);
        Assert.Equal(0, r.Value.ActivityKj);
    }

    [Fact]
    public void DailyEnergy_WithAKeytelActivity_HasLowConfidence()
    {
        var r = Estimates.DailyEnergyExpenditure(Day([new ActivityEnergySample(2000, Estimates.MethodEnergyKeytelMale)]));

        Assert.Equal(ConfidenceLevels.Low, r.Value!.Confidence);
        Assert.Contains(Estimates.LimitKeytelHeartRate, r.Value.Limits);
        Assert.DoesNotContain(Estimates.LimitEfficiencyAssumed, r.Value.Limits);
        Assert.DoesNotContain(Estimates.LimitPaceNoGrade, r.Value.Limits);
    }

    [Fact]
    public void DailyEnergy_Limits_FollowTheMethodsOfTheDayActivities()
    {
        var none = Estimates.DailyEnergyExpenditure(Day()).Value!.Limits;
        var power = Estimates.DailyEnergyExpenditure(Day([new ActivityEnergySample(1000, Estimates.MethodEnergyPower)])).Value!.Limits;
        var pace = Estimates.DailyEnergyExpenditure(Day([new ActivityEnergySample(1000, Estimates.MethodEnergyPace), new ActivityEnergySample(500, Estimates.MethodEnergyPace)])).Value!.Limits;
        var all = Estimates.DailyEnergyExpenditure(Day(
            [
                new ActivityEnergySample(1, Estimates.MethodEnergyKeytelFemale), new ActivityEnergySample(1, Estimates.MethodEnergyPace),
                new ActivityEnergySample(1, Estimates.MethodEnergyPower),
            ])).Value!.Limits;

        Assert.Equal([Estimates.LimitIndicative, Estimates.LimitMifflinPopulation, Estimates.LimitNetEnergyApprox], none);
        Assert.Equal(
            [Estimates.LimitIndicative, Estimates.LimitMifflinPopulation, Estimates.LimitEfficiencyAssumed, Estimates.LimitNetEnergyApprox], power);
        Assert.Equal([Estimates.LimitIndicative, Estimates.LimitMifflinPopulation, Estimates.LimitPaceNoGrade, Estimates.LimitNetEnergyApprox], pace);
        Assert.Equal(
            [
                Estimates.LimitIndicative, Estimates.LimitMifflinPopulation, Estimates.LimitEfficiencyAssumed, Estimates.LimitPaceNoGrade,
                Estimates.LimitKeytelHeartRate, Estimates.LimitNetEnergyApprox,
            ],
            all);
    }

    [Fact]
    public void Vo2maxTrend_Limits_FollowTheMethodsPresent()
    {
        var day = new DateOnly(2026, 1, 1);
        var run = Estimates.Vo2maxTrend([new Vo2maxPoint(day, 50, Estimates.MethodVo2Run)]).Value!.Limits;
        var ride = Estimates.Vo2maxTrend([new Vo2maxPoint(day, 50, Estimates.MethodVo2Ride)]).Value!.Limits;
        var both = Estimates.Vo2maxTrend([new Vo2maxPoint(day, 50, Estimates.MethodVo2Run), new Vo2maxPoint(day, 52, Estimates.MethodVo2Ride)]).Value!.Limits;

        Assert.Equal([Estimates.LimitIndicative, Estimates.LimitNoGrade, Estimates.LimitHrReserveScaling, Estimates.LimitNoLabTest], run);
        Assert.Equal([Estimates.LimitIndicative, Estimates.LimitMaximalEffortAssumed, Estimates.LimitNoLabTest], ride);
        Assert.Equal(
            [
                Estimates.LimitIndicative, Estimates.LimitNoGrade, Estimates.LimitHrReserveScaling, Estimates.LimitMaximalEffortAssumed,
                Estimates.LimitNoLabTest, Estimates.LimitMixedMethods,
            ],
            both);
    }

    [Fact]
    public void DailyEnergy_IncompleteProfile_IsOmittedAndNeverEstimatedWithDefaults()
    {
        // Giorno senza profilo completo: omesso, anche se ci sono attivita'.
        var activity = new[] { new ActivityEnergySample(3000, Estimates.MethodEnergyPower) };

        Assert.Equal(OmissionReasons.MissingThreshold, Estimates.DailyEnergyExpenditure(Day(activity, height: null)).OmissionReason);
        Assert.Equal(OmissionReasons.MissingThreshold, Estimates.DailyEnergyExpenditure(Day(activity, weight: null)).OmissionReason);
        Assert.Equal(OmissionReasons.MissingThreshold, Estimates.DailyEnergyExpenditure(Day(activity, age: null)).OmissionReason);
        Assert.Equal(OmissionReasons.MissingThreshold, Estimates.DailyEnergyExpenditure(Day(activity, sex: null)).OmissionReason);
        Assert.Equal(OmissionReasons.InvalidThreshold, Estimates.DailyEnergyExpenditure(Day(activity, height: -1)).OmissionReason);
    }

    [Fact]
    public void DailyEnergy_InvalidActivityEnergy_IsOmitted()
    {
        Assert.Equal(
            OmissionReasons.InvalidInput,
            Estimates.DailyEnergyExpenditure(Day([new ActivityEnergySample(-1, Estimates.MethodEnergyPower)])).OmissionReason);
    }
}
