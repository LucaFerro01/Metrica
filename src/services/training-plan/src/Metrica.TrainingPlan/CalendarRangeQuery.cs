using Microsoft.AspNetCore.Http;

namespace Metrica.TrainingPlan;

/// <summary>
/// Intervallo <c>from</c>/<c>to</c> delle API del calendario (<c>GET /calendar</c> e <c>GET /calendar/export.ics</c>): UNA sola lettura e UNA sola serie di codici d'errore,
/// cosi' le due API non possono divergere. Date <c>yyyy-MM-dd</c> obbligatorie e indicate una sola volta (400 <c>invalid-query</c>), <c>from</c> non dopo <c>to</c>
/// (400 <c>invalid-range</c>, controllato PRIMA della lunghezza), al massimo <see cref="CalendarService.MaxRangeDays"/> giorni con gli estremi (400 <c>range-too-large</c>).
/// </summary>
internal static class CalendarRangeQuery
{
    /// <summary>L'intervallo valido o il problema da restituire (mai il valore ricevuto nel messaggio).</summary>
    public static bool TryRead(HttpRequest request, out DateOnly from, out DateOnly to, out IResult? problem)
    {
        to = default;
        if (!CalendarRequestParser.TryQueryDate(request, "from", out from))
        {
            problem = ApiProblems.InvalidDateQuery("from");
            return false;
        }

        if (!CalendarRequestParser.TryQueryDate(request, "to", out to))
        {
            problem = ApiProblems.InvalidDateQuery("to");
            return false;
        }

        if (from > to)
        {
            problem = ApiProblems.InvalidRange();
            return false;
        }

        if (to.DayNumber - from.DayNumber + 1 > CalendarService.MaxRangeDays)
        {
            problem = ApiProblems.RangeTooLarge();
            return false;
        }

        problem = null;
        return true;
    }
}
