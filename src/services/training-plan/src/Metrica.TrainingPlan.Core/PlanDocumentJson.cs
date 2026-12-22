using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Metrica.TrainingPlan.Core;

/// <summary>
/// Serializzazione JSON del piano (DEC-004) con <c>System.Text.Json</c>, nello stile di <see cref="WorkoutDocumentJson"/>: proprieta' camelCase in ordine fisso,
/// enum come stringhe del contratto, date <c>yyyy-MM-dd</c>, proprieta' assenti se nulle; andata e ritorno senza perdite e stabile al byte. La lettura e' stretta:
/// proprieta' o enum sconosciuti, tipi errati e date non valide lanciano <see cref="PlanFormatException"/>; i campi mancanti restano nulli e li segnala <see cref="PlanValidator"/>.
/// </summary>
public static class PlanDocumentJson
{
    private const int MaxReadDepth = 64;
    private const string DateFormat = "yyyy-MM-dd";

    private static readonly JsonWriterOptions WriterOptions = new() { Indented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonDocumentOptions ReaderOptions = new() { MaxDepth = MaxReadDepth };

    private static readonly NameMap<WorkoutSport> Sports = new("sport",
        (WorkoutSport.Run, "run"), (WorkoutSport.Ride, "ride"), (WorkoutSport.Swim, "swim"), (WorkoutSport.Multisport, "multisport"));

    private static readonly NameMap<PhaseKind> Phases = new("phase",
        (PhaseKind.Base, "base"), (PhaseKind.Build, "build"), (PhaseKind.Peak, "peak"),
        (PhaseKind.Taper, "taper"), (PhaseKind.Race, "race"), (PhaseKind.Recovery, "recovery"));

    /// <summary>Serializza il piano; lancia <see cref="PlanFormatException"/> se contiene valori non rappresentabili (NaN, infinito, enum non definiti, elementi nulli).</summary>
    public static string Serialize(PlanDocument plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        try
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, WriterOptions))
            {
                WritePlan(writer, plan);
            }

            return System.Text.Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NullReferenceException)
        {
            throw new PlanFormatException("Piano non serializzabile: " + ex.Message, ex);
        }
    }

    /// <summary>Legge un piano; lancia <see cref="PlanFormatException"/> se il JSON non e' valido per lo schema.</summary>
    public static PlanDocument Deserialize(string json)
    {
        if (json is null)
        {
            throw new PlanFormatException("JSON assente.");
        }

        try
        {
            using var parsed = JsonDocument.Parse(json, ReaderOptions);
            return ReadPlan(parsed.RootElement);
        }
        catch (JsonException ex)
        {
            throw new PlanFormatException("JSON non valido: " + ex.Message, ex);
        }
    }

    // ---- scrittura ----

    private static void WritePlan(Utf8JsonWriter w, PlanDocument p)
    {
        w.WriteStartObject();
        w.WriteNumber("schemaVersion", p.SchemaVersion);
        w.WriteString("sport", Sports.Name(p.Sport));
        if (p.Goal is { } goal)
        {
            w.WriteStartObject("goal");
            WriteOptional(w, "name", goal.Name);
            WriteOptional(w, "date", goal.Date);
            WriteOptional(w, "raceType", goal.RaceType);
            w.WriteEndObject();
        }

        WriteOptional(w, "startDate", p.StartDate);
        if (p.Mesocycles is null)
        {
            throw new PlanFormatException("Elenco 'mesocycles' nullo.");
        }

        w.WriteStartArray("mesocycles");
        foreach (var meso in p.Mesocycles)
        {
            w.WriteStartObject();
            w.WriteString("phase", Phases.Name(meso.Phase));
            WriteOptional(w, "name", meso.Name);
            if (meso.StartWeek is { } startWeek)
            {
                w.WriteNumber("startWeek", startWeek);
            }

            if (meso.TaperDays is { } taperDays)
            {
                w.WriteNumber("taperDays", taperDays);
            }

            WriteOptional(w, "taperReductionPercent", meso.TaperReductionPercent);
            if (meso.Microcycles is null)
            {
                throw new PlanFormatException("Elenco 'microcycles' nullo.");
            }

            w.WriteStartArray("microcycles");
            foreach (var micro in meso.Microcycles)
            {
                WriteMicrocycle(w, micro);
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static void WriteMicrocycle(Utf8JsonWriter w, Microcycle m)
    {
        w.WriteStartObject();
        WriteOptional(w, "targetTss", m.TargetTss);
        WriteOptional(w, "targetHours", m.TargetHours);
        w.WriteBoolean("isRecovery", m.IsRecovery);
        if (m.Workouts is null)
        {
            throw new PlanFormatException("Elenco 'workouts' nullo.");
        }

        w.WriteStartArray("workouts");
        foreach (var workout in m.Workouts)
        {
            w.WriteStartObject();
            w.WriteNumber("dayIndex", workout.DayIndex);
            WriteOptional(w, "templateId", workout.TemplateId);
            if (workout.Sport is { } sport)
            {
                w.WriteString("sport", Sports.Name(sport));
            }

            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static void WriteOptional(Utf8JsonWriter w, string name, double? value)
    {
        if (value is { } v)
        {
            w.WriteNumber(name, v);
        }
    }

    private static void WriteOptional(Utf8JsonWriter w, string name, string? value)
    {
        if (value is not null)
        {
            w.WriteString(name, value);
        }
    }

    private static void WriteOptional(Utf8JsonWriter w, string name, DateOnly? value)
    {
        if (value is { } v)
        {
            w.WriteString(name, v.ToString(DateFormat, CultureInfo.InvariantCulture));
        }
    }

    // ---- lettura ----

    private static PlanDocument ReadPlan(JsonElement e)
    {
        var o = new Obj(e, "piano", "schemaVersion", "sport", "goal", "startDate", "mesocycles");
        var sport = Sports.Parse(o.RequiredString("sport"));
        PlanGoal? goal = null;
        if (o.Has("goal"))
        {
            var g = new Obj(o.Object("goal"), "goal", "name", "date", "raceType");
            goal = new PlanGoal(g.OptionalString("name"), g.OptionalDate("date"), g.OptionalString("raceType"));
        }

        var mesocycles = o.Has("mesocycles") ? o.Array("mesocycles").EnumerateArray().Select(ReadMesocycle).ToList() : null!;
        return new PlanDocument(o.RequiredInt("schemaVersion"), sport, goal, o.OptionalDate("startDate"), mesocycles);
    }

    private static Mesocycle ReadMesocycle(JsonElement e)
    {
        var o = new Obj(e, "mesociclo", "phase", "name", "startWeek", "taperDays", "taperReductionPercent", "microcycles");
        var micro = o.Has("microcycles") ? o.Array("microcycles").EnumerateArray().Select(ReadMicrocycle).ToList() : null!;
        return new Mesocycle(
            Phases.Parse(o.RequiredString("phase")),
            o.OptionalString("name"),
            micro,
            o.OptionalInt("startWeek"),
            o.OptionalInt("taperDays"),
            o.OptionalDouble("taperReductionPercent"));
    }

    private static Microcycle ReadMicrocycle(JsonElement e)
    {
        var o = new Obj(e, "microciclo", "targetTss", "targetHours", "isRecovery", "workouts");
        var workouts = o.Has("workouts") ? o.Array("workouts").EnumerateArray().Select(ReadWorkout).ToList() : [];
        return new Microcycle(o.OptionalDouble("targetTss"), o.OptionalDouble("targetHours"), o.OptionalBool("isRecovery") ?? false, workouts);
    }

    private static PlannedDayWorkout ReadWorkout(JsonElement e)
    {
        var o = new Obj(e, "allenamento pianificato", "dayIndex", "templateId", "sport");
        return new PlannedDayWorkout(
            o.RequiredInt("dayIndex"),
            o.OptionalString("templateId")!,
            o.Has("sport") ? Sports.Parse(o.RequiredString("sport")) : null);
    }

    /// <summary>Oggetto JSON con elenco chiuso di proprieta' ammesse; una proprieta' null equivale ad assente.</summary>
    private readonly struct Obj
    {
        private readonly JsonElement _element;
        private readonly string _context;

        public Obj(JsonElement element, string context, params string[] allowed)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                throw new PlanFormatException($"Atteso un oggetto JSON per {context}.");
            }

            foreach (var property in element.EnumerateObject())
            {
                if (System.Array.IndexOf(allowed, property.Name) < 0)
                {
                    throw new PlanFormatException($"Proprieta' sconosciuta '{property.Name}' in {context}.");
                }
            }

            _element = element;
            _context = context;
        }

        public bool Has(string name) => _element.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null;

        public JsonElement Object(string name) => Get(name, JsonValueKind.Object);

        public JsonElement Array(string name) => Get(name, JsonValueKind.Array);

        public string RequiredString(string name) => Has(name) ? Get(name, JsonValueKind.String).GetString()! : throw Missing(name);

        public string? OptionalString(string name) => Has(name) ? Get(name, JsonValueKind.String).GetString() : null;

        public double? OptionalDouble(string name) => Has(name) ? Get(name, JsonValueKind.Number).GetDouble() : null;

        public bool? OptionalBool(string name)
        {
            if (!Has(name))
            {
                return null;
            }

            var value = _element.GetProperty(name);
            return value.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? value.GetBoolean()
                : throw new PlanFormatException($"'{name}' in {_context}: atteso booleano, trovato {value.ValueKind}.");
        }

        public DateOnly? OptionalDate(string name)
        {
            var text = OptionalString(name);
            if (text is null)
            {
                return null;
            }

            return DateOnly.TryParseExact(text, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? date
                : throw new PlanFormatException($"'{name}' in {_context}: data non valida (atteso {DateFormat}).");
        }

        public int RequiredInt(string name) => OptionalInt(name) ?? throw Missing(name);

        public int? OptionalInt(string name)
        {
            if (!Has(name))
            {
                return null;
            }

            return Get(name, JsonValueKind.Number).TryGetInt32(out var value)
                ? value
                : throw new PlanFormatException($"'{name}' in {_context} non e' un intero a 32 bit.");
        }

        private JsonElement Get(string name, JsonValueKind kind)
        {
            var value = _element.GetProperty(name);
            return value.ValueKind == kind
                ? value
                : throw new PlanFormatException($"'{name}' in {_context}: atteso {kind}, trovato {value.ValueKind}.");
        }

        private PlanFormatException Missing(string name) => new($"Proprieta' obbligatoria '{name}' mancante in {_context}.");
    }

    /// <summary>Corrispondenza esplicita enum - nome nel contratto.</summary>
    private sealed class NameMap<T>
        where T : struct, Enum
    {
        private readonly string _what;
        private readonly Dictionary<T, string> _names = [];
        private readonly Dictionary<string, T> _values = new(StringComparer.Ordinal);

        public NameMap(string what, params (T Value, string Name)[] entries)
        {
            _what = what;
            foreach (var (value, name) in entries)
            {
                _names[value] = name;
                _values[name] = value;
            }
        }

        public string Name(T value) =>
            _names.TryGetValue(value, out var name) ? name : throw new PlanFormatException($"Valore non definito per {_what}: {value}.");

        public T Parse(string name) =>
            _values.TryGetValue(name, out var value) ? value : throw new PlanFormatException($"Valore sconosciuto per {_what}: '{name}'.");
    }
}
