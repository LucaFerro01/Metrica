using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Metrica.TrainingPlan;

/// <summary>
/// ETag e <c>If-Match</c> delle API (REQ-043, DEC-012), uguali per template e calendario: la versione intera e' l'ETag forte (<c>"3"</c>); la
/// precondizione e' un solo ETag forte, assente = 428 <c>precondition-required</c>, malformato (compreso <c>*</c> e gli ETag deboli) = 400
/// <c>invalid-if-match</c>.
/// </summary>
internal static partial class ApiETag
{
    /// <summary>ETag forte: un intero positivo senza zeri iniziali tra virgolette.</summary>
    [GeneratedRegex("^\"([1-9][0-9]{0,9})\"$")]
    private static partial Regex StrongETag();

    public static string Of(int version) => "\"" + version.ToString(CultureInfo.InvariantCulture) + "\"";

    public static void Set(HttpContext context, int version) => context.Response.Headers.ETag = Of(version);

    /// <summary>Esito della lettura di <c>If-Match</c>: versione attesa, oppure la risposta di errore da restituire.</summary>
    public static bool TryReadIfMatch(HttpRequest request, out int version, out IResult? error)
    {
        version = 0;
        error = null;
        if (!request.Headers.TryGetValue(HeaderNames.IfMatch, out var values) || values.Count == 0)
        {
            error = ApiProblems.PreconditionRequired();
            return false;
        }

        var match = values.Count == 1 ? StrongETag().Match(values[0] ?? string.Empty) : null;
        if (match is not { Success: true } || !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out version))
        {
            error = ApiProblems.InvalidIfMatch();
            return false;
        }

        return true;
    }
}
