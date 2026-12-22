using Metrica.TrainingPlan.Core;

namespace Metrica.TrainingPlan;

/// <summary>Motivi (<c>loadUnavailableReason</c>) per cui il carico dell'aderenza non c'e', oltre ai codici di <see cref="AnalyticsReasons"/> (<c>timeout</c>, <c>network</c>, ...).</summary>
internal static class AdherenceReasons
{
    /// <summary>Il TSS pianificato non si calcola per soglie o zone mancanti o non utilizzabili (AC-018).</summary>
    public const string ThresholdsMissing = "thresholds-missing";

    /// <summary>Il TSS pianificato non si calcola per altri motivi (step a fine libera, senza target, durata ignota) o e' solo parziale.</summary>
    public const string PlannedLoadUnavailable = "planned-load-unavailable";

    /// <summary><c>analytics</c> risponde ma non ha (ancora) il TSS dell'attivita'.</summary>
    public const string NotComputed = "not-computed";
}

/// <summary>
/// Aderenza di un abbinamento (REQ-028). <b>Volume</b>: durata e distanza svolte (<c>activity_facts</c>) su quelle pianificate, calcolate come fa
/// <see cref="MatchingService"/> (soglie e zone VUOTE: i numeri non dipendono da analytics e coincidono con quelli del matching); un rapporto e' <c>null</c> se la parte
/// pianificata e' ignota, parziale o non positiva, o se quella svolta e' ignota: mai una divisione per zero, mai NaN o infinito. <b>Carico</b>: TSS svolto dal batch di
/// <c>analytics</c> (token dell'utente, UNA chiamata per richiesta) su TSS pianificato con le soglie e le zone dell'atleta; se manca qualcosa il carico e' assente con il motivo.
/// </summary>
internal static class AdherenceCalculator
{
    public static PlannedTotals PlannedWithoutThresholds(WorkoutDocument document) =>
        TemplateResolution.Totals(document, AthleteThresholds.Empty, AthleteZones.Empty, out _);

    public static VolumeAdherence Volume(PlannedTotals planned, double? movingSeconds, double? distanceMeters) => new(
        Ratio(movingSeconds, planned.DurationSeconds, planned.DurationPartial),
        Ratio(distanceMeters, planned.DistanceMeters, planned.DistancePartial));

    /// <summary>Come <see cref="Volume(PlannedTotals, double?, double?)"/> per totali gia' sommati (Dashboard): stesse regole, stesso <c>Ratio</c>.</summary>
    public static VolumeAdherence Volume(double? plannedSeconds, bool secondsPartial, double? plannedMeters, bool metersPartial, double? movingSeconds, double? distanceMeters) => new(
        Ratio(movingSeconds, plannedSeconds, secondsPartial),
        Ratio(distanceMeters, plannedMeters, metersPartial));

    private static double? Ratio(double? performed, double? planned, bool plannedPartial)
    {
        if (plannedPartial || planned is not { } p || !double.IsFinite(p) || p <= 0 || performed is not { } a || !double.IsFinite(a) || a < 0)
        {
            return null;
        }

        var ratio = a / p;
        return double.IsFinite(ratio) ? ratio : null;
    }

    /// <summary>
    /// Il carico di un'attivita' abbinata alla voce con il documento <paramref name="document"/>. Prima soglie e zone (due chiamate insieme); se il TSS pianificato non
    /// si calcola il batch del TSS svolto NON si chiama. Nessun metodo lancia per un guasto di analytics: restituisce il motivo.
    /// </summary>
    public static async Task<(LoadAdherence? Load, string? Reason)> LoadAsync(IAnalyticsGateway analytics, WorkoutDocument document, Guid activityId, CancellationToken ct)
    {
        var thresholdsTask = analytics.GetThresholdsAsync(ct);
        var zonesTask = analytics.GetZonesAsync(ct);
        var thresholds = await thresholdsTask;
        var zones = await zonesTask;
        if ((thresholds.Reason ?? zones.Reason) is { } unavailable)
        {
            return (null, unavailable);
        }

        var totals = TemplateResolution.Totals(document, thresholds.Value!, zones.Value!, out _);
        if (totals.LoadTss is not { } planned || totals.LoadPartial || !double.IsFinite(planned) || planned < 0)
        {
            return (null, IsThresholdReason(totals) ? AdherenceReasons.ThresholdsMissing : AdherenceReasons.PlannedLoadUnavailable);
        }

        var loads = await analytics.GetActivityLoadAsync([activityId], ct);
        if (loads.Reason is { } failure)
        {
            return (null, failure);
        }

        if (!loads.Value!.TryGetValue(activityId, out var performed) || !double.IsFinite(performed.Tss))
        {
            return (null, AdherenceReasons.NotComputed);
        }

        double? ratio = planned > 0 ? performed.Tss / planned : null;
        return (new LoadAdherence(performed.Tss, planned, ratio is { } r && double.IsFinite(r) ? r : null), null);
    }

    internal static bool IsThresholdReason(PlannedTotals totals) =>
        totals.StepLoads.Any(l => l.OmissionReason is StepReasons.MissingThreshold or StepReasons.InvalidThreshold or StepReasons.MissingZone or StepReasons.InvalidZone);
}
