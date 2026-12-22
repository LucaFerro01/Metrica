using System.Globalization;
using System.Text.Json;
using Metrica.TrainingPlan.Core;

namespace Metrica.TrainingPlan;

/// <summary>
/// Scrittura di un piano gia' validata: il documento NORMALIZZATO (testi senza spazi ai bordi) e riscritto dal Core, piu' i valori delle colonne
/// derivate (<c>goal_name</c>, <c>goal_date</c>, <c>start_date</c>) che escono dal documento e mai dal chiamante.
/// </summary>
internal sealed record ParsedPlan(string Name, string Sport, PlanDocument Document, string DocumentJson)
{
    public string? GoalName => Document.Goal?.Name;

    public DateOnly? GoalDate => Document.Goal?.Date;

    public DateOnly? StartDate => Document.StartDate;
}

/// <summary>
/// Lettura e validazione del corpo di <c>POST</c>/<c>PUT /plans</c>, di <c>POST /plans/{id}/apply</c> e di <c>POST /plans/draft</c>. Stessi codici di
/// errore per campo dei template (<c>required</c>, <c>invalid-type</c>, <c>out-of-range</c>, <c>unknown-value</c>, <c>unknown-field</c>,
/// <c>sport-mismatch</c>, <c>invalid-format</c>) e, per il documento, quelli del <see cref="PlanValidator"/> con il prefisso <c>document.</c> sul percorso
/// (<c>document.mesocycles[1].startWeek</c>). Ogni testo ricevuto passa da <see cref="TextRules.HasInvalidCharacters"/> (niente NUL ne' surrogate isolate).
/// Mai il valore ricevuto nei messaggi.
/// </summary>
internal static class PlanRequestParser
{
    private static readonly string[] KnownProperties = ["name", "sport", "document"];
    private static readonly string[] ApplyProperties = ["startDate"];
    private static readonly string[] DraftProperties = ["raceName", "raceType", "raceDate", "sport", "weeklyHours", "availableDays", "startDate"];

    /// <summary>Giorni disponibili della bozza: al piu' 14 voci (i doppioni sono ammessi e ignorati; oltre non c'e' informazione in piu').</summary>
    private const int MaxDraftDays = 14;

    // ---------- piano (POST e PUT) ----------

    public static ParsedPlan? Parse(JsonElement body, out IReadOnlyList<FieldError> errors)
    {
        var list = new List<FieldError>();
        errors = list;
        if (body.EnumerateObject().Any(p => !TemplateRequestParser.IsKnown(p, KnownProperties)))
        {
            list.Add(ApiProblems.Field("body", ApiErrorCodes.UnknownField));
        }

        var name = TemplateRequestParser.ParseName(body, list);
        var sport = TemplateRequestParser.ParseSport(body, list);
        var document = ParseDocument(body, list);

        if (document is not null && sport is not null && !string.Equals(TemplateRequestParser.Name(document.Sport), sport, StringComparison.Ordinal))
        {
            // Lo sport del campo e' valido ma diverso da quello del documento (stessa regola e stesso codice dei template).
            list.Insert(list.FindLastIndex(e => e.Field == "name") + 1, ApiProblems.Field("sport", ApiErrorCodes.SportMismatch));
        }

        if (list.Count > TemplateRequestParser.MaxReportedErrors)
        {
            list.RemoveRange(TemplateRequestParser.MaxReportedErrors, list.Count - TemplateRequestParser.MaxReportedErrors);
        }

        if (list.Count > 0 || name is null || sport is null || document is null)
        {
            return null;
        }

        var normalized = Normalize(document);
        string json;
        try
        {
            json = PlanDocumentJson.Serialize(normalized);
        }
        catch (PlanFormatException)
        {
            list.Add(ApiProblems.Field("document", ApiErrorCodes.InvalidDocument));
            return null;
        }

        return new ParsedPlan(name, sport, normalized, json);
    }

    /// <summary>Legge il documento dal corpo e lo valida; <c>null</c> (con gli errori) se non e' accettabile.</summary>
    private static PlanDocument? ParseDocument(JsonElement body, List<FieldError> errors)
    {
        if (!body.TryGetProperty("document", out var element) || element.ValueKind == JsonValueKind.Null)
        {
            errors.Add(ApiProblems.Field("document", ApiErrorCodes.Required));
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            errors.Add(ApiProblems.Field("document", ApiErrorCodes.InvalidType));
            return null;
        }

        PlanDocument document;
        try
        {
            document = PlanDocumentJson.Deserialize(element.GetRawText());
        }
        catch (Exception ex) when (ex is PlanFormatException or FormatException or InvalidOperationException or OverflowException)
        {
            // Il messaggio dell'eccezione nomina proprieta' e valori ricevuti: non si riporta.
            errors.Add(ApiProblems.Field("document", ApiErrorCodes.InvalidDocument));
            return null;
        }

        var found = Check(document);
        errors.AddRange(found);
        return found.Count > 0 ? null : document;
    }

    /// <summary>
    /// Tutte le regole del documento: <see cref="PlanValidator"/> (senza date note), testi validi, date nel calendario (2000..2100) e ultimo giorno del
    /// piano non oltre il 2100-12-31. I percorsi hanno il prefisso <c>document.</c>. Usata anche da <c>apply</c> sul documento con la nuova data di inizio.
    /// </summary>
    public static IReadOnlyList<FieldError> Check(PlanDocument document)
    {
        var errors = new List<FieldError>();
        foreach (var problem in PlanValidator.Validate(document, knownDates: null))
        {
            errors.Add(ApiProblems.Field("document." + problem.Field, problem.Type));
        }

        CheckText(document.Goal?.Name, "document.goal.name", errors);
        CheckText(document.Goal?.RaceType, "document.goal.raceType", errors);
        for (var i = 0; i < (document.Mesocycles?.Count ?? 0); i++)
        {
            var meso = document.Mesocycles![i];
            if (meso is null)
            {
                continue;
            }

            CheckText(meso.Name, $"document.mesocycles[{i}].name", errors);
            for (var m = 0; m < (meso.Microcycles?.Count ?? 0); m++)
            {
                var workouts = meso.Microcycles![m]?.Workouts;
                for (var w = 0; w < (workouts?.Count ?? 0); w++)
                {
                    CheckText(workouts![w]?.TemplateId, $"document.mesocycles[{i}].microcycles[{m}].workouts[{w}].templateId", errors);
                }
            }
        }

        if (document.Goal?.Date is { } goalDate && !InCalendar(goalDate))
        {
            errors.Add(ApiProblems.Field("document.goal.date", ApiErrorCodes.OutOfRange));
        }

        if (document.StartDate is { } startDate && !InCalendar(startDate))
        {
            errors.Add(ApiProblems.Field("document.startDate", ApiErrorCodes.OutOfRange));
        }

        if (errors.Count == 0 && PlanValidator.ResolveStartDate(document) is { } start)
        {
            // Il piano intero (dalla data di inizio, anche ricavata dalla gara) deve stare nel calendario.
            var weeks = document.Mesocycles!.Sum(m => m.Microcycles.Count);
            var lastDay = (long)start.DayNumber + (long)weeks * PlanLimits.DaysPerMicrocycle - 1;
            if (start < CalendarService.MinDay || lastDay > CalendarService.MaxDay.DayNumber)
            {
                errors.Add(ApiProblems.Field(document.StartDate is null ? "document.goal.date" : "document.startDate", ApiErrorCodes.OutOfRange));
            }
        }

        return errors;
    }

    private static bool InCalendar(DateOnly day) => day >= CalendarService.MinDay && day <= CalendarService.MaxDay;

    private static void CheckText(string? text, string field, List<FieldError> errors)
    {
        if (TextRules.HasInvalidCharacters(text))
        {
            errors.Add(ApiProblems.Field(field, ApiErrorCodes.InvalidType));
        }
    }

    /// <summary>Testi senza spazi ai bordi (le regole di lunghezza del Core guardano il testo ripulito): il documento salvato e le colonne derivate usano questi valori.</summary>
    private static PlanDocument Normalize(PlanDocument document) => document with
    {
        Goal = document.Goal is null ? null : document.Goal with { Name = document.Goal.Name?.Trim(), RaceType = document.Goal.RaceType?.Trim() },
        Mesocycles =
        [
            .. document.Mesocycles.Select(meso => meso with
            {
                Name = meso.Name?.Trim(),
                Microcycles =
                [
                    .. meso.Microcycles.Select(micro => micro with
                    {
                        Workouts = [.. micro.Workouts.Select(workout => workout with { TemplateId = workout.TemplateId.Trim() })],
                    }),
                ],
            }),
        ],
    };

    // ---------- apply ----------

    /// <summary>Corpo di <c>apply</c>: solo <c>startDate</c>, <c>yyyy-MM-dd</c> valido, dal 2000-01-01 al 2100-12-31.</summary>
    public static DateOnly? ParseApply(JsonElement body, out IReadOnlyList<FieldError> errors)
    {
        var list = new List<FieldError>();
        errors = list;
        AddUnknownField(body, ApplyProperties, list);
        var start = ParseDate(body, "startDate", required: true, list);
        return list.Count > 0 ? null : start;
    }

    // ---------- bozza ----------

    public static DraftRequest? ParseDraft(JsonElement body, out IReadOnlyList<FieldError> errors)
    {
        var list = new List<FieldError>();
        errors = list;
        AddUnknownField(body, DraftProperties, list);
        var raceName = ParseOptionalText(body, "raceName", list);
        var raceType = ParseOptionalText(body, "raceType", list);
        var raceDate = ParseDate(body, "raceDate", required: true, list);
        var sport = TemplateRequestParser.ParseSport(body, list);
        var hours = ParseHours(body, list);
        var days = ParseDays(body, list);
        var startDate = ParseDate(body, "startDate", required: false, list);

        if (list.Count > 0 || raceDate is null || sport is null || hours is null || days is null)
        {
            return null;
        }

        return new DraftRequest(raceName, raceType, raceDate.Value, SportOf(sport), hours.Value, days, startDate);
    }

    private static WorkoutSport SportOf(string sport) => sport switch
    {
        "run" => WorkoutSport.Run,
        "ride" => WorkoutSport.Ride,
        "swim" => WorkoutSport.Swim,
        _ => WorkoutSport.Multisport,
    };

    /// <summary>Testo facoltativo (nome o tipo di gara): le regole di lunghezza sono del generatore; qui solo il tipo e i caratteri.</summary>
    private static string? ParseOptionalText(JsonElement body, string field, List<FieldError> errors)
    {
        if (!body.TryGetProperty(field, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (!TemplateRequestParser.TryGetText(element, out var text) || TextRules.HasInvalidCharacters(text))
        {
            errors.Add(ApiProblems.Field(field, ApiErrorCodes.InvalidType));
            return null;
        }

        return text;
    }

    private static double? ParseHours(JsonElement body, List<FieldError> errors)
    {
        if (!body.TryGetProperty("weeklyHours", out var element) || element.ValueKind == JsonValueKind.Null)
        {
            errors.Add(ApiProblems.Field("weeklyHours", ApiErrorCodes.Required));
            return null;
        }

        if (element.ValueKind != JsonValueKind.Number)
        {
            errors.Add(ApiProblems.Field("weeklyHours", ApiErrorCodes.InvalidType));
            return null;
        }

        if (!element.TryGetDouble(out var hours) || !double.IsFinite(hours))
        {
            errors.Add(ApiProblems.Field("weeklyHours", ApiErrorCodes.OutOfRange));
            return null;
        }

        return hours;
    }

    /// <summary>Giorni disponibili: nomi inglesi (<c>monday</c>..<c>sunday</c>, senza distinzione di maiuscole) o numeri 0..6 con la convenzione di <see cref="DayOfWeek"/> (0 = domenica).</summary>
    private static List<DayOfWeek>? ParseDays(JsonElement body, List<FieldError> errors)
    {
        if (!body.TryGetProperty("availableDays", out var element) || element.ValueKind == JsonValueKind.Null)
        {
            errors.Add(ApiProblems.Field("availableDays", ApiErrorCodes.Required));
            return null;
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            errors.Add(ApiProblems.Field("availableDays", ApiErrorCodes.InvalidType));
            return null;
        }

        if (element.GetArrayLength() > MaxDraftDays)
        {
            errors.Add(ApiProblems.Field("availableDays", ApiErrorCodes.OutOfRange));
            return null;
        }

        var days = new List<DayOfWeek>();
        var ok = true;
        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            var field = $"availableDays[{index++}]";
            if (item.ValueKind == JsonValueKind.Number)
            {
                if (!item.TryGetInt32(out var number) || number is < 0 or > 6)
                {
                    errors.Add(ApiProblems.Field(field, ApiErrorCodes.OutOfRange));
                    ok = false;
                    continue;
                }

                days.Add((DayOfWeek)number);
            }
            else if (TemplateRequestParser.TryGetText(item, out var text))
            {
                if (TryDayName(text, out var day))
                {
                    days.Add(day);
                }
                else
                {
                    errors.Add(ApiProblems.Field(field, ApiErrorCodes.UnknownValue));
                    ok = false;
                }
            }
            else
            {
                errors.Add(ApiProblems.Field(field, ApiErrorCodes.InvalidType));
                ok = false;
            }
        }

        return ok ? days : null;
    }

    private static bool TryDayName(string text, out DayOfWeek day)
    {
        day = default;
        foreach (var candidate in Enum.GetValues<DayOfWeek>())
        {
            if (string.Equals(candidate.ToString(), text, StringComparison.OrdinalIgnoreCase))
            {
                day = candidate;
                return true;
            }
        }

        return false;
    }

    // ---------- comuni ----------

    private static void AddUnknownField(JsonElement body, string[] known, List<FieldError> errors)
    {
        if (body.EnumerateObject().Any(p => !TemplateRequestParser.IsKnown(p, known)))
        {
            errors.Add(ApiProblems.Field("body", ApiErrorCodes.UnknownField));
        }
    }

    /// <summary>Data <c>yyyy-MM-dd</c> valida, tra <see cref="CalendarService.MinDay"/> e <see cref="CalendarService.MaxDay"/>.</summary>
    private static DateOnly? ParseDate(JsonElement body, string field, bool required, List<FieldError> errors)
    {
        if (!body.TryGetProperty(field, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            if (required)
            {
                errors.Add(ApiProblems.Field(field, ApiErrorCodes.Required));
            }

            return null;
        }

        if (!TemplateRequestParser.TryGetText(element, out var text))
        {
            errors.Add(ApiProblems.Field(field, ApiErrorCodes.InvalidType));
            return null;
        }

        if (!DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            errors.Add(ApiProblems.Field(field, ApiErrorCodes.InvalidFormat));
            return null;
        }

        if (!InCalendar(day))
        {
            errors.Add(ApiProblems.Field(field, ApiErrorCodes.OutOfRange));
            return null;
        }

        return day;
    }
}
