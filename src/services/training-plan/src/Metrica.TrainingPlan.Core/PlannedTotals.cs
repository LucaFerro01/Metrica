using Metrica.Analytics.Formulas;

namespace Metrica.TrainingPlan.Core;

/// <summary>Motivo per cui un totale e' parziale: lo step (percorso nel documento) e il codice (<see cref="StepReasons"/>).</summary>
public sealed record PartialReason(string Path, string Reason);

/// <summary>
/// Carico pianificato di UNA esecuzione di uno step (DEC-003). Con carico non calcolabile <see cref="Tss"/> e <see cref="Method"/> sono <c>null</c>
/// e <see cref="OmissionReason"/> dice perche'. <see cref="PrimaryOmittedReason"/> e' valorizzato se si e' ripiegato sulla FC.
/// </summary>
public sealed record StepLoad(
    string Path,
    WorkoutSport Sport,
    long Repetitions,
    string? Method,
    double? Tss,
    double? IntensityFactor,
    double? DurationSeconds,
    string? OmissionReason,
    string? PrimaryOmittedReason)
{
    public bool IsComputable => Tss is not null;

    /// <summary>TSS di tutte le ripetizioni dello step.</summary>
    public double? TotalTss => Tss is { } tss ? tss * Repetitions : null;
}

/// <summary>
/// Totali pianificati di un template (durata, distanza, carico TSS) con le ripetizioni espanse; ogni totale dichiara se e' parziale e perche' (REQ-007).
/// Calcolo con <see cref="Compute"/>: funzione pura, nessun arrotondamento (lo fa chi presenta).
/// </summary>
/// <remarks>
/// Durata e distanza: somma sugli step noti x ripetizioni, piu' le transizioni (solo durata); ogni step ignoto rende il totale parziale
/// (il valore e' allora la somma dei soli step noti, <c>null</c> se nessuno e' noto). Il carico segue DEC-003: bici da potenza
/// (IF = watt / FTP, <c>power-np-coggan</c>), corsa e nuoto da ritmo (IF = velocita' / velocita' di soglia o CSS, <c>pace-run-rtss</c>,
/// <c>pace-swim-stss</c>), altrimenti FC (punto medio del target, FC massima e a riposo, <c>hr-banister-trimp[-male|-female]</c>); tutte via
/// <see cref="LoadFormulas"/>. La durata per il carico e' quella dello step (a distanza: metri / velocita' del target). Uno step non calcolabile rende
/// il carico parziale; le transizioni non hanno carico e non lo rendono parziale. Con soglie vuote (<see cref="AthleteThresholds.Empty"/>) durata e
/// distanza restano corrette per gli step a tempo o a distanza e per i target assoluti; i relativi sono non risolti e il carico e' nullo o parziale.
/// </remarks>
public sealed record PlannedTotals(
    double? DurationSeconds,
    bool DurationPartial,
    IReadOnlyList<PartialReason> DurationPartialReasons,
    double? DistanceMeters,
    bool DistancePartial,
    IReadOnlyList<PartialReason> DistancePartialReasons,
    double? LoadTss,
    bool LoadPartial,
    IReadOnlyList<StepLoad> StepLoads)
{
    /// <summary>Metodi di carico usati, senza ripetizioni, in ordine di comparsa.</summary>
    public IReadOnlyList<string> Methods => StepLoads.Where(l => l.Method is not null).Select(l => l.Method!).Distinct().ToList();

    public static PlannedTotals Compute(ResolvedWorkout resolved, AthleteThresholds thresholds)
    {
        ArgumentNullException.ThrowIfNull(resolved);
        thresholds ??= AthleteThresholds.Empty;

        double duration = 0, distance = 0, tss = 0;
        bool durationKnown = false, distanceKnown = false, loadKnown = false, loadPartial = false;
        var durationReasons = new List<PartialReason>();
        var distanceReasons = new List<PartialReason>();
        var loads = new List<StepLoad>();

        foreach (var segment in resolved.Segments)
        {
            if (segment.IsTransition)
            {
                if (segment.TransitionSeconds is { } seconds && double.IsFinite(seconds) && seconds >= 0)
                {
                    duration += seconds;
                    durationKnown = true;
                }
                else
                {
                    durationReasons.Add(new PartialReason(segment.Path, StepReasons.InvalidDuration));
                }

                continue;
            }

            var sport = segment.Sport!.Value;
            foreach (var step in segment.Steps)
            {
                if (step.DurationSeconds is { } d)
                {
                    duration += d * step.Repetitions;
                    durationKnown = true;
                }
                else
                {
                    durationReasons.Add(new PartialReason(step.Path, step.DurationUnknownReason ?? StepReasons.DurationUnknown));
                }

                if (step.DistanceMeters is { } m)
                {
                    distance += m * step.Repetitions;
                    distanceKnown = true;
                }
                else
                {
                    distanceReasons.Add(new PartialReason(step.Path, step.DistanceUnknownReason ?? StepReasons.DistanceUnknown));
                }

                var load = LoadOf(step, sport, thresholds);
                loads.Add(load);
                if (load.TotalTss is { } total)
                {
                    tss += total;
                    loadKnown = true;
                }
                else
                {
                    loadPartial = true;
                }
            }
        }

        return new PlannedTotals(
            durationKnown ? duration : null, durationReasons.Count > 0, durationReasons,
            distanceKnown ? distance : null, distanceReasons.Count > 0, distanceReasons,
            loadKnown ? tss : null, loadPartial, loads);
    }

    private static StepLoad Omit(ResolvedStep step, WorkoutSport sport, string reason, double? duration = null) =>
        new(step.Path, sport, step.Repetitions, null, null, null, duration, reason, null);

    private static StepLoad LoadOf(ResolvedStep step, WorkoutSport sport, AthleteThresholds thresholds)
    {
        if (step.DurationKind == DurationKind.Open)
        {
            return Omit(step, sport, StepReasons.OpenStep);
        }

        if (!step.Status.IsResolved)
        {
            return Omit(step, sport, step.Status.Reason ?? StepReasons.NoTarget, step.DurationSeconds);
        }

        if (step.DurationSeconds is not { } duration)
        {
            return Omit(step, sport, step.DurationUnknownReason ?? StepReasons.DurationUnknown);
        }

        var target = step.Target!;
        var (primary, primaryReason) = Primary(step, sport, duration, thresholds);
        if (primary is { IsOmitted: false })
        {
            return Ok(step, sport, primary, duration, null);
        }

        primaryReason ??= primary?.OmissionReason ?? StepReasons.NoTarget;
        if (target.Unit != TargetUnit.Bpm)
        {
            return Omit(step, sport, primaryReason, duration);
        }

        if (target.Midpoint is not { } heartRate)
        {
            return Omit(step, sport, StepReasons.OpenEndedTarget, duration);
        }

        var fallback = LoadFormulas.PlannedHeartRateLoad(duration, heartRate, thresholds.HrMax, thresholds.HrRest, thresholds.Sex);
        return fallback.IsOmitted
            ? Omit(step, sport, fallback.OmissionReason!, duration)
            : Ok(step, sport, fallback, duration, primaryReason);
    }

    private static StepLoad Ok(ResolvedStep step, WorkoutSport sport, MetricResult<LoadValue> result, double duration, string? primaryReason) =>
        new(step.Path, sport, step.Repetitions, result.Method, result.Value!.Tss, result.Value.IntensityFactor, duration, null, primaryReason);

    /// <summary>Metodo primario dello sport: risultato (se tentato) e motivo se non applicabile.</summary>
    private static (MetricResult<LoadValue>? Result, string? Reason) Primary(ResolvedStep step, WorkoutSport sport, double duration, AthleteThresholds thresholds)
    {
        var target = step.Target!;
        switch (sport)
        {
            case WorkoutSport.Ride:
                if (target.Unit != TargetUnit.Watt)
                {
                    return (null, StepReasons.NoPowerTarget);
                }

                if (target.Midpoint is not { } watts)
                {
                    return (null, StepReasons.OpenEndedTarget);
                }

                return ThresholdReason(thresholds.FtpWatts) is { } ftpReason
                    ? (null, ftpReason)
                    : (LoadFormulas.PlannedPowerLoad(duration, watts / thresholds.FtpWatts!.Value), null);

            case WorkoutSport.Run or WorkoutSport.Swim:
                if (step.TargetSpeedMetersPerSecond is not { } speed)
                {
                    return (null, UnitConversions.IsSpeedUnit(target.Unit) ? StepReasons.OpenEndedTarget : StepReasons.NoSpeedTarget);
                }

                var threshold = sport == WorkoutSport.Run ? thresholds.RunThresholdSpeedMetersPerSecond : thresholds.CssMetersPerSecond;
                return ThresholdReason(threshold) is { } reason
                    ? (null, reason)
                    : (LoadFormulas.PlannedPaceLoad(sport == WorkoutSport.Run ? FormulaSport.Run : FormulaSport.Swim, duration, speed / threshold!.Value), null);

            default:
                return (null, StepReasons.UnsupportedSport);
        }
    }

    private static string? ThresholdReason(double? value) =>
        value is null ? StepReasons.MissingThreshold : double.IsFinite(value.Value) && value.Value > 0 ? null : StepReasons.InvalidThreshold;
}
