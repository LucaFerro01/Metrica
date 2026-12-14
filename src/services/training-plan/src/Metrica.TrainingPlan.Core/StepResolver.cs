namespace Metrica.TrainingPlan.Core;

/// <summary>
/// Risolve i target degli step in valori assoluti con le soglie e le zone dell'atleta (REQ-003, REQ-004, REQ-005). Funzione pura.
/// </summary>
/// <remarks>
/// Regole.
/// <list type="bullet">
/// <item>Precedenza al relativo: se lo step ha un target relativo risolvibile (zona presente, oppure soglia valida) si usa quello (origine
/// <see cref="TargetOrigin.Relative"/>); se non e' risolvibile e c'e' un target assoluto valido si usa l'assoluto (origine
/// <see cref="TargetOrigin.Absolute"/>, il motivo del relativo resta in <see cref="ResolvedStep.RelativeUnresolvedReason"/>); altrimenti lo step e' non risolto.</item>
/// <item>Zona: i limiti della fascia nell'unita' del set. Per i ritmi il limite inferiore e' il piu' lento (numericamente maggiore); il risultato e' ordinato
/// (<see cref="ResolvedTarget.Min"/> &lt;= <see cref="ResolvedTarget.Max"/>), un limite assente resta aperto.</item>
/// <item>Percentuale di FC massima o FTP: <c>pct/100 * soglia</c> (FC: sulla FC massima, non sulla riserva).</item>
/// <item>Percentuale per i ritmi: si applica alla VELOCITA' di soglia (m/s): <c>v = pct/100 * v_soglia</c>, poi si converte nell'unita' del ritmo
/// (corsa s/km = 1000/v; nuoto s/100 m = 100/v). Il 95% e' quindi un ritmo piu' lento della soglia; la percentuale minore da' il ritmo piu' lento (valore maggiore).</item>
/// <item>Velocita' di uno step (per ricavare durata e distanza): per i target di ritmo o velocita' e' la media aritmetica delle velocita' dei due limiti
/// (serve entrambi: con un limite aperto non c'e' velocita').</item>
/// <item>Step a fine libera: durata e distanza restano ignote. Multisport: ogni segmento si risolve con il proprio sport; le transizioni hanno solo durata.</item>
/// </list>
/// Il documento si assume validato (<see cref="WorkoutValidator"/>); nodi nulli sono ignorati.
/// </remarks>
public static class StepResolver
{
    public static ResolvedWorkout Resolve(WorkoutDocument document, AthleteThresholds thresholds, AthleteZones zones)
    {
        ArgumentNullException.ThrowIfNull(document);
        thresholds ??= AthleteThresholds.Empty;
        zones ??= AthleteZones.Empty;

        var segments = new List<ResolvedSegment>();
        if (document.Segments is { } documentSegments && document.Nodes is null)
        {
            for (var i = 0; i < documentSegments.Count; i++)
            {
                var path = $"segments[{i}]";
                switch (documentSegments[i])
                {
                    case SportSegment segment:
                        segments.Add(new ResolvedSegment(path, segment.Sport, null, ResolveNodes(segment.Nodes, path + ".nodes", segment.Sport, thresholds, zones)));
                        break;
                    case TransitionSegment transition:
                        segments.Add(new ResolvedSegment(path, null, transition.DurationSeconds, []));
                        break;
                }
            }
        }
        else
        {
            segments.Add(new ResolvedSegment("nodes", document.Sport, null, ResolveNodes(document.Nodes, "nodes", document.Sport, thresholds, zones)));
        }

        return new ResolvedWorkout(document.Sport, segments);
    }

    private static List<ResolvedStep> ResolveNodes(IReadOnlyList<WorkoutNode>? nodes, string path, WorkoutSport sport, AthleteThresholds thresholds, AthleteZones zones)
    {
        var steps = new List<ResolvedStep>();
        Walk(nodes, path, 1);
        return steps;

        void Walk(IReadOnlyList<WorkoutNode>? list, string listPath, long repetitions)
        {
            if (list is null)
            {
                return;
            }

            for (var i = 0; i < list.Count; i++)
            {
                var nodePath = $"{listPath}[{i}]";
                switch (list[i])
                {
                    case WorkoutStep step:
                        steps.Add(ResolveStep(step, nodePath, repetitions, thresholds, zones));
                        break;
                    case RepeatBlock block:
                        Walk(block.Children, nodePath + ".children", repetitions * Math.Max(block.Repetitions, 1));
                        break;
                }
            }
        }
    }

    private static ResolvedStep ResolveStep(WorkoutStep step, string path, long repetitions, AthleteThresholds thresholds, AthleteZones zones)
    {
        ResolvedTarget? target = null;
        var origin = TargetOrigin.None;
        RelativeBasis? basis = null;
        string? relativeFailure = null, relativeDetail = null, absoluteFailure = null;

        if (step.Relative is { } relative)
        {
            var outcome = ResolveRelative(relative, thresholds, zones);
            if (outcome.Target is not null)
            {
                target = outcome.Target;
                origin = TargetOrigin.Relative;
                basis = outcome.Basis;
            }
            else
            {
                relativeFailure = outcome.Reason;
                relativeDetail = outcome.Detail;
            }
        }

        if (target is null && step.Absolute is { } absolute)
        {
            (target, absoluteFailure) = ResolveAbsolute(absolute);
            if (target is not null)
            {
                origin = TargetOrigin.Absolute;
            }
        }

        var status = target is not null
            ? StepStatus.Resolved
            : StepStatus.Unresolved(relativeFailure ?? absoluteFailure ?? StepReasons.NoTarget, relativeFailure is not null ? relativeDetail : null);

        double? speed = target is null ? null : SpeedOf(target);

        double? seconds = null, meters = null;
        string? durationReason = null, distanceReason = null;
        var duration = step.Duration;
        var valid = duration?.Value is { } v && double.IsFinite(v) && v > 0;
        switch (duration?.Kind)
        {
            case DurationKind.Time when valid:
                seconds = duration!.Value;
                meters = speed is { } s1 ? seconds * s1 : null;
                distanceReason = meters is null ? StepReasons.DistanceUnknown : null;
                break;
            case DurationKind.Distance when valid:
                meters = duration!.Value;
                seconds = speed is { } s2 ? meters / s2 : null;
                durationReason = seconds is null ? StepReasons.DurationUnknown : null;
                break;
            case DurationKind.Open:
                durationReason = distanceReason = StepReasons.OpenStep;
                break;
            default:
                durationReason = distanceReason = StepReasons.InvalidDuration;
                break;
        }

        return new ResolvedStep(path, step.Kind, duration?.Kind, seconds, meters, durationReason, distanceReason, target, origin, basis,
            relativeFailure, speed, status, repetitions);
    }

    private static (ResolvedTarget? Target, string? Reason) ResolveAbsolute(AbsoluteTarget absolute)
    {
        if (absolute.Min is null && absolute.Max is null)
        {
            return (null, StepReasons.NoTarget);
        }

        if (!Enum.IsDefined(absolute.Unit) || !IsValidBound(absolute.Min) || !IsValidBound(absolute.Max)
            || (absolute.Min is { } min && absolute.Max is { } max && min > max))
        {
            return (null, StepReasons.InvalidTarget);
        }

        return (new ResolvedTarget(absolute.Unit, absolute.Min, absolute.Max), null);
    }

    private static bool IsValidBound(double? value) => value is null || (double.IsFinite(value.Value) && value.Value >= 0);

    private readonly record struct RelativeOutcome(ResolvedTarget? Target, RelativeBasis? Basis, string? Reason, string? Detail);

    private static RelativeOutcome Fail(string reason, string? detail = null) => new(null, null, reason, detail);

    private static RelativeOutcome ResolveRelative(RelativeTarget relative, AthleteThresholds thresholds, AthleteZones zones)
    {
        if (!Enum.IsDefined(relative.Metric))
        {
            return Fail(StepReasons.InvalidTarget);
        }

        return relative.Zone is { } zone ? ResolveZone(relative.Metric, zone, zones) : ResolvePercent(relative, thresholds);
    }

    private static TargetUnit UnitOf(ZoneMetric metric) => metric switch
    {
        ZoneMetric.Hr => TargetUnit.Bpm,
        ZoneMetric.Power => TargetUnit.Watt,
        ZoneMetric.RunPace => TargetUnit.SecondsPerKm,
        _ => TargetUnit.SecondsPer100m,
    };

    private static RelativeOutcome ResolveZone(ZoneMetric metric, int zone, AthleteZones zones)
    {
        var set = zones.Get(metric);
        if (set is null)
        {
            return Fail(StepReasons.MissingZone);
        }

        if (set.Bands is null)
        {
            return Fail(StepReasons.MissingZone, set.OmittedReason);
        }

        var band = set.Bands.FirstOrDefault(b => b is not null && b.Number == zone);
        if (band is null)
        {
            return Fail(StepReasons.MissingZone, "zone-not-found");
        }

        if (set.Unit != UnitOf(metric) || !IsValidBound(band.Lower) || !IsValidBound(band.Upper) || (band.Lower is null && band.Upper is null))
        {
            return Fail(StepReasons.InvalidZone);
        }

        double? min, max;
        if (band.Lower is { } lower && band.Upper is { } upper)
        {
            (min, max) = (Math.Min(lower, upper), Math.Max(lower, upper));
        }
        else if (metric is ZoneMetric.RunPace or ZoneMetric.SwimPace)
        {
            (min, max) = (band.Upper, band.Lower);   // ritmo: l'inferiore e' il piu' lento, quindi il massimo numerico
        }
        else
        {
            (min, max) = (band.Lower, band.Upper);
        }

        return new RelativeOutcome(new ResolvedTarget(set.Unit, min, max), RelativeBasis.Zone, null, null);
    }

    private static RelativeOutcome ResolvePercent(RelativeTarget relative, AthleteThresholds thresholds)
    {
        if (relative.PercentMin is not { } pctMin || relative.PercentMax is not { } pctMax
            || !double.IsFinite(pctMin) || !double.IsFinite(pctMax) || pctMin <= 0 || pctMax <= 0)
        {
            return Fail(StepReasons.InvalidTarget);
        }

        var (low, high) = (Math.Min(pctMin, pctMax), Math.Max(pctMin, pctMax));
        var threshold = relative.Metric switch
        {
            ZoneMetric.Hr => thresholds.HrMax,
            ZoneMetric.Power => thresholds.FtpWatts,
            ZoneMetric.RunPace => thresholds.RunThresholdSpeedMetersPerSecond,
            _ => thresholds.CssMetersPerSecond,
        };
        if (threshold is null)
        {
            return Fail(StepReasons.MissingThreshold);
        }

        if (!double.IsFinite(threshold.Value) || threshold.Value <= 0)
        {
            return Fail(StepReasons.InvalidThreshold);
        }

        var unit = UnitOf(relative.Metric);
        double min, max;
        if (UnitConversions.IsSpeedUnit(unit))
        {
            // percentuale sulla velocita' di soglia; il ritmo piu' veloce (minore) corrisponde alla percentuale maggiore
            var fast = UnitConversions.FromMetersPerSecond(unit, high / 100 * threshold.Value);
            var slow = UnitConversions.FromMetersPerSecond(unit, low / 100 * threshold.Value);
            if (fast is not { } f || slow is not { } s)
            {
                return Fail(StepReasons.InvalidTarget);
            }

            (min, max) = (f, s);
        }
        else
        {
            (min, max) = (low / 100 * threshold.Value, high / 100 * threshold.Value);
        }

        return new RelativeOutcome(new ResolvedTarget(unit, min, max), RelativeBasis.PercentOfThreshold, null, null);
    }

    /// <summary>Velocita' media (m/s) dei due limiti di un target di ritmo o velocita'; <c>null</c> per watt e bpm o con un limite aperto.</summary>
    private static double? SpeedOf(ResolvedTarget target)
    {
        if (!UnitConversions.IsSpeedUnit(target.Unit) || target.Min is not { } min || target.Max is not { } max)
        {
            return null;
        }

        return UnitConversions.ToMetersPerSecond(target.Unit, min) is { } a && UnitConversions.ToMetersPerSecond(target.Unit, max) is { } b
            ? (a + b) / 2
            : null;
    }
}
