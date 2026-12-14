using Microsoft.Extensions.Logging;
using Metrica.Analytics.Formulas;
using Metrica.Contracts;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.SnapshotEvents;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Calcolo delle metriche per attivita' sul database reale (REQ-010, REQ-011, REQ-013, REQ-014; AC-001, AC-009, AC-010, AC-011, AC-012,
/// AC-013; DEC-015): bici con potenza e FC, corsa, nuoto, omissioni con motivo, anomalie, profilo con storico, zone sostituite, versione
/// dell'algoritmo e riservatezza. I valori attesi sono calcolati a mano (nei commenti il passaggio).
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Metrics")]
public sealed class ActivityMetricsTests(TimescaleFixture db)
{
    private static string NewExternalId() => $"ext-{Guid.NewGuid():N}";

    private static ActivitySnapshot Ride(
        string externalId, int points = 3601, Func<int, double?>? power = null, Func<int, double?>? heartRate = null, DateTimeOffset? start = null,
        Func<int, double>? time = null) =>
        Streams.Activity(externalId, Sport.Ride, Streams.Build(points, power ?? (_ => 200.0), heartRate, time: time), start, distance: 30_000, moving: points - 1);

    private async Task<MetricsRow> StoreAsync(Guid userId, ActivitySnapshot data, DateTimeOffset? at = null, int version = 1, TimeProvider? clock = null)
    {
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, data, at ?? T0)), version, clock);
        return Assert.IsType<MetricsRow>(await MetricsData.MetricsAsync(db, userId, data.Source, data.ExternalId));
    }

    private async Task<Guid> UserWithFullProfileAsync()
    {
        var userId = Guid.NewGuid();
        await MetricsData.SetFullProfileAsync(db, userId);
        return userId;
    }

    // ------------------------------------------------------------------ AC-001, AC-010: i tre sport

    [Fact]
    public async Task Ac001_RideWithPowerAndHeartRate_StoresPowerTssNpIfZonesRecordsAndEstimates()
    {
        var userId = await UserWithFullProfileAsync();
        var data = Ride(NewExternalId(), heartRate: _ => 150.0);

        var metrics = await StoreAsync(userId, data);

        // Un'ora a 200 W con FTP 200 W: NP 200, IF 1, TSS = 3600 * 200 * 1 / (200 * 3600) * 100 = 100.
        Assert.Equal(100, metrics.Tss!.Value, 6);
        Assert.Equal("power-np-coggan", metrics.TssMethod);
        Assert.Equal(200, metrics.NormalizedPower!.Value, 6);
        Assert.Equal(1, metrics.IntensityFactor!.Value, 6);
        Assert.Null(metrics.PacePer100m);
        Assert.Equal(new DateOnly(2026, 3, 1), metrics.Day);
        Assert.Equal("ride", metrics.Sport);
        Assert.Equal(1, metrics.AlgorithmVersion);
        Assert.Equal(TestCalculator.Now.UtcDateTime, metrics.ComputedAt);
        Assert.Equal(userId, metrics.UserId);

        // Zone di potenza su FTP 200: limiti 110, 150, 180, 210, 240, 300; 200 W sta nella quarta (indice 3).
        Assert.Equal([110.0, 150, 180, 210, 240, 300], metrics.ZoneLimitsOf("power")!);
        Assert.Equal([0.0, 0, 0, 3600, 0, 0, 0], metrics.ZoneSecondsOf("power")!);
        Assert.Equal("power-coggan-7", metrics.ZoneMethodOf("power"));

        // Zone di FC (Karvonen, riposo 50, riserva 140): limiti 134, 148, 162, 176; 150 bpm sta nella terza.
        Assert.Equal([134.0, 148, 162, 176], metrics.ZoneLimitsOf("hr")!);
        Assert.Equal([0.0, 0, 3600, 0, 0], metrics.ZoneSecondsOf("hr")!);

        // Record a 5 s, 1, 5, 20 e 60 minuti: a potenza costante valgono tutti 200 W.
        var records = await MetricsData.BestEffortsAsync(db, userId, data.Source, data.ExternalId);
        Assert.Equal(["power/1min", "power/20min", "power/5min", "power/5s", "power/60min"], records.Keys.Order(StringComparer.Ordinal));
        Assert.All(records.Values, v => Assert.Equal(200, v, 6));

        // Campioni per le stime (DEC-016): VO2max in bici 10,8 * 200 / 70 + 7; energia netta 200 W * 3600 s / 0,24 = 3000 kJ.
        Assert.Equal(10.8 * 200 / 70 + 7, metrics.Vo2maxSample!.Value, 6);
        Assert.Equal("acsm-ride-5min", metrics.Vo2maxMethod);
        Assert.Equal(3000, metrics.EnergyKj!.Value, 6);
        Assert.Equal("power-eff24", metrics.EnergyMethod);

        Assert.Empty(metrics.OmittedKeys());
        Assert.Equal("[]", metrics.Anomalies);
    }

    [Fact]
    public async Task Run_WithPaceAndThreshold_UsesPaceTssAndRecordsOnTheIntegratedDistance()
    {
        var userId = await UserWithFullProfileAsync();
        var data = Streams.Activity(NewExternalId(), Sport.Run, Streams.Build(3601, speed: _ => 4.0, heartRate: _ => 150.0), distance: 14_400, moving: 3600);

        var metrics = await StoreAsync(userId, data);

        // Soglia 4 m/s (250 s/km), un'ora a 4 m/s: IF 1, rTSS = 1 h * 1^2 * 100 = 100.
        Assert.Equal(100, metrics.Tss!.Value, 6);
        Assert.Equal("pace-run-rtss", metrics.TssMethod);
        Assert.Equal(1, metrics.IntensityFactor!.Value, 6);
        Assert.Null(metrics.NormalizedPower);

        // Zone di ritmo: soglia 4 m/s, limiti 4 * 100 / 129, 114, 106, 99; 4 m/s sta nella quarta (3,7736 <= 4 < 4,0404).
        Assert.Equal([0.0, 0, 0, 3600, 0], metrics.ZoneSecondsOf("run_pace")!);
        Assert.Null(metrics.ZoneSecondsOf("power"));   // la corsa non ha zone di potenza
        Assert.Null(metrics.OmittedReason("zones.power"));
        Assert.Equal([0.0, 0, 3600, 0, 0], metrics.ZoneSecondsOf("hr")!);

        // Distanza ricostruita dalla velocita' (4 m/s): 1 km in 250 s, 5 km in 1250 s, 10 km in 2500 s; la mezza (21,1 km) non c'e' (14,4 km).
        var records = await MetricsData.BestEffortsAsync(db, userId, data.Source, data.ExternalId);
        Assert.Equal(250, records["time/1km"], 6);
        Assert.Equal(1250, records["time/5km"], 6);
        Assert.Equal(2500, records["time/10km"], 6);
        Assert.False(records.ContainsKey("time/half"));
        Assert.Equal("insufficient-data", metrics.OmittedReason("record.time.half"));
        Assert.Equal("insufficient-data", metrics.OmittedReason("record.time.marathon"));

        // VO2max (ACSM della corsa): 240 m/min -> 51,5; FC al 71,4% della riserva -> (51,5 - 3,5) / 0,7142857 + 3,5 = 70,7.
        Assert.Equal(70.7, metrics.Vo2maxSample!.Value, 2);
        Assert.Equal("acsm-run-hrr", metrics.Vo2maxMethod);
        // Energia netta: 1 kcal per kg e per km = 70 * 14,4 * 4,184 kJ.
        Assert.Equal(70 * 14.4 * 4.184, metrics.EnergyKj!.Value, 3);
        Assert.Equal("pace-1kcal-kg-km", metrics.EnergyMethod);
    }

    [Fact]
    public async Task Run_WithoutThresholdButWithHeartRateReserve_UsesHeartRateLoadAndDeclaresIt()
    {
        var userId = Guid.NewGuid();
        var from = new DateOnly(2020, 1, 1);
        await MetricsData.SetProfileAsync(db, userId, ProfileKinds.HeartRateMax, from, 190);
        await MetricsData.SetProfileAsync(db, userId, ProfileKinds.HeartRateRest, from, 50);
        var data = Streams.Activity(NewExternalId(), Sport.Run, Streams.Build(3601, speed: _ => 4.0, heartRate: _ => 150.0), distance: 14_400);

        var metrics = await StoreAsync(userId, data);

        // Banister (uomo, sesso non indicato): x = (150 - 50) / 140; TRIMP = 60 min * x * 0,64 * e^(1,92 x); riferimento 60 min a x = 0,85.
        var x = 100.0 / 140;
        var trimp = 60 * x * 0.64 * Math.Exp(1.92 * x);
        var reference = 60 * 0.85 * 0.64 * Math.Exp(1.92 * 0.85);
        Assert.Equal(trimp / reference * 100, metrics.Tss!.Value, 6);
        Assert.Equal("hr-trimp", metrics.TssMethod);
        Assert.Equal("missing-threshold", metrics.OmittedReason("tss.primary"));   // il metodo primario e' omesso e lo dice
        Assert.Equal("missing-threshold", metrics.OmittedReason("intensity_factor"));
        Assert.Null(metrics.OmittedReason("tss"));
        Assert.Equal("missing-threshold", metrics.OmittedReason("zones.run_pace"));
    }

    [Fact]
    public async Task Swim_StoresPacePer100mAndSwimTss()
    {
        var userId = await UserWithFullProfileAsync();
        var data = Streams.Activity(NewExternalId(), Sport.Swim, Streams.Build(1801, speed: _ => 1.0), distance: 1800, moving: 1800);

        var metrics = await StoreAsync(userId, data);

        // CSS 1 m/s (100 s/100 m), mezz'ora a 1 m/s: IF 1, sTSS = 0,5 h * 1^3 * 100 = 50; ritmo = 1800 s / 1800 m * 100 = 100 s per 100 m.
        Assert.Equal(50, metrics.Tss!.Value, 6);
        Assert.Equal("pace-swim-stss", metrics.TssMethod);
        Assert.Equal(1, metrics.IntensityFactor!.Value, 6);
        Assert.Equal(100, metrics.PacePer100m!.Value, 6);
        Assert.Equal([0.0, 0, 0, 1800, 0], metrics.ZoneSecondsOf("swim_pace")!);   // 1 m/s e' la soglia: quarta zona
        var records = await MetricsData.BestEffortsAsync(db, userId, data.Source, data.ExternalId);
        Assert.Equal(100, records["time/100m"], 6);
        Assert.Equal(400, records["time/400m"], 6);
        Assert.Equal(1500, records["time/1500m"], 6);
        Assert.Equal("missing-stream", metrics.OmittedReason("zones.hr"));   // nessuna FC nello stream
        Assert.Equal("missing-stream", metrics.OmittedReason("energy"));
    }

    // ------------------------------------------------------------------ AC-011: omissioni con motivo

    [Fact]
    public async Task Ac011_ActivityWithoutStream_StillGetsARowWithTheReasonsAndNoRecords()
    {
        var userId = await UserWithFullProfileAsync();
        var data = Streams.Activity(NewExternalId(), Sport.Ride, Streams.Empty());

        var metrics = await StoreAsync(userId, data);

        Assert.Null(metrics.Tss);
        Assert.Null(metrics.NormalizedPower);
        Assert.Null(metrics.Vo2maxSample);
        Assert.Null(metrics.EnergyKj);
        Assert.Equal("{}", metrics.ZoneSeconds);
        foreach (var key in new[]
        {
            "tss", "intensity_factor", "normalized_power", "vo2max", "energy", "zones.hr", "zones.power",
            "record.power.5s", "record.power.1min", "record.power.5min", "record.power.20min", "record.power.60min",
        })
        {
            Assert.Equal("missing-stream", metrics.OmittedReason(key));
        }

        Assert.Empty(await MetricsData.BestEffortsAsync(db, userId, data.Source, data.ExternalId));
    }

    [Fact]
    public async Task Ac011_RideWithoutThresholds_OmitsWhatNeedsThemAndStillComputesTheRest()
    {
        var userId = Guid.NewGuid();   // nessun profilo
        var data = Ride(NewExternalId());

        var metrics = await StoreAsync(userId, data);

        Assert.Null(metrics.Tss);
        Assert.Equal("missing-threshold", metrics.OmittedReason("tss"));
        Assert.Equal("missing-threshold", metrics.OmittedReason("intensity_factor"));
        Assert.Equal("missing-threshold", metrics.OmittedReason("zones.power"));
        Assert.Equal("missing-stream", metrics.OmittedReason("zones.hr"));
        Assert.Equal("missing-threshold", metrics.OmittedReason("vo2max"));   // manca il peso
        Assert.Equal(200, metrics.NormalizedPower!.Value, 6);                // la NP non dipende dall'FTP
        Assert.Equal(3000, metrics.EnergyKj!.Value, 6);                      // l'energia da potenza non dipende dal profilo
        Assert.Equal(5, (await MetricsData.BestEffortsAsync(db, userId, data.Source, data.ExternalId)).Count);
    }

    [Fact]
    public async Task Ac011_RideWithoutPower_FallsBackToHeartRateAndSaysWhatIsMissing()
    {
        var userId = await UserWithFullProfileAsync();   // il profilo dice "male": coefficienti e metodo lo dichiarano
        var data = Streams.Activity(NewExternalId(), Sport.Ride, Streams.Build(3601, heartRate: _ => 150.0), moving: 3600);

        var metrics = await StoreAsync(userId, data);

        Assert.Equal("hr-trimp-male", metrics.TssMethod);
        Assert.NotNull(metrics.Tss);
        Assert.Equal("missing-stream", metrics.OmittedReason("tss.primary"));
        Assert.Equal("missing-stream", metrics.OmittedReason("normalized_power"));
        Assert.Equal("missing-stream", metrics.OmittedReason("zones.power"));
        Assert.Equal("missing-stream", metrics.OmittedReason("record.power.20min"));
        Assert.Null(metrics.NormalizedPower);
        Assert.NotNull(metrics.ZoneSecondsOf("hr"));
    }

    [Fact]
    public async Task Ac011_SportNotCovered_IsOmittedUnlessTheHeartRateCanStandIn()
    {
        var withoutProfile = Guid.NewGuid();
        var other = Streams.Activity(NewExternalId(), Sport.Other, Streams.Build(1801, heartRate: _ => 140.0));

        var bare = await StoreAsync(withoutProfile, other);

        Assert.Null(bare.Tss);
        Assert.Equal("unsupported-sport", bare.OmittedReason("tss"));
        Assert.Equal("missing-threshold", bare.OmittedReason("zones.hr"));
        Assert.Null(bare.OmittedReason("vo2max"));   // non esiste per lo sport: non e' omesso
        Assert.Empty(await MetricsData.BestEffortsAsync(db, withoutProfile, other.Source, other.ExternalId));
        Assert.Equal(["energy", "tss", "zones.hr"], bare.OmittedKeys().Order(StringComparer.Ordinal));

        var withProfile = await UserWithFullProfileAsync();
        var covered = await StoreAsync(withProfile, Streams.Activity(NewExternalId(), Sport.Other, Streams.Build(1801, heartRate: _ => 140.0)));

        Assert.Equal("hr-trimp-male", covered.TssMethod);
        Assert.Equal("unsupported-sport", covered.OmittedReason("tss.primary"));
    }

    // ------------------------------------------------------------------ AC-012: anomalie

    [Fact]
    public async Task Ac012_PowerSpikes_AreExcludedAndReported()
    {
        var userId = await UserWithFullProfileAsync();
        // Dieci campioni da 3000 W (oltre i 2500 W plausibili) in un'ora a 200 W.
        var data = Ride(NewExternalId(), power: i => i is >= 100 and < 110 ? 3000.0 : 200.0);

        var metrics = await StoreAsync(userId, data);

        // Dieci secondi esclusi dal calcolo: la NP resta 200 e la durata attiva e' 3590 s, quindi TSS = 3590 / 3600 * 100.
        Assert.Equal(200, metrics.NormalizedPower!.Value, 6);
        Assert.Equal(3590.0 / 3600 * 100, metrics.Tss!.Value, 6);
        Assert.Equal(10, metrics.AnomalyCounts()["power/out-of-range"]);
        // Il picco spezza la serie: nessun tratto continuo di 60 minuti.
        Assert.Equal("insufficient-data", metrics.OmittedReason("record.power.60min"));
        var records = await MetricsData.BestEffortsAsync(db, userId, data.Source, data.ExternalId);
        Assert.Equal(200, records["power/20min"], 6);
        Assert.DoesNotContain(records.Values, v => v > 250);   // nessun record gonfiato dal picco
    }

    [Fact]
    public async Task Ac012_APauseAndAnAltitudeJump_AreReportedWithoutDistortingTheResult()
    {
        var userId = await UserWithFullProfileAsync();
        var paused = Ride(NewExternalId(), time: i => i < 1800 ? i : i + 120.0);   // pausa di 121 s tra il campione 1799 e il 1800
        var run = Streams.Activity(
            NewExternalId(), Sport.Run,
            Streams.Build(1801, speed: _ => 4.0, altitude: i => i < 500 ? 100.0 : 600.0), distance: 7200, moving: 1800);

        var pausedMetrics = await StoreAsync(userId, paused);
        var runMetrics = await StoreAsync(userId, run);

        Assert.Equal(1, pausedMetrics.AnomalyCounts()["power/pause"]);
        Assert.Equal(3599.0 / 3600 * 100, pausedMetrics.Tss!.Value, 6);   // 121 s di pausa fuori dalla durata attiva: 3599 s
        // Un salto di quota di 500 m in 1 s non e' plausibile: segnalato, e il resto del calcolo non ne risente.
        Assert.Equal(1, runMetrics.AnomalyCounts()["altitude/altitude-jump"]);
        Assert.Equal(50, runMetrics.Tss!.Value, 6);
    }

    // ------------------------------------------------------------------ DEC-015: profilo con storico

    [Fact]
    public async Task ProfileHistory_PicksTheValueInForceAtTheActivityDay()
    {
        var userId = Guid.NewGuid();
        await MetricsData.SetProfileAsync(db, userId, ProfileKinds.Ftp, new DateOnly(2026, 1, 1), 200);
        await MetricsData.SetProfileAsync(db, userId, ProfileKinds.Ftp, new DateOnly(2026, 6, 1), 250);
        await MetricsData.SetProfileAsync(db, userId, ProfileKinds.Ftp, new DateOnly(2026, 9, 1), 300);

        // Un'ora a 250 W: TSS = 100 * (250 / FTP)^2.
        async Task<double> TssAtAsync(DateTimeOffset start) =>
            (await StoreAsync(userId, Ride(NewExternalId(), power: _ => 250.0, start: start))).Tss!.Value;

        Assert.Equal(156.25, await TssAtAsync(new DateTimeOffset(2025, 12, 15, 8, 0, 0, TimeSpan.Zero)), 6);   // prima del primo valore: vale il primo (200)
        Assert.Equal(156.25, await TssAtAsync(new DateTimeOffset(2026, 2, 1, 8, 0, 0, TimeSpan.Zero)), 6);     // tra la prima e la seconda: 200
        Assert.Equal(156.25, await TssAtAsync(new DateTimeOffset(2026, 5, 31, 23, 59, 0, TimeSpan.Zero)), 6);  // il giorno prima del cambio: ancora 200
        Assert.Equal(100, await TssAtAsync(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero)), 6);        // il giorno del cambio: vale il nuovo (250)
        Assert.Equal(100, await TssAtAsync(new DateTimeOffset(2026, 7, 10, 8, 0, 0, TimeSpan.Zero)), 6);       // tra la seconda e la terza: 250
        Assert.Equal(100 * Math.Pow(250.0 / 300, 2), await TssAtAsync(new DateTimeOffset(2026, 11, 1, 8, 0, 0, TimeSpan.Zero)), 6);   // dopo l'ultimo: 300
    }

    [Fact]
    public async Task Ac006_HeartRateZones_UseTheMaximumInForceAtTheActivityDate()
    {
        var userId = Guid.NewGuid();
        await MetricsData.SetProfileAsync(db, userId, ProfileKinds.HeartRateRest, new DateOnly(2020, 1, 1), 50);
        await MetricsData.SetProfileAsync(db, userId, ProfileKinds.HeartRateMax, new DateOnly(2026, 1, 1), 190);
        await MetricsData.SetProfileAsync(db, userId, ProfileKinds.HeartRateMax, new DateOnly(2026, 7, 1), 186);

        var march = await StoreAsync(userId, Ride(NewExternalId(), heartRate: _ => 150.0, start: new DateTimeOffset(2026, 3, 10, 8, 0, 0, TimeSpan.Zero)));
        var august = await StoreAsync(userId, Ride(NewExternalId(), heartRate: _ => 150.0, start: new DateTimeOffset(2026, 8, 10, 8, 0, 0, TimeSpan.Zero)));

        // Primo limite = riposo + 60% della riserva: 50 + 0,6 * 140 = 134 con FC massima 190; 50 + 0,6 * 136 = 131,6 con 186.
        Assert.Equal(134, march.ZoneLimitsOf("hr")![0], 6);
        Assert.Equal(131.6, august.ZoneLimitsOf("hr")![0], 6);
    }

    [Fact]
    public async Task ActivityDay_IsTheUtcDayOfTheStart()
    {
        var userId = await UserWithFullProfileAsync();

        // 00:30 a +01:00 del 2 marzo sono le 23:30 UTC dell'1 marzo.
        var beforeMidnightUtc = await StoreAsync(userId, Ride(NewExternalId(), start: new DateTimeOffset(2026, 3, 2, 0, 30, 0, TimeSpan.FromHours(1))));
        var atMidnightUtc = await StoreAsync(userId, Ride(NewExternalId(), start: new DateTimeOffset(2026, 3, 2, 0, 0, 0, TimeSpan.Zero)));

        Assert.Equal(new DateOnly(2026, 3, 1), beforeMidnightUtc.Day);
        Assert.Equal(new DateOnly(2026, 3, 2), atMidnightUtc.Day);
    }

    // ------------------------------------------------------------------ AC-009: zone sostituite

    [Fact]
    public async Task ZoneOverrides_ReplaceTheDefaultLimits_AndDoNotNeedTheThresholds()
    {
        var userId = Guid.NewGuid();   // nessun profilo: i limiti dell'utente bastano
        await MetricsData.SetZoneOverrideAsync(db, userId, ZoneMetrics.HeartRate, [120, 140, 160, 180]);
        await MetricsData.SetZoneOverrideAsync(db, userId, ZoneMetrics.Power, [100, 150, 200, 250, 300, 400]);

        var metrics = await StoreAsync(userId, Ride(NewExternalId(), heartRate: _ => 150.0));

        Assert.Equal("custom", metrics.ZoneMethodOf("hr"));
        Assert.Equal([120.0, 140, 160, 180], metrics.ZoneLimitsOf("hr")!);
        Assert.Equal([0.0, 0, 3600, 0, 0], metrics.ZoneSecondsOf("hr")!);        // 150 bpm: 140 <= 150 < 160
        Assert.Equal([0.0, 0, 0, 3600, 0, 0, 0], metrics.ZoneSecondsOf("power")!);   // 200 W: 200 <= 200 < 250
        Assert.Equal("missing-threshold", metrics.OmittedReason("tss"));   // le zone sostituite non danno la soglia al carico
    }

    [Fact]
    public async Task ZoneOverrides_OfOneMetric_LeaveTheOthersAtTheirDefaults()
    {
        var userId = await UserWithFullProfileAsync();
        await MetricsData.SetZoneOverrideAsync(db, userId, ZoneMetrics.HeartRate, [120, 140, 160, 180]);

        var metrics = await StoreAsync(userId, Ride(NewExternalId(), heartRate: _ => 150.0));

        Assert.Equal("custom", metrics.ZoneMethodOf("hr"));
        Assert.Equal("power-coggan-7", metrics.ZoneMethodOf("power"));
    }

    [Theory]
    [InlineData(new double[] { 330, 300, 270, 250 })]   // dal ritmo piu' lento: come le zone crescono di intensita'
    [InlineData(new double[] { 250, 270, 300, 330 })]   // dal piu' veloce: l'ordine dato non conta
    public async Task RunPaceZoneOverrides_AreInSecondsPerKmAndConvertedToSpeed(double[] secondsPerKm)
    {
        var userId = await UserWithFullProfileAsync();
        await MetricsData.SetZoneOverrideAsync(db, userId, ZoneMetrics.RunPace, secondsPerKm);
        var data = Streams.Activity(NewExternalId(), Sport.Run, Streams.Build(1801, speed: _ => 3.5), distance: 6300, moving: 1800);

        var metrics = await StoreAsync(userId, data);

        // Limiti in m/s: 1000/330 = 3,03; 1000/300 = 3,33; 1000/270 = 3,70; 1000/250 = 4,0. 3,5 m/s sta nella terza zona.
        Assert.Equal("custom", metrics.ZoneMethodOf("run_pace"));
        var limits = metrics.ZoneLimitsOf("run_pace")!;
        Assert.Equal(1000.0 / 330, limits[0], 6);
        Assert.Equal(1000.0 / 250, limits[3], 6);
        Assert.Equal([0.0, 0, 1800, 0, 0], metrics.ZoneSecondsOf("run_pace")!);
    }

    [Fact]
    public async Task InvalidZoneOverrides_AreOmittedAsInvalidLimits_NotSilentlyReplacedByTheDefaults()
    {
        var userId = await UserWithFullProfileAsync();
        await MetricsData.SetZoneOverrideAsync(db, userId, ZoneMetrics.HeartRate, [120, 140, 160]);   // ne servono quattro

        var metrics = await StoreAsync(userId, Ride(NewExternalId(), heartRate: _ => 150.0));

        Assert.Equal("invalid-limits", metrics.OmittedReason("zones.hr"));
        Assert.Null(metrics.ZoneSecondsOf("hr"));
    }

    // ------------------------------------------------------------------ sostituzione, cancellazione, idempotenza

    [Fact]
    public async Task Update_ThatChangesTheStream_ReplacesMetricsAndRecords_RemovingTheRecordsThatAreGone()
    {
        var userId = await UserWithFullProfileAsync();
        var clock = new ManualTimeProvider(TestCalculator.Now);
        var externalId = NewExternalId();
        var first = await StoreAsync(userId, Ride(externalId), clock: clock);
        Assert.Equal(5, (await MetricsData.BestEffortsAsync(db, userId, "file", externalId)).Count);

        clock.Advance(TimeSpan.FromHours(1));
        // Aggiornamento: 400 punti a 300 W, il giorno dopo; i record a 20 e 60 minuti non ci sono piu'.
        var changed = Ride(externalId, points: 400, power: _ => 300.0, start: T0.AddDays(1));
        await Apply.InTransactionAsync(db, new AppliedEvent.Updated(Updated(userId, changed, T0.AddSeconds(10))), clock: clock);

        var second = Assert.IsType<MetricsRow>(await MetricsData.MetricsAsync(db, userId, "file", externalId));
        Assert.Equal(first.ActivityId, second.ActivityId);   // stessa riga di attivita': le metriche sono sostituite, non aggiunte
        Assert.Equal(1, await AnalyticsData.CountAsync(db, "activity_metrics", userId));
        Assert.Equal(new DateOnly(2026, 3, 2), second.Day);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, second.ComputedAt);
        Assert.Equal(399 * 300 * 1.5 / (200 * 3600) * 100, second.Tss!.Value, 6);   // 399 s a 300 W con FTP 200: IF 1,5
        var records = await MetricsData.BestEffortsAsync(db, userId, "file", externalId);
        Assert.Equal(["power/1min", "power/5min", "power/5s"], records.Keys.Order(StringComparer.Ordinal));
        Assert.All(records.Values, v => Assert.Equal(300, v, 6));
        Assert.Equal("insufficient-data", second.OmittedReason("record.power.20min"));
        Assert.Equal(3, await AnalyticsData.CountAsync(db, "best_efforts", userId));
    }

    [Fact]
    public async Task Removal_TakesMetricsAndRecordsAway()
    {
        var userId = await UserWithFullProfileAsync();
        var externalId = NewExternalId();
        await StoreAsync(userId, Ride(externalId));
        Assert.Equal(1, await AnalyticsData.CountAsync(db, "activity_metrics", userId));
        Assert.Equal(5, await AnalyticsData.CountAsync(db, "best_efforts", userId));

        await Apply.InTransactionAsync(db, new AppliedEvent.Removed(Removed(userId, "file", externalId, T0.AddSeconds(5))));

        Assert.Null(await MetricsData.MetricsAsync(db, userId, "file", externalId));
        Assert.Equal(0, await AnalyticsData.CountAsync(db, "activity_metrics", userId));
        Assert.Equal(0, await AnalyticsData.CountAsync(db, "best_efforts", userId));
    }

    [Fact]
    public async Task RecalculatingTheSameActivity_GivesTheSameResultInTheSameRow()
    {
        var userId = await UserWithFullProfileAsync();
        var data = Ride(NewExternalId(), heartRate: _ => 150.0);
        var first = await StoreAsync(userId, data);
        var firstRecords = await MetricsData.BestEffortsAsync(db, userId, data.Source, data.ExternalId);
        var clock = new ManualTimeProvider(TestCalculator.Now.AddDays(1));

        await MigratedDatabase.EnsureAsync(db);
        await using (var context = MigratedDatabase.NewContext(db))
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            var calculator = TestCalculator.For(context, clock: clock);
            Assert.True(await calculator.CalculateAsync((await AnalyticsData.ActivityAsync(db, userId, data.Source, data.ExternalId))!.Id, CancellationToken.None));
            Assert.True(await calculator.CalculateAsync((await AnalyticsData.ActivityAsync(db, userId, data.Source, data.ExternalId))!.Id, CancellationToken.None));
            await transaction.CommitAsync();
        }

        var again = Assert.IsType<MetricsRow>(await MetricsData.MetricsAsync(db, userId, data.Source, data.ExternalId));
        Assert.Equal(first.WithoutInstant(), again.WithoutInstant());
        Assert.Equal(clock.GetUtcNow().UtcDateTime, again.ComputedAt);
        Assert.Equal(firstRecords, await MetricsData.BestEffortsAsync(db, userId, data.Source, data.ExternalId));
        Assert.Equal(1, await AnalyticsData.CountAsync(db, "activity_metrics", userId));
    }

    [Fact]
    public async Task CalculatingAnActivityThatIsGone_DoesNothing()
    {
        await MigratedDatabase.EnsureAsync(db);
        await using var context = MigratedDatabase.NewContext(db);
        await using var transaction = await context.Database.BeginTransactionAsync();

        Assert.False(await TestCalculator.For(context).CalculateAsync(Guid.NewGuid(), CancellationToken.None));
    }

    // ------------------------------------------------------------------ versione dell'algoritmo

    [Fact]
    public async Task AlgorithmVersion_ComesFromTheProvider()
    {
        var userId = await UserWithFullProfileAsync();

        var metrics = await StoreAsync(userId, Ride(NewExternalId()), version: 7);

        Assert.Equal(7, metrics.AlgorithmVersion);
    }

    [Fact]
    public void TheDefaultProvider_IsTheConstantOfTheFormulas()
    {
        Assert.Equal(AlgorithmInfo.Version, new AlgorithmVersionProvider().Version);
    }

    // ------------------------------------------------------------------ transazione e riservatezza

    [Fact]
    public async Task TheCalculator_WithoutATransaction_ThrowsBeforeWriting_WithoutValuesInTheMessage()
    {
        var userId = Guid.NewGuid();
        await MetricsData.SetProfileAsync(db, userId, ProfileKinds.Ftp, new DateOnly(2020, 1, 1), 287.654);
        var data = Ride(NewExternalId());
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, data, T0)));
        var rowId = (await AnalyticsData.ActivityAsync(db, userId, data.Source, data.ExternalId))!.Id;
        await AnalyticsData.ExecuteAsync(db, "DELETE FROM analytics.activity_metrics WHERE activity_id = @a", ("a", rowId));
        await using var context = MigratedDatabase.NewContext(db);   // nessuna transazione

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => TestCalculator.For(context).CalculateAsync(rowId, CancellationToken.None));

        Assert.DoesNotContain("287.654", error.Message, StringComparison.Ordinal);
        Assert.Null(await MetricsData.MetricsAsync(db, userId, data.Source, data.ExternalId));   // nulla scritto
    }

    [Fact]
    public async Task Calculation_LogsNothingFromTheProfileOrTheStream()
    {
        const string ftp = "287.654", weight = "73.4321", birth = "1987-03-09", heartRate = "191.77", latitude = "47.3769123", power = "317.25";
        var userId = Guid.NewGuid();
        var from = new DateOnly(2020, 1, 1);
        await MetricsData.SetProfileAsync(db, userId, ProfileKinds.Ftp, from, double.Parse(ftp, System.Globalization.CultureInfo.InvariantCulture));
        await MetricsData.SetProfileAsync(db, userId, ProfileKinds.Weight, from, double.Parse(weight, System.Globalization.CultureInfo.InvariantCulture));
        await MetricsData.SetProfileAsync(db, userId, ProfileKinds.BirthDate, from, text: birth);
        await MetricsData.SetProfileAsync(db, userId, ProfileKinds.Sex, from, text: "female");
        await MetricsData.SetProfileAsync(db, userId, ProfileKinds.HeartRateMax, from, double.Parse(heartRate, System.Globalization.CultureInfo.InvariantCulture));
        await MetricsData.SetProfileAsync(db, userId, ProfileKinds.HeartRateRest, from, 49.5);
        var provider = new CapturingLoggerProvider();
        using var loggers = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(provider));
        await MigratedDatabase.EnsureAsync(db);
        var data = Ride(NewExternalId(), power: _ => double.Parse(power, System.Globalization.CultureInfo.InvariantCulture), heartRate: _ => 150.0) with
        {
            Stream = Streams.Build(
                3601, power: _ => double.Parse(power, System.Globalization.CultureInfo.InvariantCulture), heartRate: _ => 150.0,
                latitude: _ => double.Parse(latitude, System.Globalization.CultureInfo.InvariantCulture), longitude: _ => 8.5417456),
        };

        await using (var context = MigratedDatabase.NewContext(db, loggers))
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            await new ActivityStoredHandler(context, TestCalculator.For(context)).HandleAsync(Stored(userId, data, T0), CancellationToken.None);
            await transaction.CommitAsync();
        }

        Assert.NotEmpty(provider.Messages);   // il logger vede davvero i messaggi del contesto (comandi, transazione)
        foreach (var value in new[] { ftp, weight, birth, heartRate, latitude, power, "8.5417456", userId.ToString("D") })
        {
            Assert.DoesNotContain(provider.Messages, message => message.Contains(value, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void EveryFormulaMethodConstant_HasACodeThatFitsTheColumn_AndTheStoredOnesAreMapped()
    {
        // Tutte le costanti pubbliche Method* della libreria Formulas (una costante aggiunta senza mappatura viene vista qui).
        var constants = typeof(AlgorithmInfo).Assembly.GetExportedTypes()
            .SelectMany(t => t.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
            .Where(f => f.IsLiteral && f.FieldType == typeof(string) && f.Name.StartsWith("Method", StringComparison.Ordinal))
            .Select(f => (string)f.GetRawConstantValue()!)
            .Distinct()
            .ToList();
        Assert.Contains(Estimates.MethodVo2Run, constants);   // la reflection trova davvero le costanti
        Assert.Contains(Distance.MethodHaversine, constants);

        // Metodi che le formule nominano senza costante pubblica (variabili locali), salvati nelle colonne dei metodi.
        string[] withoutConstant =
        [
            "power-np-coggan", "pace-run-rtss", "pace-swim-stss", "hr-banister-trimp", "hr-banister-trimp-male", "hr-banister-trimp-female",
        ];
        var methods = constants.Concat(withoutConstant).Distinct().ToList();
        foreach (var method in methods)
        {
            Assert.InRange(MethodCodes.Encode(method).Length, 1, MethodCodes.MaxLength);
        }

        // I codici sono unici tra metodi diversi.
        Assert.Equal(methods.Count, methods.Select(MethodCodes.Encode).Distinct().Count());

        // Quelli salvati in activity_metrics (VO2max, energia, carico) hanno un codice esplicito e reversibile.
        foreach (var method in methods.Where(m => m.StartsWith("vo2max-acsm", StringComparison.Ordinal) || m.StartsWith("energy-", StringComparison.Ordinal)
            || withoutConstant.Contains(m)))
        {
            Assert.True(MethodCodes.IsMapped(method), $"metodo senza codice esplicito: {method}");
            Assert.Equal(method, MethodCodes.Decode(MethodCodes.Encode(method)));
        }
    }

    [Fact]
    public void AnUnmappedLongMethod_FallsBackToAUniqueDeterministicCode_WithoutThrowing()
    {
        const string method = "energy-nuovo-metodo-lunghissimo-v2";
        const string other = "energy-nuovo-metodo-lunghissimo-v3";   // stessi primi 9 caratteri e stessa lunghezza

        var code = MethodCodes.Encode(method);

        Assert.Equal(MethodCodes.MaxLength, code.Length);
        Assert.StartsWith("energy-nu~", code, StringComparison.Ordinal);
        Assert.Matches("^energy-nu~[0-9a-f]{6}$", code);
        Assert.Equal(code, MethodCodes.Encode(method));
        Assert.NotEqual(code, MethodCodes.Encode(other));
        Assert.False(MethodCodes.IsMapped(method));
        Assert.Equal("breve", MethodCodes.Encode("breve"));
    }
}
