namespace Metrica.TrainingPlan.Core.Tests;

/// <summary>Piani sintetici per i test della struttura periodizzata.</summary>
internal static class PlanSamples
{
    /// <summary>Domenica, giorno di gara dei piani di esempio.</summary>
    public static readonly DateOnly RaceDay = new(2027, 6, 13);

    public static Microcycle Week(double tss, bool recovery = false, params PlannedDayWorkout[] workouts) =>
        new(tss, null, recovery, workouts);

    public static Mesocycle Meso(PhaseKind phase, int weeks, double tss = 400, int? startWeek = null) =>
        new(phase, null, Enumerable.Range(0, weeks).Select(_ => Week(tss)).ToList(), startWeek);

    /// <summary>Taper di <paramref name="weeks"/> settimane con carico ridotto.</summary>
    public static Mesocycle Taper(int weeks = 2, int? taperDays = null, double? reduction = null, double tss = 200) =>
        new(PhaseKind.Taper, null, Enumerable.Range(0, weeks).Select(_ => Week(tss)).ToList(), null, taperDays, reduction);

    /// <summary>AC-008: gara tra 16 settimane; base 5, sviluppo 6, picco 3, taper di 14 giorni (2 settimane) che termina il giorno della gara.</summary>
    public static PlanDocument SixteenWeekPlan(DateOnly? goalDate = null, DateOnly? startDate = null, WorkoutSport sport = WorkoutSport.Run) =>
        PlanDocument.Create(
            sport,
            [
                new Mesocycle(PhaseKind.Base, null, [Week(300), Week(300), Week(300), Week(200, true), Week(300)]),
                new Mesocycle(PhaseKind.Build, null, [Week(300), Week(300), Week(300), Week(200, true), Week(300), Week(300)]),
                new Mesocycle(PhaseKind.Peak, null, [Week(300), Week(200, true), Week(300)]),
                Taper(),
            ],
            new PlanGoal("Mezza di prova", goalDate ?? RaceDay, "mezza maratona"),
            startDate);

    public static PlanDocument Plan(params Mesocycle[] mesocycles) => PlanDocument.Create(WorkoutSport.Run, mesocycles);

    /// <summary>Piano con <paramref name="weeks"/> settimane totali in mesocicli di base e sviluppo da 6 settimane (l'ultimo piu' corto).</summary>
    public static PlanDocument PlanOfWeeks(int weeks)
    {
        var list = new List<Mesocycle>();
        var remaining = weeks;
        var phase = PhaseKind.Base;
        while (remaining > 0)
        {
            var n = Math.Min(6, remaining);
            if (n == 1)
            {
                // Base e sviluppo ammettono almeno 2 settimane: un ultimo mesociclo da 1 si fa di recupero.
                list.Add(Meso(PhaseKind.Recovery, 1));
            }
            else
            {
                list.Add(Meso(phase, n));
            }

            remaining -= n;
            phase = phase == PhaseKind.Base ? PhaseKind.Build : PhaseKind.Base;
        }

        return Plan([.. list]);
    }

    public static IReadOnlyList<string> Fields(IReadOnlyList<ValidationError> errors) => errors.Select(e => e.Field).ToList();

    public static bool Has(IReadOnlyList<ValidationError> errors, string field, string type) =>
        errors.Any(e => e.Field == field && e.Type == type);
}
