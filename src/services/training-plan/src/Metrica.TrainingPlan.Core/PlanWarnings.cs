namespace Metrica.TrainingPlan.Core;

/// <summary>Avviso non bloccante sul piano: <paramref name="Code"/> stabile, <paramref name="Message"/> in italiano, <paramref name="Location"/> in stile JSON path.</summary>
public sealed record PlanWarning(string Code, string Message, string Location);

/// <summary>
/// Avvisi sul piano (REQ-018): non bloccano il salvataggio. Sono convenzioni di allenamento, non soglie di sicurezza validate; ogni messaggio lo dichiara.
/// Funzione pura: la data di oggi e' un parametro.
/// </summary>
public static class PlanWarnings
{
    public const string LoadIncrease = "load-increase-over-10-percent";
    public const string NoRecoveryWeek = "no-recovery-week-over-4";
    public const string TaperTooShort = "taper-shorter-than-7-days";
    public const string GoalDatePast = "goal-date-past";

    /// <summary>Dicitura obbligatoria in ogni avviso.</summary>
    public const string ConventionNote = "convenzione, non soglia di sicurezza";

    /// <summary>Aumento massimo settimana su settimana senza avviso (10%); convenzione.</summary>
    public const double MaxWeeklyIncreaseFraction = 0.10;

    /// <summary>Settimane consecutive senza scarico oltre le quali si avvisa (piu' di 4); convenzione.</summary>
    public const int MaxWeeksWithoutRecovery = 4;

    /// <summary>Durata minima del taper senza avviso, in giorni; convenzione.</summary>
    public const int MinTaperDays = 7;

    /// <summary>
    /// Valuta il piano. Aumento di carico: confronto di una settimana con la precedente sul TSS (se entrambe lo hanno) o sulle ore; se la precedente e' di scarico si confronta
    /// con l'ultima settimana non di scarico, perche' il ritorno al carico dopo lo scarico e' voluto. Senza scarico: una sola segnalazione per serie, sulla quinta settimana;
    /// le settimane di scarico, le fasi recupero, taper e gara interrompono la serie. <paramref name="today"/> assente = nessun controllo sulla gara passata.
    /// </summary>
    public static IReadOnlyList<PlanWarning> Evaluate(PlanDocument plan, DateOnly? today = null)
    {
        var warnings = new List<PlanWarning>();
        if (plan is null)
        {
            return warnings;
        }

        if (today is { } now && plan.Goal?.Date is { } goal && goal < now)
        {
            warnings.Add(new PlanWarning(
                GoalDatePast,
                $"La data dell'obiettivo ({goal:yyyy-MM-dd}) e' gia' passata: avviso informativo, {ConventionNote}.",
                "goal.date"));
        }

        if (plan.Mesocycles is null)
        {
            return warnings;
        }

        Microcycle? previous = null;
        var previousIsRecovery = false;
        Microcycle? lastLoadWeek = null;
        var run = 0;
        for (var i = 0; i < plan.Mesocycles.Count; i++)
        {
            var meso = plan.Mesocycles[i];
            if (meso?.Microcycles is null)
            {
                continue;
            }

            if (meso.Phase == PhaseKind.Taper)
            {
                var days = PlanValidator.TaperLengthDays(meso);
                if (days >= 1 && days < MinTaperDays)
                {
                    warnings.Add(new PlanWarning(
                        TaperTooShort,
                        $"Il taper dura {days} giorni, meno di {MinTaperDays}: avviso, {ConventionNote}.",
                        $"mesocycles[{i}]"));
                }
            }

            var phaseUnloads = meso.Phase is PhaseKind.Recovery or PhaseKind.Taper or PhaseKind.Race;
            for (var m = 0; m < meso.Microcycles.Count; m++)
            {
                var micro = meso.Microcycles[m];
                if (micro is null)
                {
                    continue;
                }

                var location = $"mesocycles[{i}].microcycles[{m}]";
                var reference = previousIsRecovery ? lastLoadWeek : previous;
                if (reference is not null && Increase(reference, micro) is { } pct)
                {
                    warnings.Add(new PlanWarning(
                        LoadIncrease,
                        $"Il carico sale del {pct:0.#}% rispetto alla settimana di riferimento, oltre il {MaxWeeklyIncreaseFraction * 100:0}%: avviso, {ConventionNote}.",
                        location));
                }

                var unload = micro.IsRecovery || phaseUnloads;
                if (unload)
                {
                    run = 0;
                }
                else
                {
                    run++;
                    if (run == MaxWeeksWithoutRecovery + 1)
                    {
                        warnings.Add(new PlanWarning(
                            NoRecoveryWeek,
                            $"Piu' di {MaxWeeksWithoutRecovery} settimane consecutive senza una settimana di scarico: avviso, {ConventionNote}.",
                            location));
                    }
                }

                previous = micro;
                previousIsRecovery = micro.IsRecovery || meso.Phase == PhaseKind.Recovery;
                if (!previousIsRecovery)
                {
                    lastLoadWeek = micro;
                }
            }
        }

        return warnings;
    }

    /// <summary>Aumento percentuale di <paramref name="current"/> su <paramref name="reference"/> se supera la soglia, calcolato su TSS o, in sua assenza, sulle ore.</summary>
    private static double? Increase(Microcycle reference, Microcycle current)
    {
        var (before, after) = reference.TargetTss is not null && current.TargetTss is not null
            ? (reference.TargetTss.Value, current.TargetTss.Value)
            : reference.TargetHours is not null && current.TargetHours is not null
                ? (reference.TargetHours.Value, current.TargetHours.Value)
                : (double.NaN, double.NaN);
        if (!double.IsFinite(before) || !double.IsFinite(after) || before <= 0)
        {
            return null;
        }

        return after - before > before * MaxWeeklyIncreaseFraction + 1e-9 ? (after - before) / before * 100 : null;
    }
}
