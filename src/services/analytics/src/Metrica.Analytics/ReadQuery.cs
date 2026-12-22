using Microsoft.AspNetCore.Http;
using Metrica.Analytics.Formulas;

namespace Metrica.Analytics;

/// <summary>
/// Lettura e convalida dei parametri di query delle API di lettura. Una data e' <c>yyyy-MM-dd</c>, indicata una sola volta (assente, vuota,
/// ripetuta o in un altro formato = non valida); il periodo e lo sport sono parole fisse in minuscolo. Mai il valore ricevuto in un messaggio.
/// </summary>
internal static class ReadQuery
{
    /// <summary>Valori ammessi del parametro <c>period</c>, nell'ordine in cui si documentano.</summary>
    public static readonly string[] Periods = ["week", "month"];

    /// <summary>Valori ammessi del parametro <c>sport</c>, nell'ordine di <see cref="FormulaSport"/>.</summary>
    public static readonly string[] Sports = ["run", "ride", "swim", "other"];

    /// <summary>Data obbligatoria: presente una sola volta e valida.</summary>
    public static bool TryRequiredDate(HttpRequest request, string name, out DateOnly value)
    {
        value = default;
        return request.Query.TryGetValue(name, out var values) && values.Count == 1 && ProfileLimits.TryParseDate(values[0] ?? string.Empty, out value);
    }

    /// <summary>Data facoltativa: assente = <paramref name="value"/> <c>null</c> e <c>true</c>; presente deve essere valida e indicata una sola volta.</summary>
    public static bool TryOptionalDate(HttpRequest request, string name, out DateOnly? value)
    {
        value = null;
        if (!request.Query.TryGetValue(name, out var values))
        {
            return true;
        }

        if (values.Count != 1 || !ProfileLimits.TryParseDate(values[0] ?? string.Empty, out var parsed))
        {
            return false;
        }

        value = parsed;
        return true;
    }

    /// <summary>Massimo di identificativi di <c>GET /activities/load</c> (doppioni compresi).</summary>
    public const int MaxLoadIds = 100;

    private const int GuidTextLength = 36;

    /// <summary>
    /// Elenco obbligatorio di GUID: il parametro compare una sola volta, con da 1 a <paramref name="max"/> elementi separati da virgola. Ogni
    /// elemento e' un GUID nel formato canonico con trattini (maiuscole o minuscole), senza spazi ne' parentesi; un elemento vuoto o malformato
    /// invalida l'intero elenco. I doppioni sono ammessi e restituiti una volta, nell'ordine della prima comparsa. Il numero degli elementi si
    /// verifica prima di leggerli.
    /// </summary>
    public static bool TryRequiredGuidList(HttpRequest request, string name, int max, out List<Guid> values)
    {
        values = [];
        if (!request.Query.TryGetValue(name, out var parameter) || parameter.Count != 1 || string.IsNullOrEmpty(parameter[0]))
        {
            return false;
        }

        var items = parameter[0]!.Split(',');
        if (items.Length > max)
        {
            return false;
        }

        var seen = new HashSet<Guid>();
        foreach (var item in items)
        {
            // La lunghezza e' verificata a parte: TryParseExact ignora gli spazi attorno al GUID.
            if (item.Length != GuidTextLength || !Guid.TryParseExact(item, "D", out var id))
            {
                return false;
            }

            if (seen.Add(id))
            {
                values.Add(id);
            }
        }

        return true;
    }

    /// <summary>Periodo obbligatorio: <c>week</c> o <c>month</c>, una sola volta.</summary>
    public static bool TryPeriod(HttpRequest request, out SummaryPeriod period)
    {
        period = default;
        if (!request.Query.TryGetValue("period", out var values) || values.Count != 1)
        {
            return false;
        }

        switch (values[0])
        {
            case "week":
                period = SummaryPeriod.Week;
                return true;
            case "month":
                period = SummaryPeriod.Month;
                return true;
            default:
                return false;
        }
    }

    /// <summary>Sport facoltativo: assente = <c>null</c> e <c>true</c>; presente deve essere uno di <see cref="Sports"/>, una sola volta.</summary>
    public static bool TryOptionalSport(HttpRequest request, out FormulaSport? sport)
    {
        sport = null;
        if (!request.Query.TryGetValue("sport", out var values))
        {
            return true;
        }

        var index = values.Count == 1 ? Array.IndexOf(Sports, values[0]) : -1;
        if (index < 0)
        {
            return false;
        }

        sport = (FormulaSport)index;
        return true;
    }

    /// <summary>
    /// Motivo del rifiuto di un intervallo, o <c>null</c> se e' accettabile: invertito (<c>from</c> dopo <c>to</c>) o con <c>to</c> nel futuro
    /// (oltre <paramref name="today"/>, UTC) = <c>invalid-range</c>; piu' ampio di <see cref="Fitness.MaxRangeDays"/> giorni (estremi inclusi) =
    /// <c>range-too-large</c>. In quest'ordine: un intervallo invertito e troppo ampio e' invertito.
    /// </summary>
    public static string? ValidateRange(DateOnly from, DateOnly to, DateOnly today)
    {
        if (from > to || to > today)
        {
            return OmissionReasons.InvalidRange;
        }

        return to.DayNumber - from.DayNumber + 1 > Fitness.MaxRangeDays ? OmissionReasons.RangeTooLarge : null;
    }

    /// <summary>Giorno UTC di un istante.</summary>
    public static DateOnly DayOf(DateTimeOffset instant) => DateOnly.FromDateTime(instant.UtcDateTime);

    /// <summary>Mezzanotte UTC del giorno.</summary>
    public static DateTimeOffset StartOf(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    /// <summary>Sottrae giorni senza uscire dal calendario (le date molto antiche non devono far fallire una lettura).</summary>
    public static DateOnly Before(DateOnly day, int days) => day.DayNumber - days < DateOnly.MinValue.DayNumber ? DateOnly.MinValue : day.AddDays(-days);
}

/// <summary>Sport come testo salvato (<c>run|ride|swim|other</c>) e come lo vedono le formule.</summary>
internal static class SportText
{
    public static FormulaSport Parse(string sport) => sport switch
    {
        "run" => FormulaSport.Run,
        "ride" => FormulaSport.Ride,
        "swim" => FormulaSport.Swim,
        _ => FormulaSport.Other,
    };

    public static string Of(FormulaSport sport) => sport switch
    {
        FormulaSport.Run => "run",
        FormulaSport.Ride => "ride",
        FormulaSport.Swim => "swim",
        _ => "other",
    };
}
