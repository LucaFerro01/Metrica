namespace Metrica.TrainingPlan.Core;

/// <summary>Voce di calendario generata dal piano: istantanea con riferimento a piano, fase e posizione (REQ-019). Indici a base 0.</summary>
/// <param name="Date">Data: data di inizio + 7 x <paramref name="WeekIndex"/> + <paramref name="DayIndex"/>.</param>
/// <param name="WeekIndex">Settimana del piano (0 = prima settimana).</param>
/// <param name="MesocycleIndex">Posizione del mesociclo nel piano.</param>
/// <param name="MicrocycleIndex">Posizione del microciclo dentro il suo mesociclo.</param>
/// <param name="DayIndex">Giorno della settimana del microciclo (0..6).</param>
/// <param name="Sport">Sport dell'istantanea del template se noto, altrimenti quello del piano; assente per un piano multisport senza sport dell'allenamento.</param>
public sealed record ExpandedEntry(
    DateOnly Date,
    PhaseKind Phase,
    string PlanId,
    int WeekIndex,
    int MesocycleIndex,
    int MicrocycleIndex,
    int DayIndex,
    string TemplateId,
    WorkoutSport? Sport);

/// <summary>Origine di una voce di calendario esistente.</summary>
public enum EntryOrigin
{
    /// <summary>Generata dall'applicazione di un piano.</summary>
    FromPlan,

    /// <summary>Inserita a mano dall'atleta.</summary>
    Manual,
}

/// <summary>Voce di calendario esistente, nei soli campi che servono alla riapplicazione.</summary>
public sealed record ExistingEntry(string EntryId, DateOnly Date, string TemplateId, EntryOrigin Origin, bool IsMatched, bool IsModifiedByHand);

/// <summary>Motivi per cui una voce esistente e' preservata dalla riapplicazione.</summary>
public static class PreservationReasons
{
    public const string Matched = "matched";
    public const string Modified = "modified";
    public const string Past = "past";
    public const string Manual = "manual";
}

/// <summary>Voce esistente preservata, con il motivo (uno dei <see cref="PreservationReasons"/>).</summary>
public sealed record PreservedEntry(string EntryId, string Reason);

/// <summary>
/// Esito di <see cref="PlanExpansion.Reapply"/>: voci da aggiungere e da rimuovere. <see cref="Replaced"/> sono le voci rimosse; <see cref="Preserved"/> quelle lasciate dov'erano per un motivo
/// di <see cref="PreservedEntries"/>; <see cref="Unchanged"/> le voci future non abbinate e non modificate gia' uguali al piano, che non vengono toccate.
/// </summary>
public sealed record ReapplyResult(
    IReadOnlyList<ExpandedEntry> ToAdd,
    IReadOnlyList<ExistingEntry> ToRemove,
    IReadOnlyList<PreservedEntry> PreservedEntries,
    int Unchanged)
{
    public int Replaced => ToRemove.Count;

    public int Preserved => PreservedEntries.Count;
}

/// <summary>Espansione di un piano sul calendario e riapplicazione (REQ-019, REQ-021). Funzioni pure: «oggi» e' un parametro.</summary>
public static class PlanExpansion
{
    private const int DaysPerWeek = PlanLimits.DaysPerMicrocycle;

    /// <summary>
    /// Genera le voci di calendario del piano a partire da <paramref name="startDate"/>, ordinate per data e poi per posizione nel microciclo. Data = inizio + 7 x settimana + giorno.
    /// Gli allenamenti malformati (giorno fuori da 0..6, template vuoto) e le date oltre il calendario sono saltati. <paramref name="planId"/> e' il riferimento al piano copiato nelle voci.
    /// </summary>
    public static IReadOnlyList<ExpandedEntry> Expand(PlanDocument plan, DateOnly startDate, string planId)
    {
        var entries = new List<ExpandedEntry>();
        if (plan?.Mesocycles is null)
        {
            return entries;
        }

        var week = 0;
        for (var i = 0; i < plan.Mesocycles.Count; i++)
        {
            var meso = plan.Mesocycles[i];
            if (meso?.Microcycles is null)
            {
                continue;
            }

            for (var m = 0; m < meso.Microcycles.Count; m++, week++)
            {
                var micro = meso.Microcycles[m];
                if (micro?.Workouts is null)
                {
                    continue;
                }

                foreach (var workout in micro.Workouts)
                {
                    if (workout is null || workout.DayIndex is < 0 or >= DaysPerWeek || string.IsNullOrWhiteSpace(workout.TemplateId))
                    {
                        continue;
                    }

                    var dayNumber = (long)startDate.DayNumber + (long)week * DaysPerWeek + workout.DayIndex;
                    if (dayNumber > DateOnly.MaxValue.DayNumber)
                    {
                        continue;
                    }

                    var sport = workout.Sport ?? (plan.Sport == WorkoutSport.Multisport ? null : plan.Sport);
                    entries.Add(new ExpandedEntry(
                        DateOnly.FromDayNumber((int)dayNumber), meso.Phase, planId ?? string.Empty, week, i, m, workout.DayIndex, workout.TemplateId, sport));
                }
            }
        }

        return entries.OrderBy(e => e.Date).ToList();
    }

    /// <summary>
    /// Riapplicazione esplicita (REQ-019, AC-012). Una voce esistente e' preservata, con un solo motivo e in quest'ordine di precedenza, se e' manuale (<c>manual</c>), se la sua data
    /// e' prima di <paramref name="today"/> (<c>past</c>; oggi conta ancora come futuro), se e' abbinata (<c>matched</c>) o modificata a mano (<c>modified</c>). Le altre voci del piano
    /// (future, non abbinate, non modificate) sono sostituibili: se uguali (data e template) a una voce del nuovo piano restano e non sono toccate (idempotenza), altrimenti sono
    /// rimosse. Si aggiungono solo voci del nuovo piano con data da oggi in poi e non gia' coperte da una voce del piano esistente (anche preservata): il passato non si tocca mai.
    /// </summary>
    public static ReapplyResult Reapply(PlanDocument plan, DateOnly startDate, IReadOnlyCollection<ExistingEntry> existingEntries, DateOnly today, string planId)
    {
        var existing = existingEntries?.Where(e => e is not null).ToList() ?? [];
        var preserved = new List<PreservedEntry>();
        var preservedKeys = new Dictionary<(DateOnly, string), int>();
        var replaceable = new Dictionary<(DateOnly, string), Queue<ExistingEntry>>();
        var replaceableOrder = new List<ExistingEntry>();

        foreach (var entry in existing)
        {
            var reason = ReasonToPreserve(entry, today);
            var key = (entry.Date, entry.TemplateId);
            if (reason is not null)
            {
                preserved.Add(new PreservedEntry(entry.EntryId, reason));
                if (entry.Origin == EntryOrigin.FromPlan)
                {
                    preservedKeys[key] = preservedKeys.GetValueOrDefault(key) + 1;
                }

                continue;
            }

            replaceableOrder.Add(entry);
            if (!replaceable.TryGetValue(key, out var queue))
            {
                replaceable[key] = queue = new Queue<ExistingEntry>();
            }

            queue.Enqueue(entry);
        }

        var toAdd = new List<ExpandedEntry>();
        var kept = new HashSet<ExistingEntry>(ReferenceEqualityComparer.Instance);
        foreach (var wanted in Expand(plan, startDate, planId))
        {
            if (wanted.Date < today)
            {
                continue;
            }

            var key = (wanted.Date, wanted.TemplateId);
            if (preservedKeys.TryGetValue(key, out var covered) && covered > 0)
            {
                preservedKeys[key] = covered - 1;
            }
            else if (replaceable.TryGetValue(key, out var queue) && queue.Count > 0)
            {
                kept.Add(queue.Dequeue());
            }
            else
            {
                toAdd.Add(wanted);
            }
        }

        var toRemove = replaceableOrder.Where(e => !kept.Contains(e)).ToList();
        return new ReapplyResult(toAdd, toRemove, preserved, kept.Count);
    }

    private static string? ReasonToPreserve(ExistingEntry entry, DateOnly today)
    {
        if (entry.Origin == EntryOrigin.Manual)
        {
            return PreservationReasons.Manual;
        }

        if (entry.Date < today)
        {
            return PreservationReasons.Past;
        }

        if (entry.IsMatched)
        {
            return PreservationReasons.Matched;
        }

        return entry.IsModifiedByHand ? PreservationReasons.Modified : null;
    }
}
