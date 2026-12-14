namespace Metrica.TrainingPlan.Core;

/// <summary>
/// Abbinamento automatico uno-a-uno (REQ-023, REQ-024, DEC-013). Funzione pura e deterministica: l'esito non dipende dall'ordine di ingresso.
/// </summary>
/// <remarks>
/// Algoritmo: tutte le coppie candidate (<see cref="MatchingRules.Evaluate"/>) sono ordinate per punteggio decrescente e, a parita', per giorno
/// dell'allenamento, id dell'allenamento, inizio dell'attivita', id dell'attivita' (confronto ordinale); poi si assegna in modo goloso
/// scartando le coppie che toccano un allenamento o un'attivita' gia' assegnati. E' la regola «punteggio piu' stabilita'» di DEC-013: semplice,
/// spiegabile (ogni coppia e' la migliore ancora disponibile) ma non massimizza la somma dei punteggi (nessun assegnamento ottimo).
/// Gli abbinamenti esistenti: gli automatici sono ignorati (si ricalcolano), i manuali occupano allenamento e attivita' (esclusi dai candidati),
/// gli sciolti vietano soltanto la loro coppia.
/// </remarks>
public static class Matcher
{
    public static MatchSolution Solve(
        IReadOnlyCollection<PlannedWorkoutFacts> workouts,
        IReadOnlyCollection<ActivityFacts> activities,
        IReadOnlyCollection<ExistingMatch> existingMatches)
    {
        var manualWorkouts = existingMatches.Where(m => m.State == MatchState.Manual).Select(m => m.WorkoutId).ToHashSet(StringComparer.Ordinal);
        var manualActivities = existingMatches.Where(m => m.State == MatchState.Manual).Select(m => m.ActivityId).ToHashSet(StringComparer.Ordinal);
        var dissolved = existingMatches.Where(m => m.State == MatchState.Dissolved).Select(m => (m.WorkoutId, m.ActivityId)).ToHashSet();

        var notMatchable = new List<NotMatchable>();
        var candidates = new List<(PlannedWorkoutFacts Workout, ActivityFacts Activity, MatchExplanation Explanation)>();

        foreach (var workout in workouts)
        {
            if (manualWorkouts.Contains(workout.Id))
            {
                continue;
            }

            if (workout.Sport == WorkoutSport.Multisport)
            {
                notMatchable.Add(new NotMatchable(workout.Id, MatchReasons.Multisport));
                continue;
            }

            if (!MatchingRules.HasPlannedValues(workout))
            {
                notMatchable.Add(new NotMatchable(workout.Id, MatchReasons.NoPlannedValues));
                continue;
            }

            foreach (var activity in activities)
            {
                if (manualActivities.Contains(activity.Id) || dissolved.Contains((workout.Id, activity.Id)))
                {
                    continue;
                }

                if (MatchingRules.Evaluate(workout, activity) is { } explanation)
                {
                    candidates.Add((workout, activity, explanation));
                }
            }
        }

        candidates.Sort(static (x, y) =>
        {
            var c = y.Explanation.Score.CompareTo(x.Explanation.Score);
            c = c != 0 ? c : x.Workout.Day.CompareTo(y.Workout.Day);
            c = c != 0 ? c : string.CompareOrdinal(x.Workout.Id, y.Workout.Id);
            c = c != 0 ? c : x.Activity.StartedAt.UtcDateTime.CompareTo(y.Activity.StartedAt.UtcDateTime);
            return c != 0 ? c : string.CompareOrdinal(x.Activity.Id, y.Activity.Id);
        });

        var takenWorkouts = new HashSet<string>(StringComparer.Ordinal);
        var takenActivities = new HashSet<string>(StringComparer.Ordinal);
        var matches = new List<AutoMatch>();
        foreach (var (workout, activity, explanation) in candidates)
        {
            if (takenWorkouts.Contains(workout.Id) || takenActivities.Contains(activity.Id))
            {
                continue;
            }

            takenWorkouts.Add(workout.Id);
            takenActivities.Add(activity.Id);
            matches.Add(new AutoMatch(workout.Id, activity.Id, explanation));
        }

        matches.Sort(static (x, y) =>
        {
            var c = string.CompareOrdinal(x.WorkoutId, y.WorkoutId);
            return c != 0 ? c : string.CompareOrdinal(x.ActivityId, y.ActivityId);
        });
        notMatchable.Sort(static (x, y) => string.CompareOrdinal(x.WorkoutId, y.WorkoutId));
        return new MatchSolution(matches, notMatchable);
    }
}
