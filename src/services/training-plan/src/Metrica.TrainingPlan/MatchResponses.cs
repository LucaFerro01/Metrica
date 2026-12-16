using Metrica.TrainingPlan.Core;

namespace Metrica.TrainingPlan;

/// <summary>Dallo stato letto alla risposta dell'API (REQ-029): stato, motivi, spiegazione. Funzioni pure, nessun accesso a database o analytics.</summary>
internal static class MatchResponses
{
    /// <summary>Lo stato dell'abbinamento della voce nel vocabolario del contratto.</summary>
    public static string StateOf(EntryMatchSnapshot snapshot) =>
        snapshot.Entry.Sport == "multisport" ? MatchStates.NotMatchable
        : snapshot.Active is { } active ? active.State
        : snapshot.Dissolved is not null ? MatchStates.Dissolved
        : MatchStates.None;

    /// <summary>La risposta con l'aderenza gia' calcolata (<c>null</c> se non c'e' un abbinamento in vigore). <paramref name="planned"/> serve solo al criterio di un abbinamento automatico.</summary>
    public static EntryMatchResponse Entry(EntryMatchSnapshot snapshot, MatchAdherence? adherence, PlannedTotals? planned)
    {
        var state = StateOf(snapshot);
        var entry = snapshot.Entry;
        var dissolvedReason = state == MatchStates.Dissolved ? snapshot.Dissolved!.Reason : null;
        return new EntryMatchResponse(
            entry.Id,
            entry.Version,
            state,
            state == MatchStates.NotMatchable ? MatchReasons.Multisport : null,
            dissolvedReason,
            snapshot.Active?.ActivityId ?? snapshot.Dissolved?.ActivityId,
            Explain(state, snapshot, dissolvedReason, planned),
            adherence);
    }

    private static MatchExplanationInfo Explain(string state, EntryMatchSnapshot snapshot, string? dissolvedReason, PlannedTotals? planned)
    {
        const double tolerance = MatchingRules.Tolerance;
        const int manualWindow = MatchingRules.ManualDayWindow;
        switch (state)
        {
            case MatchStates.Automatic:
                var active = snapshot.Active!;
                var criterion = planned is null ? null : CriterionOf(snapshot.Entry, active, planned);
                return new MatchExplanationInfo(MatchingRules.AutomaticRuleId, active.Score, tolerance, tolerance, 0, criterion);
            case MatchStates.Manual:
                return new MatchExplanationInfo(MatchRules.AthleteChoice, null, tolerance, tolerance, manualWindow, null);
            case MatchStates.Dissolved:
                return new MatchExplanationInfo(dissolvedReason ?? MatchReasons.AthleteDissolved, null, tolerance, tolerance, manualWindow, null);
            case MatchStates.NotMatchable:
                return new MatchExplanationInfo(MatchReasons.Multisport, null, tolerance, tolerance, manualWindow, null);
            default:
                return new MatchExplanationInfo(MatchRules.NoMatch, null, tolerance, tolerance, manualWindow, null);
        }
    }

    /// <summary>Il criterio decisivo (scarto relativo minore) ricalcolato con le stesse regole e gli stessi pianificati del matching; <c>null</c> se oggi la coppia non e' piu' candidata.</summary>
    private static string? CriterionOf(CalendarEntry entry, ActiveMatchView active, PlannedTotals planned)
    {
        var sport = entry.Sport switch { "run" => WorkoutSport.Run, "ride" => WorkoutSport.Ride, "swim" => WorkoutSport.Swim, _ => WorkoutSport.Multisport };
        var activitySport = active.Sport switch { "run" => ActivitySport.Run, "ride" => ActivitySport.Ride, "swim" => ActivitySport.Swim, _ => ActivitySport.Other };
        var workout = new PlannedWorkoutFacts(entry.Id.ToString("D"), entry.Day, sport, planned.DurationSeconds, planned.DistanceMeters);
        var activity = new ActivityFacts(active.FactId.ToString("D"), active.Day, default, activitySport, active.MovingSeconds, active.DistanceMeters);
        return MatchingRules.Evaluate(workout, activity)?.Criterion switch
        {
            MatchCriterion.Duration => "duration",
            MatchCriterion.Distance => "distance",
            _ => null,
        };
    }
}
