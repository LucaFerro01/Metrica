using System.Globalization;
using System.Text.Json;
using Metrica.TrainingPlan.Core;
using Microsoft.AspNetCore.Http;

namespace Metrica.TrainingPlan;

/// <summary>Nuovo allenamento indicato per intero nel corpo di <c>POST /calendar/entries</c>.</summary>
internal sealed record ParsedNewEntry(string Title, string Sport, WorkoutDocument Document, string DocumentJson);

/// <summary>Creazione gia' validata: il giorno e o il template da copiare (con il titolo facoltativo) o il nuovo allenamento.</summary>
internal sealed record ParsedEntryCreate(DateOnly Day, Guid? TemplateId, string? Title, ParsedNewEntry? New);

/// <summary>Sostituzione gia' validata (<c>PUT</c>): titolo, sport e documento.</summary>
internal sealed record ParsedEntryReplace(string Title, string Sport, WorkoutDocument Document, string DocumentJson);

/// <summary>
/// Lettura e validazione dei corpi e dei parametri del calendario. Stessi codici di errore per campo dei template (<c>required</c>,
/// <c>invalid-type</c>, <c>out-of-range</c>, <c>unknown-value</c>, <c>unknown-field</c>, <c>sport-mismatch</c>), piu' <c>invalid-format</c> per una
/// data che non e' <c>yyyy-MM-dd</c> (come analytics) ed <c>exclusive-fields</c>. Titolo e documento passano dalle regole dei template (testo senza NUL ne'
/// surrogate isolate, <c>WorkoutValidator</c>). Mai il valore ricevuto nei messaggi.
/// </summary>
internal static class CalendarRequestParser
{
    private static readonly string[] CreateProperties = ["day", "templateId", "title", "sport", "document"];
    private static readonly string[] ReplaceProperties = ["title", "sport", "document"];
    private static readonly string[] DayProperties = ["day"];

    /// <summary>Data obbligatoria nella query: presente una sola volta, <c>yyyy-MM-dd</c> con cifre fisse e giorno esistente (come analytics).</summary>
    public static bool TryQueryDate(HttpRequest request, string name, out DateOnly value)
    {
        value = default;
        return request.Query.TryGetValue(name, out var values) && values.Count == 1 && TryParseDate(values[0] ?? string.Empty, out value);
    }

    public static bool TryParseDate(string text, out DateOnly date) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    public static ParsedEntryCreate? ParseCreate(JsonElement body, out IReadOnlyList<FieldError> errors)
    {
        var list = new List<FieldError>();
        errors = list;
        AddUnknownField(body, CreateProperties, list);
        var day = ParseDay(body, list);

        var hasTemplate = Present(body, "templateId");
        Guid? templateId = null;
        string? title = null;
        ParsedNewEntry? created = null;
        if (hasTemplate)
        {
            templateId = ParseTemplateId(body, list);
            if (Present(body, "sport") || Present(body, "document"))
            {
                list.Add(ApiProblems.Field("templateId", ApiErrorCodes.ExclusiveFields));
            }

            if (Present(body, "title"))
            {
                title = TemplateRequestParser.ParseName(body, list, "title");
            }
        }
        else
        {
            title = TemplateRequestParser.ParseName(body, list, "title");
            var sport = TemplateRequestParser.ParseSport(body, list);
            var (document, documentJson) = TemplateRequestParser.ParseDocument(body, list);
            AddSportMismatch(sport, document, list);
            if (title is not null && sport is not null && document is not null && documentJson is not null)
            {
                created = new ParsedNewEntry(title, sport, document, documentJson);
            }
        }

        Truncate(list);
        if (list.Count > 0 || day is null || (hasTemplate ? templateId is null : created is null))
        {
            return null;
        }

        return new ParsedEntryCreate(day.Value, templateId, title, created);
    }

    public static ParsedEntryReplace? ParseReplace(JsonElement body, out IReadOnlyList<FieldError> errors)
    {
        var list = new List<FieldError>();
        errors = list;
        AddUnknownField(body, ReplaceProperties, list);
        var title = TemplateRequestParser.ParseName(body, list, "title");
        var sport = TemplateRequestParser.ParseSport(body, list);
        var (document, documentJson) = TemplateRequestParser.ParseDocument(body, list);
        AddSportMismatch(sport, document, list);
        Truncate(list);
        if (list.Count > 0 || title is null || sport is null || document is null || documentJson is null)
        {
            return null;
        }

        return new ParsedEntryReplace(title, sport, document, documentJson);
    }

    /// <summary>Corpo di <c>move</c> e <c>copy</c>: solo <c>day</c>.</summary>
    public static DateOnly? ParseDayBody(JsonElement body, out IReadOnlyList<FieldError> errors)
    {
        var list = new List<FieldError>();
        errors = list;
        AddUnknownField(body, DayProperties, list);
        var day = ParseDay(body, list);
        return list.Count > 0 ? null : day;
    }

    private static bool Present(JsonElement body, string name) => body.TryGetProperty(name, out var element) && element.ValueKind != JsonValueKind.Null;

    private static void AddUnknownField(JsonElement body, string[] known, List<FieldError> errors)
    {
        if (body.EnumerateObject().Any(p => !TemplateRequestParser.IsKnown(p, known)))
        {
            errors.Add(ApiProblems.Field("body", ApiErrorCodes.UnknownField));
        }
    }

    private static void AddSportMismatch(string? sport, WorkoutDocument? document, List<FieldError> errors)
    {
        if (document is not null && sport is not null && !string.Equals(TemplateRequestParser.Name(document.Sport), sport, StringComparison.Ordinal))
        {
            errors.Add(ApiProblems.Field("sport", ApiErrorCodes.SportMismatch));
        }
    }

    private static void Truncate(List<FieldError> errors)
    {
        if (errors.Count > TemplateRequestParser.MaxReportedErrors)
        {
            errors.RemoveRange(TemplateRequestParser.MaxReportedErrors, errors.Count - TemplateRequestParser.MaxReportedErrors);
        }
    }

    /// <summary>Giorno obbligatorio: <c>yyyy-MM-dd</c> valido, tra <see cref="CalendarService.MinDay"/> e <see cref="CalendarService.MaxDay"/>.</summary>
    private static DateOnly? ParseDay(JsonElement body, List<FieldError> errors)
    {
        if (!body.TryGetProperty("day", out var element) || element.ValueKind == JsonValueKind.Null)
        {
            errors.Add(ApiProblems.Field("day", ApiErrorCodes.Required));
            return null;
        }

        if (!TemplateRequestParser.TryGetText(element, out var text))
        {
            errors.Add(ApiProblems.Field("day", ApiErrorCodes.InvalidType));
            return null;
        }

        if (!TryParseDate(text, out var day))
        {
            errors.Add(ApiProblems.Field("day", ApiErrorCodes.InvalidFormat));
            return null;
        }

        if (day < CalendarService.MinDay || day > CalendarService.MaxDay)
        {
            errors.Add(ApiProblems.Field("day", ApiErrorCodes.OutOfRange));
            return null;
        }

        return day;
    }

    private static Guid? ParseTemplateId(JsonElement body, List<FieldError> errors)
    {
        if (!TemplateRequestParser.TryGetText(body.GetProperty("templateId"), out var text) || !Guid.TryParseExact(text, "D", out var id))
        {
            errors.Add(ApiProblems.Field("templateId", ApiErrorCodes.InvalidType));
            return null;
        }

        return id;
    }
}
