namespace Metrica.TrainingPlan.Core;

/// <summary>Che cosa e' cambiato in una transizione.</summary>
public enum MatchChangeKind
{
    /// <summary>Nuova coppia (automatica o manuale).</summary>
    Created,

    /// <summary>Coppia automatica confermata dall'atleta (diventa manuale).</summary>
    Confirmed,

    /// <summary>Coppia passata a <see cref="MatchState.Dissolved"/> (mai riproposta).</summary>
    Dissolved,

    /// <summary>Coppia eliminata senza memoria (attivita' rimossa o automatico non piu' proposto).</summary>
    Removed,
}

/// <summary>Una modifica a una coppia con il motivo (codice di <see cref="MatchReasons"/>); <see cref="Explanation"/> solo per gli automatici creati.</summary>
public sealed record MatchChange(string WorkoutId, string ActivityId, MatchChangeKind Kind, string Reason, MatchExplanation? Explanation = null);

/// <summary>Nuovo insieme di abbinamenti (ordinato per id allenamento, id attivita') e modifiche che lo hanno prodotto.</summary>
public sealed record MatchTransition(IReadOnlyList<ExistingMatch> Matches, IReadOnlyList<MatchChange> Changes);

/// <summary>
/// Transizioni pure dello stato degli abbinamenti (REQ-025, REQ-026, DEC-020): nessuna modifica in place, si restituisce il nuovo stato.
/// Un allenamento e un'attivita' hanno al piu' una coppia non sciolta; le coppie sciolte restano come memoria e non sono mai riproposte.
/// </summary>
public static class MatchTransitions
{
    /// <summary>Conferma: un abbinamento automatico diventa manuale. Se la coppia non e' automatica non cambia nulla.</summary>
    public static MatchTransition Confirm(IReadOnlyCollection<ExistingMatch> matches, string workoutId, string activityId)
    {
        var current = matches.ToList();
        var index = current.FindIndex(m => m.State == MatchState.Automatic && m.WorkoutId == workoutId && m.ActivityId == activityId);
        if (index < 0)
        {
            return Result(current, []);
        }

        current[index] = current[index] with { State = MatchState.Manual };
        return Result(current, [new MatchChange(workoutId, activityId, MatchChangeKind.Confirmed, MatchReasons.Confirmed)]);
    }

    /// <summary>
    /// Abbinamento manuale (PUT): la coppia non sciolta dell'allenamento e quella che tiene l'attivita' passano a <see cref="MatchState.Dissolved"/>
    /// (motivi <see cref="MatchReasons.ManualReplaced"/> e <see cref="MatchReasons.ActivityReassigned"/>) e nasce la coppia manuale.
    /// </summary>
    /// <exception cref="InvalidOperationException">La coppia non e' un candidato manuale (<see cref="MatchingRules.IsManualCandidate"/>).</exception>
    public static MatchTransition ManualReplace(IReadOnlyCollection<ExistingMatch> matches, PlannedWorkoutFacts workout, ActivityFacts activity)
    {
        if (!MatchingRules.IsManualCandidate(workout, activity))
        {
            throw new InvalidOperationException("L'attivita' non e' un candidato manuale dell'allenamento (sport o giorni).");
        }

        if (matches.Any(m => m.State == MatchState.Manual && m.WorkoutId == workout.Id && m.ActivityId == activity.Id))
        {
            return Result(matches, []);
        }

        var changes = new List<MatchChange>();
        var current = new List<ExistingMatch>();
        var confirmed = false;
        foreach (var match in matches)
        {
            var samePair = match.WorkoutId == workout.Id && match.ActivityId == activity.Id;
            if (match.State == MatchState.Dissolved)
            {
                if (!samePair)
                {
                    current.Add(match);   // la coppia sciolta e' riattivata se scelta di nuovo a mano
                }

                continue;
            }

            if (samePair)
            {
                confirmed = true;   // l'automatico sulla stessa coppia diventa manuale
                continue;
            }

            if (match.WorkoutId == workout.Id || match.ActivityId == activity.Id)
            {
                var reason = match.WorkoutId == workout.Id ? MatchReasons.ManualReplaced : MatchReasons.ActivityReassigned;
                current.Add(match with { State = MatchState.Dissolved, DissolvedReason = reason });
                changes.Add(new MatchChange(match.WorkoutId, match.ActivityId, MatchChangeKind.Dissolved, reason));
                continue;
            }

            current.Add(match);
        }

        current.Add(new ExistingMatch(workout.Id, activity.Id, MatchState.Manual, null));
        changes.Add(new MatchChange(
            workout.Id, activity.Id, confirmed ? MatchChangeKind.Confirmed : MatchChangeKind.Created, confirmed ? MatchReasons.Confirmed : MatchReasons.ManualCreated));
        return Result(current, changes);
    }

    /// <summary>Scioglimento da parte dell'atleta: la coppia non sciolta passa a <see cref="MatchState.Dissolved"/> (motivo <see cref="MatchReasons.AthleteDissolved"/>).</summary>
    public static MatchTransition Dissolve(IReadOnlyCollection<ExistingMatch> matches, string workoutId, string activityId) =>
        DissolvePairs(matches, m => m.WorkoutId == workoutId && m.ActivityId == activityId, MatchReasons.AthleteDissolved);

    /// <summary>
    /// Attivita' rimossa: le sue coppie non sciolte decadono, anche manuali (<see cref="MatchReasons.ActivityRemoved"/>). Le coppie sciolte restano come
    /// memoria. Il chiamante puo' poi ricalcolare con <see cref="Reevaluate"/> per dare all'allenamento un nuovo candidato automatico.
    /// </summary>
    public static MatchTransition ActivityRemoved(IReadOnlyCollection<ExistingMatch> matches, string activityId)
    {
        var changes = matches
            .Where(m => m.State != MatchState.Dissolved && m.ActivityId == activityId)
            .Select(m => new MatchChange(m.WorkoutId, m.ActivityId, MatchChangeKind.Removed, MatchReasons.ActivityRemoved))
            .ToList();
        return Result(matches.Where(m => m.State == MatchState.Dissolved || m.ActivityId != activityId), changes);
    }

    /// <summary>
    /// Attivita' aggiornata (i fatti nuovi sono gia' in <paramref name="activities"/>): il manuale sopravvive, gli automatici sono rivalutati.
    /// Se l'attivita' non e' piu' tra i fatti equivale a una rimozione.
    /// </summary>
    public static MatchTransition ActivityUpdated(
        string activityId,
        IReadOnlyCollection<PlannedWorkoutFacts> workouts,
        IReadOnlyCollection<ActivityFacts> activities,
        IReadOnlyCollection<ExistingMatch> matches)
    {
        if (activities.All(a => a.Id != activityId))
        {
            var removal = ActivityRemoved(matches, activityId);
            var rest = Reevaluate(workouts, activities, removal.Matches);
            return new MatchTransition(rest.Matches, [.. removal.Changes, .. rest.Changes]);
        }

        return Reevaluate(workouts, activities, matches);
    }

    /// <summary>
    /// Voce modificata o spostata (<paramref name="workouts"/> contiene i fatti nuovi). Il manuale della voce resta se lo sport e' invariato e
    /// l'attivita' sta entro +-3 giorni UTC dal nuovo giorno; altrimenti e' sciolto con <see cref="MatchReasons.SportChanged"/> (controllato per primo)
    /// o <see cref="MatchReasons.EntryMoved"/>. Poi gli automatici sono rivalutati.
    /// </summary>
    public static MatchTransition OnEntryChanged(
        string workoutId,
        IReadOnlyCollection<PlannedWorkoutFacts> workouts,
        IReadOnlyCollection<ActivityFacts> activities,
        IReadOnlyCollection<ExistingMatch> matches)
    {
        var workout = workouts.FirstOrDefault(w => w.Id == workoutId);
        var dissolve = DissolvePairs(matches, m => m.State == MatchState.Manual && m.WorkoutId == workoutId, reason: null, pair =>
        {
            var activity = activities.FirstOrDefault(a => a.Id == pair.ActivityId);
            if (workout is null || activity is null)
            {
                return null;   // fatti sconosciuti: non si scioglie nulla
            }

            if (!MatchingRules.SportsMatch(workout.Sport, activity.Sport))
            {
                return MatchReasons.SportChanged;
            }

            return MatchingRules.IsWithinManualWindow(workout.Day, activity.Day) ? null : MatchReasons.EntryMoved;
        });

        var rest = Reevaluate(workouts, activities, dissolve.Matches);
        return new MatchTransition(rest.Matches, [.. dissolve.Changes, .. rest.Changes]);
    }

    /// <summary>
    /// Ricalcola gli abbinamenti automatici con <see cref="Matcher.Solve"/> lasciando intatti manuali e sciolti. Le coppie automatiche non piu'
    /// proposte sono rimosse (<see cref="MatchReasons.Reevaluated"/>), quelle nuove create (con la spiegazione), le invariate non compaiono nelle modifiche.
    /// </summary>
    public static MatchTransition Reevaluate(
        IReadOnlyCollection<PlannedWorkoutFacts> workouts,
        IReadOnlyCollection<ActivityFacts> activities,
        IReadOnlyCollection<ExistingMatch> matches)
    {
        var solution = Matcher.Solve(workouts, activities, matches);
        var before = matches.Where(m => m.State == MatchState.Automatic).Select(m => (m.WorkoutId, m.ActivityId)).ToHashSet();
        var after = solution.Matches.Select(m => (m.WorkoutId, m.ActivityId)).ToHashSet();

        var changes = new List<MatchChange>();
        foreach (var (workoutId, activityId) in before.Where(p => !after.Contains(p)).OrderBy(p => p.WorkoutId, StringComparer.Ordinal).ThenBy(p => p.ActivityId, StringComparer.Ordinal))
        {
            changes.Add(new MatchChange(workoutId, activityId, MatchChangeKind.Removed, MatchReasons.Reevaluated));
        }

        foreach (var created in solution.Matches.Where(m => !before.Contains((m.WorkoutId, m.ActivityId))))
        {
            changes.Add(new MatchChange(created.WorkoutId, created.ActivityId, MatchChangeKind.Created, MatchReasons.AutomaticCreated, created.Explanation));
        }

        var current = matches.Where(m => m.State != MatchState.Automatic)
            .Concat(solution.Matches.Select(m => new ExistingMatch(m.WorkoutId, m.ActivityId, MatchState.Automatic, null)));
        return Result(current, changes);
    }

    private static MatchTransition DissolvePairs(IReadOnlyCollection<ExistingMatch> matches, Func<ExistingMatch, bool> select, string? reason, Func<ExistingMatch, string?>? reasonOf = null)
    {
        var changes = new List<MatchChange>();
        var current = new List<ExistingMatch>();
        foreach (var match in matches)
        {
            var why = match.State != MatchState.Dissolved && select(match) ? (reasonOf is null ? reason : reasonOf(match)) : null;
            if (why is null)
            {
                current.Add(match);
                continue;
            }

            current.Add(match with { State = MatchState.Dissolved, DissolvedReason = why });
            changes.Add(new MatchChange(match.WorkoutId, match.ActivityId, MatchChangeKind.Dissolved, why));
        }

        return Result(current, changes);
    }

    private static MatchTransition Result(IEnumerable<ExistingMatch> matches, IReadOnlyList<MatchChange> changes) =>
        new([.. matches.OrderBy(m => m.WorkoutId, StringComparer.Ordinal).ThenBy(m => m.ActivityId, StringComparer.Ordinal).ThenBy(m => m.State)], changes);
}
