using System.Text.Json;
using Metrica.TrainingPlan.Core;

namespace Metrica.TrainingPlan;

/// <summary>Richiesta di scrittura gia' validata: valori normalizzati e documento letto e riscritto dal Core.</summary>
internal sealed record ParsedTemplate(string Name, string Sport, string? Description, WorkoutDocument Document, string DocumentJson);

/// <summary>
/// Lettura e validazione del corpo di <c>POST</c>/<c>PUT /templates</c>. Errori per campo con i codici di <c>analytics</c> (<c>required</c>,
/// <c>invalid-type</c>, <c>out-of-range</c>, <c>unknown-value</c>, <c>unknown-field</c>) e, per il documento, quelli del Core con il prefisso
/// <c>document.</c> sul percorso (<c>document.nodes[0].repetitions</c>). Regola dello sport: il campo <c>sport</c> e' obbligatorio e deve
/// essere uguale a <c>document.sport</c> (<c>sport-mismatch</c>). Mai il valore ricevuto nei messaggi.
/// </summary>
internal static class TemplateRequestParser
{
    /// <summary>Descrizione: al massimo 2000 caratteri dopo il trim.</summary>
    public const int MaxDescriptionLength = 2000;

    /// <summary>Errori riportati al massimo: oltre, un documento rotto produrrebbe risposte enormi senza informazione in piu'.</summary>
    public const int MaxReportedErrors = 100;

    public static readonly string[] Sports = ["run", "ride", "swim", "multisport"];

    private static readonly string[] KnownProperties = ["name", "sport", "description", "document"];

    public static ParsedTemplate? Parse(JsonElement body, out IReadOnlyList<FieldError> errors)
    {
        var list = new List<FieldError>();
        errors = list;
        if (body.EnumerateObject().Any(p => !IsKnown(p, KnownProperties)))
        {
            list.Add(ApiProblems.Field("body", ApiErrorCodes.UnknownField));
        }

        var name = ParseName(body, list);
        var sport = ParseSport(body, list);
        var (description, descriptionOk) = ParseDescription(body, list);
        var (document, documentJson) = ParseDocument(body, list);

        if (document is not null && sport is not null && !string.Equals(Name(document.Sport), sport, StringComparison.Ordinal))
        {
            // Lo sport del campo e' valido ma diverso da quello del documento.
            list.Insert(list.FindLastIndex(e => e.Field == "name") + 1, ApiProblems.Field("sport", ApiErrorCodes.SportMismatch));
        }

        if (list.Count > MaxReportedErrors)
        {
            list.RemoveRange(MaxReportedErrors, list.Count - MaxReportedErrors);
        }

        if (list.Count > 0 || name is null || sport is null || !descriptionOk || document is null || documentJson is null)
        {
            return null;
        }

        return new ParsedTemplate(name, sport, description, document, documentJson);
    }

    /// <summary>Proprieta' nota; un nome con un escape non UTF-16 valido (per cui <c>Name</c> lancia) e' sconosciuto.</summary>
    internal static bool IsKnown(JsonProperty property, string[] known)
    {
        try
        {
            return known.Contains(property.Name, StringComparer.Ordinal);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Nome dello sport nel contratto (<c>run</c>, <c>ride</c>, <c>swim</c>, <c>multisport</c>).</summary>
    public static string Name(WorkoutSport sport) => sport switch
    {
        WorkoutSport.Run => "run",
        WorkoutSport.Ride => "ride",
        WorkoutSport.Swim => "swim",
        WorkoutSport.Multisport => "multisport",
        _ => throw new ArgumentOutOfRangeException(nameof(sport)),
    };

    /// <summary>
    /// Il testo di una stringa JSON; <c>false</c> se non e' una stringa o se contiene un escape che non e' UTF-16 valido (surrogata isolata,
    /// per cui <c>GetString</c> lancia): in quel caso non e' un testo accettabile.
    /// </summary>
    internal static bool TryGetText(JsonElement element, out string text)
    {
        text = string.Empty;
        if (element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        try
        {
            text = element.GetString()!;
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Nome (o titolo, <paramref name="field"/>): 1-120 caratteri dopo il trim, senza NUL ne' surrogate isolate.</summary>
    internal static string? ParseName(JsonElement body, List<FieldError> errors, string field = "name")
    {
        if (!body.TryGetProperty(field, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            errors.Add(ApiProblems.Field(field, ApiErrorCodes.Required));
            return null;
        }

        if (!TryGetText(element, out var raw))
        {
            errors.Add(ApiProblems.Field(field, ApiErrorCodes.InvalidType));
            return null;
        }

        var name = raw.Trim();
        if (name.Length == 0)
        {
            errors.Add(ApiProblems.Field(field, ApiErrorCodes.Required));
            return null;
        }

        if (name.Length > WorkoutLimits.MaxNameLength)
        {
            errors.Add(ApiProblems.Field(field, ApiErrorCodes.OutOfRange));
            return null;
        }

        if (TextRules.HasInvalidCharacters(name))
        {
            errors.Add(ApiProblems.Field(field, ApiErrorCodes.InvalidType));
            return null;
        }

        return name;
    }

    internal static string? ParseSport(JsonElement body, List<FieldError> errors)
    {
        if (!body.TryGetProperty("sport", out var element) || element.ValueKind == JsonValueKind.Null)
        {
            errors.Add(ApiProblems.Field("sport", ApiErrorCodes.Required));
            return null;
        }

        if (!TryGetText(element, out var sport))
        {
            errors.Add(ApiProblems.Field("sport", ApiErrorCodes.InvalidType));
            return null;
        }

        if (!Sports.Contains(sport, StringComparer.Ordinal))
        {
            errors.Add(ApiProblems.Field("sport", ApiErrorCodes.UnknownValue));
            return null;
        }

        return sport;
    }

    private static (string? Description, bool Ok) ParseDescription(JsonElement body, List<FieldError> errors)
    {
        if (!body.TryGetProperty("description", out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return (null, true);
        }

        if (!TryGetText(element, out var raw))
        {
            errors.Add(ApiProblems.Field("description", ApiErrorCodes.InvalidType));
            return (null, false);
        }

        var description = raw.Trim();
        if (description.Length > MaxDescriptionLength)
        {
            errors.Add(ApiProblems.Field("description", ApiErrorCodes.OutOfRange));
            return (null, false);
        }

        if (TextRules.HasInvalidCharacters(description))
        {
            errors.Add(ApiProblems.Field("description", ApiErrorCodes.InvalidType));
            return (null, false);
        }

        return (description.Length == 0 ? null : description, true);
    }

    internal static (WorkoutDocument? Document, string? Json) ParseDocument(JsonElement body, List<FieldError> errors)
    {
        if (!body.TryGetProperty("document", out var element) || element.ValueKind == JsonValueKind.Null)
        {
            errors.Add(ApiProblems.Field("document", ApiErrorCodes.Required));
            return (null, null);
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            errors.Add(ApiProblems.Field("document", ApiErrorCodes.InvalidType));
            return (null, null);
        }

        WorkoutDocument document;
        try
        {
            document = WorkoutDocumentJson.Deserialize(element.GetRawText());
        }
        catch (Exception ex) when (ex is WorkoutDocumentFormatException or FormatException or InvalidOperationException or OverflowException)
        {
            // Il messaggio dell'eccezione nomina proprieta' e valori ricevuti: non si riporta.
            errors.Add(ApiProblems.Field("document", ApiErrorCodes.InvalidDocument));
            return (null, null);
        }

        var problems = WorkoutValidator.Validate(document);
        foreach (var problem in problems)
        {
            errors.Add(ApiProblems.Field("document." + problem.Field, problem.Type));
        }

        if (problems.Count > 0)
        {
            return (null, null);
        }

        try
        {
            return (document, WorkoutDocumentJson.Serialize(document));
        }
        catch (WorkoutDocumentFormatException)
        {
            errors.Add(ApiProblems.Field("document", ApiErrorCodes.InvalidDocument));
            return (null, null);
        }
    }
}
