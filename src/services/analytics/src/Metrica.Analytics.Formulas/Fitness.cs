namespace Metrica.Analytics.Formulas;

/// <summary>Carico di un'attivita' per la curva di forma: giorno UTC e TSS (gia' calcolato per attivita', mai ricalcolato qui).</summary>
public sealed record ActivityLoad(DateOnly Day, double Tss);

/// <summary>Un giorno della curva: carico del giorno (somma dei TSS), CTL, ATL e TSB.</summary>
public sealed record FitnessDay(DateOnly Day, double Load, double Ctl, double Atl, double Tsb);

/// <summary>
/// Carico giornaliero e medie mobili esponenziali CTL (forma), ATL (fatica) e TSB (freschezza) (REQ-015, DEC-017).
/// </summary>
/// <remarks>
/// Formula. Il carico del giorno e' la somma dei TSS delle attivita' del giorno UTC. Per ogni giorno t:
/// <c>ctl_t = ctl_{t-1} + (load_t - ctl_{t-1}) / N_ctl</c>, <c>atl_t = atl_{t-1} + (load_t - atl_{t-1}) / N_atl</c>.
/// Si usa il fattore <c>1/N</c> (non <c>1 - exp(-1/N)</c>): e' la definizione di TrainingPeaks/WKO da cui nascono CTL e ATL,
/// quindi i valori sono confrontabili con quelli che l'atleta conosce; il fattore esponenziale esatto differisce di poco
/// (con N = 42: 0,02381 contro 0,02353) e renderebbe i numeri non riproducibili a mano.
/// Un carico costante L produce <c>ctl_t = L * (1 - (1 - 1/N)^(t+1))</c> (t = 0 il primo giorno).
/// TSB. Convenzione dichiarata dal piano: il TSB del giorno t e' <c>ctl_{t-1} - atl_{t-1}</c>, cioe' la freschezza con cui
/// l'atleta AFFRONTA il giorno t (non quella di fine giornata). Il primo giorno con attivita' ha CTL e ATL del giorno prima
/// pari a 0, quindi TSB = 0; i giorni precedenti al primo hanno CTL = ATL = TSB = 0.
/// Avvio (DEC-017). Le medie partono dal primo giorno con almeno un'attivita' dell'utente (valore 0 il giorno prima), i giorni
/// senza attivita' hanno carico 0, e si restituiscono solo i giorni di <c>[from, to]</c>: la stessa data ha lo stesso valore
/// per qualsiasi <c>from</c>. Le attivita' dopo <c>to</c> sono ignorate.
/// Limiti. Costanti intere da 1 a <see cref="MaxConstantDays"/> (predefinite 42 e 7). Ampiezza di <c>[from, to]</c> al massimo
/// <see cref="MaxRangeDays"/> giorni (5 anni, anni bisestili compresi): il costo e' lineare nei giorni dal primo giorno
/// con attivita' (DEC-010); oltre il limite il risultato e' omesso con <see cref="OmissionReasons.RangeTooLarge"/>.
/// Intervallo invertito: <see cref="OmissionReasons.InvalidRange"/>; costanti fuori limite: <see cref="OmissionReasons.InvalidConstant"/>;
/// TSS negativo o non finito: <see cref="OmissionReasons.InvalidInput"/>. Nessuna eccezione per input dell'utente.
/// </remarks>
public static class Fitness
{
    public const int DefaultCtlDays = 42;

    public const int DefaultAtlDays = 7;

    /// <summary>Massimo delle costanti CTL e ATL in giorni (un anno: oltre, la memoria supera lo storico utile).</summary>
    public const int MaxConstantDays = 365;

    /// <summary>Ampiezza massima di un intervallo in giorni, estremi inclusi (5 anni = 1830 giorni).</summary>
    public const int MaxRangeDays = 1830;

    public const string Method = "ctl-atl-ema-1-over-n";

    public static MetricResult<IReadOnlyList<FitnessDay>> Compute(
        IEnumerable<ActivityLoad>? activities, DateOnly from, DateOnly to, int ctlDays = DefaultCtlDays, int atlDays = DefaultAtlDays)
    {
        if (ctlDays < 1 || ctlDays > MaxConstantDays || atlDays < 1 || atlDays > MaxConstantDays)
        {
            return Result.Omitted<IReadOnlyList<FitnessDay>>(Method, OmissionReasons.InvalidConstant);
        }

        var rangeReason = RangeRules.Validate(from, to);
        if (rangeReason is not null)
        {
            return Result.Omitted<IReadOnlyList<FitnessDay>>(Method, rangeReason);
        }

        if (activities is null)
        {
            return Result.Omitted<IReadOnlyList<FitnessDay>>(Method, OmissionReasons.InvalidInput);
        }

        var loads = new Dictionary<int, double>();
        foreach (var a in activities)
        {
            if (double.IsNaN(a.Tss) || double.IsInfinity(a.Tss) || a.Tss < 0)
            {
                return Result.Omitted<IReadOnlyList<FitnessDay>>(Method, OmissionReasons.InvalidInput);
            }

            if (a.Day > to)
            {
                continue;
            }

            loads[a.Day.DayNumber] = loads.GetValueOrDefault(a.Day.DayNumber) + a.Tss;
        }

        var days = new List<FitnessDay>(to.DayNumber - from.DayNumber + 1);
        var first = loads.Count == 0 ? to.DayNumber + 1 : loads.Keys.Min();

        // I giorni di [from, to] precedenti al primo giorno con attivita' valgono 0.
        for (var d = from.DayNumber; d < Math.Min(first, to.DayNumber + 1); d++)
        {
            days.Add(new FitnessDay(DateOnly.FromDayNumber(d), 0, 0, 0, 0));
        }

        double ctl = 0, atl = 0;
        for (var d = first; d <= to.DayNumber; d++)
        {
            var load = loads.GetValueOrDefault(d);
            var tsb = ctl - atl;
            ctl += (load - ctl) / ctlDays;
            atl += (load - atl) / atlDays;
            if (d >= from.DayNumber)
            {
                days.Add(new FitnessDay(DateOnly.FromDayNumber(d), load, ctl, atl, tsb));
            }
        }

        return Result.Ok<IReadOnlyList<FitnessDay>>(days, Method);
    }
}

internal static class RangeRules
{
    /// <summary>Motivo del rifiuto di un intervallo di date, o <c>null</c> se valido (non invertito, al piu' <see cref="Fitness.MaxRangeDays"/> giorni).</summary>
    public static string? Validate(DateOnly from, DateOnly to)
    {
        if (from > to)
        {
            return OmissionReasons.InvalidRange;
        }

        return to.DayNumber - from.DayNumber + 1 > Fitness.MaxRangeDays ? OmissionReasons.RangeTooLarge : null;
    }
}
