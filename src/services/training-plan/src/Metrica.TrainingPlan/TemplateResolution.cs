using System.Text.Json;
using Metrica.TrainingPlan.Core;

namespace Metrica.TrainingPlan;

/// <summary>Dal documento (Core) ai dati dell'API: risoluzione dei target, totali pianificati e nomi del contratto. Solo codici e numeri.</summary>
internal static class TemplateResolution
{
    /// <summary>Dichiarazione del metodo del carico (REQ-007): il TSS pianificato usa le stesse formule di analytics per il TSS svolto.</summary>
    public const string LoadMethodNote =
        "TSS pianificato con le stesse formule di analytics per il TSS svolto (potenza per la bici, ritmo per corsa e nuoto, FC come ripiego); i metodi usati sono in loadMethods.";

    public static string UnitName(TargetUnit unit) => unit switch
    {
        TargetUnit.Watt => "watt",
        TargetUnit.Bpm => "bpm",
        TargetUnit.SecondsPerKm => "s/km",
        TargetUnit.SecondsPer100m => "s/100m",
        TargetUnit.MetersPerSecond => "m/s",
        _ => throw new ArgumentOutOfRangeException(nameof(unit)),
    };

    private static string KindName(StepKind kind) => kind switch
    {
        StepKind.Warmup => "warmup",
        StepKind.Work => "work",
        StepKind.Recovery => "recovery",
        StepKind.Cooldown => "cooldown",
        _ => "other",
    };

    private static string? DurationName(DurationKind? kind) => kind switch
    {
        DurationKind.Time => "time",
        DurationKind.Distance => "distance",
        DurationKind.Open => "open",
        _ => null,
    };

    /// <summary>I valori non finiti non sono rappresentabili in JSON: diventano assenti.</summary>
    private static double? Finite(double? value) => value is { } v && double.IsFinite(v) ? v : null;

    /// <summary>Il documento come <see cref="JsonElement"/>, riscritto dal Core (forma canonica).</summary>
    public static JsonElement DocumentElement(WorkoutDocument document)
    {
        using var parsed = JsonDocument.Parse(WorkoutDocumentJson.Serialize(document));
        return parsed.RootElement.Clone();
    }

    public static PlannedTotals Totals(WorkoutDocument document, AthleteThresholds thresholds, AthleteZones zones, out ResolvedWorkout resolved)
    {
        resolved = StepResolver.Resolve(document, thresholds, zones);
        return PlannedTotals.Compute(resolved, thresholds);
    }

    public static ResolvedTemplate Map(ResolvedWorkout resolved, PlannedTotals totals)
    {
        var loads = totals.StepLoads.ToDictionary(l => l.Path, StringComparer.Ordinal);
        var segments = resolved.Segments.Select(segment => new ResolvedSegmentEntry(
            segment.Path,
            segment.Sport is { } sport ? TemplateRequestParser.Name(sport) : null,
            Finite(segment.TransitionSeconds),
            [.. segment.Steps.Select(step => MapStep(step, loads.GetValueOrDefault(step.Path)))])).ToList();

        var loadReasons = totals.StepLoads
            .Where(l => l.OmissionReason is not null)
            .Select(l => new PartialReasonEntry(l.Path, l.OmissionReason!))
            .ToList();
        return new ResolvedTemplate(
            segments,
            new PlannedTotalsEntry(
                Finite(totals.DurationSeconds),
                totals.DurationPartial,
                Reasons(totals.DurationPartialReasons),
                Finite(totals.DistanceMeters),
                totals.DistancePartial,
                Reasons(totals.DistancePartialReasons),
                Finite(totals.LoadTss),
                totals.LoadPartial,
                loadReasons,
                totals.Methods,
                LoadMethodNote));
    }

    private static List<PartialReasonEntry> Reasons(IReadOnlyList<PartialReason> reasons) =>
        [.. reasons.Select(r => new PartialReasonEntry(r.Path, r.Reason))];

    private static ResolvedStepEntry MapStep(ResolvedStep step, StepLoad? load) => new(
        step.Path,
        KindName(step.Kind),
        DurationName(step.DurationKind),
        Finite(step.DurationSeconds),
        Finite(step.DistanceMeters),
        step.DurationUnknownReason,
        step.DistanceUnknownReason,
        step.Repetitions,
        step.Status.IsResolved ? "resolved" : "unresolved",
        step.Status.Reason,
        step.Origin switch { TargetOrigin.Relative => "relative", TargetOrigin.Absolute => "absolute", _ => "none" },
        step.Basis switch { RelativeBasis.Zone => "zone", RelativeBasis.PercentOfThreshold => "percentOfThreshold", _ => null },
        step.RelativeUnresolvedReason,
        step.Target is { } target ? new ResolvedTargetEntry(UnitName(target.Unit), Finite(target.Min), Finite(target.Max)) : null,
        load is null
            ? null
            : new StepLoadEntry(Finite(load.Tss), Finite(load.TotalTss), Finite(load.IntensityFactor), load.Method, load.OmissionReason, load.PrimaryOmittedReason));
}
