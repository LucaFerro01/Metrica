using System.Text.Json;

namespace Metrica.TrainingPlan;

/// <summary>
/// Lettura e validazione del corpo di <c>PUT /calendar/entries/{id}/match</c>: un solo campo, <c>activityId</c>, testo di ESATTAMENTE 36 caratteri nella forma
/// canonica con i trattini. Campi sconosciuti rifiutati (<c>body=unknown-field</c>); mai il valore ricevuto nei messaggi. U+0000 e surrogate isolate non sono
/// mai un identificativo valido (non superano il controllo del formato) e non raggiungono il database.
/// </summary>
internal static class MatchRequestParser
{
    private static readonly string[] KnownProperties = ["activityId"];

    public static Guid? ParseActivity(JsonElement body, out IReadOnlyList<FieldError> errors)
    {
        var list = new List<FieldError>();
        errors = list;
        if (body.EnumerateObject().Any(p => !TemplateRequestParser.IsKnown(p, KnownProperties)))
        {
            list.Add(ApiProblems.Field("body", ApiErrorCodes.UnknownField));
        }

        Guid? id = null;
        if (!body.TryGetProperty("activityId", out var element) || element.ValueKind == JsonValueKind.Null)
        {
            list.Add(ApiProblems.Field("activityId", ApiErrorCodes.Required));
        }
        else if (!TemplateRequestParser.TryGetText(element, out var text))
        {
            list.Add(ApiProblems.Field("activityId", ApiErrorCodes.InvalidType));
        }
        else if (text.Length != 36 || !Guid.TryParseExact(text, "D", out var parsed))
        {
            list.Add(ApiProblems.Field("activityId", ApiErrorCodes.InvalidFormat));
        }
        else
        {
            id = parsed;
        }

        return list.Count > 0 ? null : id;
    }
}
