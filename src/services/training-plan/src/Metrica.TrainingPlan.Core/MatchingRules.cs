namespace Metrica.TrainingPlan.Core;

/// <summary>
/// Regole e punteggio del matching in un solo punto (DEC-013, DEC-020). Tolleranza di partenza +-30% su durata in movimento o distanza;
/// scarto relativo = |svolto - pianificato| / pianificato; punteggio = 1 meno lo scarto minore tra i criteri disponibili da entrambe le parti.
/// </summary>
public static class MatchingRules
{
    /// <summary>Tolleranza relativa massima (inclusa) dello scarto minore.</summary>
    public const double Tolerance = 0.30;

    /// <summary>Finestra in giorni UTC dei candidati manuali (DEC-020).</summary>
    public const int ManualDayWindow = 3;

    /// <summary>Identificatore della regola dell'abbinamento automatico, riportato nella spiegazione.</summary>
    public const string AutomaticRuleId = "auto-same-day-tolerance";

    /// <summary>Un valore pianificato e' utilizzabile se finito e positivo (e' il denominatore dello scarto).</summary>
    public static bool IsUsablePlanned(double? value) => value is { } v && double.IsFinite(v) && v > 0;

    private static bool IsUsableActual(double? value) => value is { } v && double.IsFinite(v) && v >= 0;

    /// <summary>Vero se almeno una tra durata e distanza pianificate e' calcolabile (altrimenti niente abbinamento automatico).</summary>
    public static bool HasPlannedValues(PlannedWorkoutFacts workout) =>
        IsUsablePlanned(workout.PlannedDurationSeconds) || IsUsablePlanned(workout.PlannedDistanceMeters);

    /// <summary>Stesso sport singolo; <see cref="ActivitySport.Other"/> e <see cref="WorkoutSport.Multisport"/> non coincidono con nulla.</summary>
    public static bool SportsMatch(WorkoutSport workout, ActivitySport activity) =>
        (workout, activity) is (WorkoutSport.Run, ActivitySport.Run) or (WorkoutSport.Ride, ActivitySport.Ride) or (WorkoutSport.Swim, ActivitySport.Swim);

    /// <summary>Scarto relativo |svolto - pianificato| / pianificato.</summary>
    public static double RelativeGap(double planned, double actual) => Math.Abs(actual - planned) / planned;

    /// <summary>
    /// Valuta la coppia per l'abbinamento automatico: stesso sport singolo, stesso giorno UTC e scarto minore entro la tolleranza.
    /// Restituisce la spiegazione (con il punteggio) oppure <c>null</c> se la coppia non e' candidata. A parita' di scarto decide la durata.
    /// </summary>
    public static MatchExplanation? Evaluate(PlannedWorkoutFacts workout, ActivityFacts activity)
    {
        if (!SportsMatch(workout.Sport, activity.Sport) || workout.Day != activity.Day)
        {
            return null;
        }

        MatchExplanation? best = null;
        Consider(workout.PlannedDurationSeconds, activity.MovingSeconds, MatchCriterion.Duration);
        Consider(workout.PlannedDistanceMeters, activity.DistanceMeters, MatchCriterion.Distance);
        return best is { RelativeGap: <= Tolerance } ? best : null;

        void Consider(double? planned, double? actual, MatchCriterion criterion)
        {
            if (!IsUsablePlanned(planned) || !IsUsableActual(actual))
            {
                return;
            }

            var gap = RelativeGap(planned!.Value, actual!.Value);
            if (best is null || gap < best.RelativeGap)
            {
                best = new MatchExplanation(AutomaticRuleId, 1 - gap, Tolerance, criterion, planned.Value, actual.Value, gap);
            }
        }
    }

    /// <summary>Candidato manuale: stesso sport singolo (mai multisport) e attivita' entro +-<see cref="ManualDayWindow"/> giorni UTC dal giorno dell'allenamento.</summary>
    public static bool IsManualCandidate(PlannedWorkoutFacts workout, ActivityFacts activity) =>
        SportsMatch(workout.Sport, activity.Sport) && IsWithinManualWindow(workout.Day, activity.Day);

    /// <summary>Vero se i due giorni distano al piu' <see cref="ManualDayWindow"/> giorni.</summary>
    public static bool IsWithinManualWindow(DateOnly workoutDay, DateOnly activityDay) =>
        Math.Abs(activityDay.DayNumber - workoutDay.DayNumber) <= ManualDayWindow;
}
