using System.Globalization;

namespace Metrica.TrainingPlan.Core;

/// <summary>
/// Richiesta di una bozza (REQ-020): solo i dati inseriti dall'atleta per la bozza e nient'altro. <paramref name="StartDate"/> e' facoltativa: senza di essa il piano
/// e' ancorato alla data della gara (DEC-019). <paramref name="AvailableDays"/>: almeno un giorno; ordine e duplicati non contano.
/// </summary>
public sealed record DraftRequest(
    string? RaceName,
    string? RaceType,
    DateOnly RaceDate,
    WorkoutSport Sport,
    double WeeklyHours,
    IReadOnlyCollection<DayOfWeek> AvailableDays,
    DateOnly? StartDate = null);

/// <summary>Ipotesi o valore usato dalla bozza: <paramref name="Id"/> stabile (vedi <see cref="DraftAssumptionIds"/>), <paramref name="Text"/> in italiano.</summary>
public sealed record DraftAssumption(string Id, string Text);

/// <summary>
/// Esito della bozza. <see cref="Plan"/> e' un <see cref="PlanDocument"/> ordinario (modificabile dopo la conferma, REQ-020) ed e' <see langword="null"/> solo se la richiesta e' invalida;
/// in quel caso <see cref="Errors"/> descrive i campi della richiesta (<c>weeklyHours</c>, <c>availableDays</c>, ...). Con una richiesta valida <see cref="Errors"/> e <see cref="Warnings"/>
/// sono quelli di <see cref="PlanValidator"/> e <see cref="PlanWarnings"/> sul piano generato e sono attesi vuoti.
/// </summary>
public sealed record DraftResult(
    PlanDocument? Plan,
    IReadOnlyList<DraftAssumption> Assumptions,
    IReadOnlyList<ValidationError> Errors,
    IReadOnlyList<PlanWarning> Warnings);

/// <summary>Identificativi stabili delle ipotesi della bozza.</summary>
public static class DraftAssumptionIds
{
    public const string WeeksRule = "weeks-rule";
    public const string StartDate = "start-date";
    public const string StartDateAdjusted = "start-date-adjusted";
    public const string PhaseStructure = "phase-structure";
    public const string RecoveryWeeks = "recovery-weeks";
    public const string LoadRamp = "load-ramp";
    public const string PeakHours = "peak-hours";
    public const string TaperConvention = "taper-convention";
    public const string RaceWeekLoad = "race-week-load";
    public const string NoThresholds = "no-thresholds";
    public const string TssNotSet = "tss-not-set";
    public const string AvailableDays = "available-days";
    public const string NoWorkouts = "no-workouts";
    public const string Convention = "convention";

    /// <summary>Ipotesi presenti in ogni bozza valida (<see cref="StartDateAdjusted"/> e' condizionale).</summary>
    public static readonly IReadOnlyList<string> Always =
    [
        WeeksRule, StartDate, PhaseStructure, RecoveryWeeks, LoadRamp, PeakHours, TaperConvention, RaceWeekLoad, NoThresholds, TssNotSet, AvailableDays, NoWorkouts, Convention,
    ];
}

/// <summary>
/// Generatore della bozza del piano (REQ-020, DEC-014): regole deterministiche sul catalogo di fasi, solo dai dati della richiesta. Funzione pura: nessun orologio,
/// nessun I/O. Tutti i numeri sono valori di convenzione di questo progetto (non prescrizioni ne' indicazioni mediche) e sono dichiarati come ipotesi.
/// </summary>
public static class DraftGenerator
{
    /// <summary>Durata totale predefinita senza data di inizio, in settimane.</summary>
    public const int DefaultWeeks = 12;

    /// <summary>Durata minima di una bozza, in settimane (una fase di carico da 2, taper di una settimana e gara).</summary>
    public const int MinWeeks = 4;

    /// <summary>Ore settimanali minime accettate (sotto questa soglia gli arrotondamenti a 0,01 ore renderebbero la progressione imprecisa).</summary>
    public const double MinWeeklyHours = 1;

    /// <summary>Carico della prima settimana normale, come frazione delle ore richieste.</summary>
    public const double StartLoadFraction = 0.70;

    /// <summary>Aumento massimo settimana su settimana tra settimane normali (8%: margine sotto il 10% degli avvisi di <see cref="PlanWarnings"/>).</summary>
    public const double MaxWeeklyGrowth = 0.08;

    /// <summary>Una settimana di scarico ogni questo numero di settimane (la 4a, l'8a, ...).</summary>
    public const int RecoveryEveryWeeks = 4;

    /// <summary>Carico della settimana di scarico come frazione dell'ultima settimana normale.</summary>
    public const double RecoveryLoadFraction = 0.70;

    private static readonly string[] DayNames = ["domenica", "lunedi", "martedi", "mercoledi", "giovedi", "venerdi", "sabato"];

    public static DraftResult Generate(DraftRequest request)
    {
        var errors = ValidateRequest(request);
        if (errors.Count > 0)
        {
            return new DraftResult(null, [], errors, []);
        }

        var raceDay = request.RaceDate.DayNumber;
        var days = request.AvailableDays.Distinct().OrderBy(d => ((int)d + 6) % 7).ToList();

        // Regola delle settimane: con data di inizio, settimane intere dall'inizio al giorno di gara (arrotondate per eccesso); senza, 12. Poi tra 4 e 104.
        int derived;
        if (request.StartDate is { } given)
        {
            var span = (long)raceDay - given.DayNumber + 1;
            derived = span <= 0 ? 0 : (int)((span + PlanLimits.DaysPerMicrocycle - 1) / PlanLimits.DaysPerMicrocycle);
        }
        else
        {
            derived = DefaultWeeks;
        }

        var weeks = Math.Clamp(derived, MinWeeks, PlanLimits.MaxWeeks);
        var anchored = DateOnly.FromDayNumber(raceDay - weeks * PlanLimits.DaysPerMicrocycle + 1);
        var adjusted = request.StartDate is not null && derived != weeks;
        DateOnly? planStart = request.StartDate is null ? null : adjusted ? anchored : request.StartDate;

        var plan = Build(request, weeks, planStart);
        var known = new[] { planStart ?? anchored };
        var planErrors = PlanValidator.Validate(plan, known);
        var warnings = PlanWarnings.Evaluate(plan);
        var assumptions = Assumptions(request, days, weeks, anchored, request.StartDate, adjusted, plan);
        return new DraftResult(plan, assumptions, planErrors, warnings);
    }

    private static List<ValidationError> ValidateRequest(DraftRequest request)
    {
        var errors = new List<ValidationError>();
        if (request is null)
        {
            errors.Add(new ValidationError("request", ValidationErrorTypes.Required));
            return errors;
        }

        if (!Enum.IsDefined(request.Sport))
        {
            errors.Add(new ValidationError("sport", ValidationErrorTypes.InvalidType));
        }

        if (!double.IsFinite(request.WeeklyHours))
        {
            errors.Add(new ValidationError("weeklyHours", ValidationErrorTypes.NotFinite));
        }
        else if (request.WeeklyHours < MinWeeklyHours || request.WeeklyHours > PlanLimits.MaxWeeklyHours)
        {
            errors.Add(new ValidationError("weeklyHours", ValidationErrorTypes.OutOfRange));
        }

        if (request.AvailableDays is null || request.AvailableDays.Count == 0)
        {
            errors.Add(new ValidationError("availableDays", ValidationErrorTypes.Required));
        }
        else if (request.AvailableDays.Any(d => !Enum.IsDefined(d)))
        {
            errors.Add(new ValidationError("availableDays", ValidationErrorTypes.InvalidType));
        }

        if (request.RaceName is not null && request.RaceName.Trim().Length > PlanLimits.MaxNameLength)
        {
            errors.Add(new ValidationError("raceName", ValidationErrorTypes.OutOfRange));
        }

        if (request.RaceType is not null && request.RaceType.Trim().Length > PlanLimits.MaxRaceTypeLength)
        {
            errors.Add(new ValidationError("raceType", ValidationErrorTypes.OutOfRange));
        }

        // L'ancoraggio alla gara deve restare nel calendario anche con il massimo di settimane.
        if (request.RaceDate.DayNumber < PlanLimits.MaxWeeks * PlanLimits.DaysPerMicrocycle)
        {
            errors.Add(new ValidationError("raceDate", ValidationErrorTypes.OutOfRange));
        }

        return errors;
    }

    private static PlanDocument Build(DraftRequest request, int weeks, DateOnly? startDate)
    {
        var taperWeeks = weeks >= 5 ? 2 : 1;
        var loadWeeks = weeks - taperWeeks - 1;
        var (basePhase, build, peak) = SplitLoadWeeks(loadWeeks);

        var phaseOfWeek = new List<PhaseKind>();
        phaseOfWeek.AddRange(Enumerable.Repeat(PhaseKind.Base, basePhase));
        phaseOfWeek.AddRange(Enumerable.Repeat(PhaseKind.Build, build));
        phaseOfWeek.AddRange(Enumerable.Repeat(PhaseKind.Peak, peak));

        var recovery = Enumerable.Range(0, loadWeeks).Select(i => (i + 1) % RecoveryEveryWeeks == 0).ToList();
        var normalWeeks = recovery.Count(r => !r);
        var growth = normalWeeks <= 1 ? 1.0 : Math.Min(1 + MaxWeeklyGrowth, Math.Pow(1 / StartLoadFraction, 1.0 / (normalWeeks - 1)));

        var hours = request.WeeklyHours;
        var loads = new double[loadWeeks];
        var normalIndex = 0;
        var lastNormal = 0.0;
        for (var i = 0; i < loadWeeks; i++)
        {
            if (recovery[i])
            {
                loads[i] = Round(lastNormal * RecoveryLoadFraction);
                continue;
            }

            loads[i] = normalWeeks == 1 ? Round(hours) : Round(hours * StartLoadFraction * Math.Pow(growth, normalIndex));
            lastNormal = loads[i];
            normalIndex++;
        }

        var mesocycles = new List<Mesocycle>();
        var cursor = 0;
        foreach (var (phase, count) in new[] { (PhaseKind.Base, basePhase), (PhaseKind.Build, build), (PhaseKind.Peak, peak) })
        {
            foreach (var size in Chunks(count, PhaseDefaults.For(phase).MaxWeeks))
            {
                var micros = new List<Microcycle>();
                for (var i = 0; i < size; i++)
                {
                    micros.Add(new Microcycle(null, loads[cursor + i], recovery[cursor + i], []));
                }

                mesocycles.Add(new Mesocycle(phase, null, micros));
                cursor += size;
            }
        }

        var taperLoad = Round(lastNormal * (1 - TaperDefaults.ReductionPercent / 100));
        var taperMicros = Enumerable.Range(0, taperWeeks).Select(_ => new Microcycle(null, taperLoad, false, [])).ToList();
        mesocycles.Add(new Mesocycle(
            PhaseKind.Taper,
            null,
            taperMicros,
            null,
            taperWeeks * PlanLimits.DaysPerMicrocycle,
            TaperDefaults.ReductionPercent));
        mesocycles.Add(new Mesocycle(PhaseKind.Race, null, [new Microcycle(null, Round(lastNormal * PhaseDefaults.For(PhaseKind.Race).LoadFraction), false, [])]));

        var goal = new PlanGoal(Clean(request.RaceName), request.RaceDate, Clean(request.RaceType));
        return PlanDocument.Create(request.Sport, mesocycles, goal, startDate);
    }

    /// <summary>Ripartisce le settimane di carico tra base, sviluppo e picco: poche settimane tolgono prima la base, poi lo sviluppo.</summary>
    private static (int Base, int Build, int Peak) SplitLoadWeeks(int weeks)
    {
        switch (weeks)
        {
            case <= 2:
                return (0, 0, weeks);
            case 3:
                return (0, 2, 1);
            case 4:
                return (0, 2, 2);
            default:
                var peak = weeks >= 10 ? 2 : 1;
                var rest = weeks - peak;
                var basePart = rest / 2;
                return (basePart, rest - basePart, peak);
        }
    }

    /// <summary>Divide <paramref name="weeks"/> in mesocicli di al massimo <paramref name="max"/> settimane, il piu' uniformi possibile (i primi prendono il resto).</summary>
    private static IEnumerable<int> Chunks(int weeks, int max)
    {
        if (weeks <= 0)
        {
            yield break;
        }

        var count = (weeks + max - 1) / max;
        for (var i = 0; i < count; i++)
        {
            yield return weeks / count + (i < weeks % count ? 1 : 0);
        }
    }

    private static double Round(double value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string Num(double value) => value.ToString("0.##", CultureInfo.InvariantCulture).Replace('.', ',');

    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static List<DraftAssumption> Assumptions(DraftRequest request, List<DayOfWeek> days, int weeks, DateOnly anchored, DateOnly? givenStart, bool adjusted, PlanDocument plan)
    {
        var phaseWeeks = plan.Mesocycles
            .GroupBy(m => m.Phase)
            .Select(g => (g.Key, Weeks: g.Sum(m => m.Microcycles.Count)))
            .ToList();
        string Count(PhaseKind kind) => phaseWeeks.FirstOrDefault(p => p.Key == kind).Weeks.ToString(CultureInfo.InvariantCulture);
        var dayNames = string.Join(", ", days.Select(d => DayNames[(int)d]));
        var taperDays = plan.Mesocycles.Single(m => m.Phase == PhaseKind.Taper).TaperDays!.Value;
        var hours = Num(request.WeeklyHours);

        var list = new List<DraftAssumption>
        {
            new(
                DraftAssumptionIds.WeeksRule,
                givenStart is null
                    ? $"Durata totale: {weeks} settimane. Senza data di inizio la bozza dura {DefaultWeeks} settimane (convenzione, minimo {MinWeeks}, massimo {PlanLimits.MaxWeeks})."
                    : $"Durata totale: {weeks} settimane, dalle settimane intere (arrotondate per eccesso) tra la data di inizio e il giorno di gara, tra {MinWeeks} e {PlanLimits.MaxWeeks}."),
            new(
                DraftAssumptionIds.StartDate,
                givenStart is null
                    ? $"Data di inizio non indicata: il piano e' ancorato alla gara e inizia il {Date(anchored)} (data della gara meno {weeks} settimane piu' un giorno); l'ultimo giorno del piano e' il giorno di gara."
                    : adjusted
                        ? $"Data di inizio usata: {Date(plan.StartDate!.Value)} (vedi l'ipotesi {DraftAssumptionIds.StartDateAdjusted})."
                        : $"Data di inizio indicata dall'atleta: {Date(plan.StartDate!.Value)}."),
            new(
                DraftAssumptionIds.PhaseStructure,
                $"Fasi in settimane: base {Count(PhaseKind.Base)}, sviluppo {Count(PhaseKind.Build)}, picco {Count(PhaseKind.Peak)}, taper {Count(PhaseKind.Taper)}, gara {Count(PhaseKind.Race)}; " +
                "le fasi di carico sono divise a meta' tra base e sviluppo, il picco dura 1 settimana (2 con 10 o piu' settimane di carico). Valori di convenzione del progetto, senza fonte numerica."),
            new(
                DraftAssumptionIds.RecoveryWeeks,
                $"Una settimana di scarico ogni {RecoveryEveryWeeks} settimane (la 4a, l'8a, ...) nelle fasi di carico, al {Num(RecoveryLoadFraction * 100)}% dell'ultima settimana normale. Convenzione, non regola validata."),
            new(
                DraftAssumptionIds.LoadRamp,
                $"Il carico delle settimane normali sale in modo geometrico dal {Num(StartLoadFraction * 100)}% delle ore richieste fino a raggiungerle nell'ultima settimana di carico, " +
                $"con un aumento massimo dell'{Num(MaxWeeklyGrowth * 100)}% a settimana (sotto il {Num(PlanWarnings.MaxWeeklyIncreaseFraction * 100)}% degli avvisi). Convenzione, non regola validata."),
            new(
                DraftAssumptionIds.PeakHours,
                $"Ore settimanali richieste: {hours}. Le settimane di picco sono vicine a questo valore (lo raggiungono se la progressione ha abbastanza settimane); nessuna settimana lo supera."),
            new(
                DraftAssumptionIds.TaperConvention,
                $"Taper di {taperDays} giorni con riduzione del volume del {Num(TaperDefaults.ReductionPercent)}% rispetto all'ultima settimana normale, intensita' e frequenza invariate. " +
                "Fonte: convenzione basata sulle meta-analisi sul tapering richiamate in REQ-016; e' una convenzione, non una regola validata."),
            new(
                DraftAssumptionIds.RaceWeekLoad,
                $"Settimana di gara al {Num(PhaseDefaults.For(PhaseKind.Race).LoadFraction * 100)}% dell'ultima settimana normale (default della fase gara, convenzione)."),
            new(
                DraftAssumptionIds.NoThresholds,
                "Nessuna soglia dell'atleta e' nota o usata: la bozza non legge profilo, storico ne' dati di analytics."),
            new(
                DraftAssumptionIds.TssNotSet,
                "Il TSS settimanale non e' impostato: il carico e' espresso solo in ore (TargetHours)."),
            new(
                DraftAssumptionIds.AvailableDays,
                $"Giorni disponibili: {days.Count} ({dayNames}). Servono solo come numero di slot di allenamento a settimana; il piano non li memorizza."),
            new(
                DraftAssumptionIds.NoWorkouts,
                "Nessun allenamento e' inserito nei microcicli: i template li sceglie l'atleta (REQ-019) e la bozza non usa dati che l'atleta non ha inserito."),
            new(
                DraftAssumptionIds.Convention,
                "La bozza e' una convenzione di allenamento calcolata con regole deterministiche, non una prescrizione ne' un'indicazione medica; e' modificabile dopo la conferma."),
        };

        if (adjusted)
        {
            list.Insert(
                2,
                new DraftAssumption(
                    DraftAssumptionIds.StartDateAdjusted,
                    $"La data di inizio indicata ({Date(givenStart!.Value)}) darebbe una durata fuori dai limiti ({MinWeeks}-{PlanLimits.MaxWeeks} settimane): usata {Date(plan.StartDate!.Value)}, a {weeks} settimane dalla gara."));
        }

        return list;
    }
}
