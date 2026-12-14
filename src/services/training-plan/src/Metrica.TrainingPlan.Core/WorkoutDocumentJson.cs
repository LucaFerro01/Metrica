using System.Text.Encodings.Web;
using System.Text.Json;

namespace Metrica.TrainingPlan.Core;

/// <summary>
/// Serializzazione JSON del documento (DEC-004) con <c>System.Text.Json</c>: proprieta' camelCase in ordine fisso, enum come stringhe del
/// contratto (<c>s/km</c>, <c>run_pace</c>, ...), nodi polimorfici con discriminatore <c>type</c> (<c>step</c>, <c>repeat</c>; per i segmenti
/// <c>sport</c>, <c>transition</c>), proprieta' assenti se nulle. L'andata e ritorno e' senza perdite e stabile al byte. La lettura e' stretta:
/// discriminatori, enum o proprieta' sconosciuti e tipi errati lanciano <see cref="WorkoutDocumentFormatException"/>; i campi mancanti restano
/// nulli e li segnala <see cref="WorkoutValidator"/>.
/// </summary>
public static class WorkoutDocumentJson
{
    private const int MaxReadDepth = 64;

    private static readonly JsonWriterOptions WriterOptions = new() { Indented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonDocumentOptions ReaderOptions = new() { MaxDepth = MaxReadDepth };

    private static readonly NameMap<WorkoutSport> Sports = new("sport",
        (WorkoutSport.Run, "run"), (WorkoutSport.Ride, "ride"), (WorkoutSport.Swim, "swim"), (WorkoutSport.Multisport, "multisport"));

    private static readonly NameMap<StepKind> Kinds = new("kind",
        (StepKind.Warmup, "warmup"), (StepKind.Work, "work"), (StepKind.Recovery, "recovery"), (StepKind.Cooldown, "cooldown"), (StepKind.Other, "other"));

    private static readonly NameMap<DurationKind> Durations = new("duration kind",
        (DurationKind.Time, "time"), (DurationKind.Distance, "distance"), (DurationKind.Open, "open"));

    private static readonly NameMap<TargetUnit> Units = new("unit",
        (TargetUnit.Watt, "watt"), (TargetUnit.Bpm, "bpm"), (TargetUnit.SecondsPerKm, "s/km"), (TargetUnit.SecondsPer100m, "s/100m"), (TargetUnit.MetersPerSecond, "m/s"));

    private static readonly NameMap<ZoneMetric> Metrics = new("metric",
        (ZoneMetric.Hr, "hr"), (ZoneMetric.Power, "power"), (ZoneMetric.RunPace, "run_pace"), (ZoneMetric.SwimPace, "swim_pace"));

    /// <summary>Serializza il documento; lancia <see cref="WorkoutDocumentFormatException"/> se contiene valori non rappresentabili (NaN, infinito, enum non definiti, elementi nulli).</summary>
    public static string Serialize(WorkoutDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        try
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, WriterOptions))
            {
                WriteDocument(writer, document);
            }

            return System.Text.Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NullReferenceException)
        {
            throw new WorkoutDocumentFormatException("Documento di allenamento non serializzabile: " + ex.Message, ex);
        }
    }

    /// <summary>Legge un documento; lancia <see cref="WorkoutDocumentFormatException"/> se il JSON non e' valido per lo schema.</summary>
    public static WorkoutDocument Deserialize(string json)
    {
        if (json is null)
        {
            throw new WorkoutDocumentFormatException("JSON assente.");
        }

        try
        {
            using var parsed = JsonDocument.Parse(json, ReaderOptions);
            return ReadDocument(parsed.RootElement);
        }
        catch (JsonException ex)
        {
            throw new WorkoutDocumentFormatException("JSON non valido: " + ex.Message, ex);
        }
    }

    // ---- scrittura ----

    private static void WriteDocument(Utf8JsonWriter w, WorkoutDocument d)
    {
        w.WriteStartObject();
        w.WriteNumber("schemaVersion", d.SchemaVersion);
        w.WriteString("sport", Sports.Name(d.Sport));
        if (d.Nodes is not null)
        {
            WriteNodes(w, "nodes", d.Nodes);
        }

        if (d.Segments is not null)
        {
            w.WriteStartArray("segments");
            foreach (var segment in d.Segments)
            {
                switch (segment)
                {
                    case SportSegment s:
                        w.WriteStartObject();
                        w.WriteString("type", "sport");
                        w.WriteString("sport", Sports.Name(s.Sport));
                        WriteNodes(w, "nodes", s.Nodes);
                        w.WriteEndObject();
                        break;
                    case TransitionSegment t:
                        w.WriteStartObject();
                        w.WriteString("type", "transition");
                        w.WriteNumber("durationSeconds", t.DurationSeconds);
                        w.WriteEndObject();
                        break;
                    default:
                        throw new WorkoutDocumentFormatException("Segmento nullo o di tipo sconosciuto.");
                }
            }

            w.WriteEndArray();
        }

        w.WriteEndObject();
    }

    private static void WriteNodes(Utf8JsonWriter w, string property, IReadOnlyList<WorkoutNode>? nodes)
    {
        if (nodes is null)
        {
            throw new WorkoutDocumentFormatException($"Elenco '{property}' nullo.");
        }

        w.WriteStartArray(property);
        foreach (var node in nodes)
        {
            switch (node)
            {
                case WorkoutStep step:
                    WriteStep(w, step);
                    break;
                case RepeatBlock block:
                    w.WriteStartObject();
                    w.WriteString("type", "repeat");
                    w.WriteNumber("repetitions", block.Repetitions);
                    WriteNodes(w, "children", block.Children);
                    w.WriteEndObject();
                    break;
                default:
                    throw new WorkoutDocumentFormatException("Nodo nullo o di tipo sconosciuto.");
            }
        }

        w.WriteEndArray();
    }

    private static void WriteStep(Utf8JsonWriter w, WorkoutStep step)
    {
        w.WriteStartObject();
        w.WriteString("type", "step");
        w.WriteString("kind", Kinds.Name(step.Kind));
        if (step.Duration is { } duration)
        {
            w.WriteStartObject("duration");
            w.WriteString("kind", Durations.Name(duration.Kind));
            WriteOptional(w, "value", duration.Value);
            w.WriteEndObject();
        }

        if (step.Relative is { } relative)
        {
            w.WriteStartObject("relative");
            w.WriteString("metric", Metrics.Name(relative.Metric));
            if (relative.Zone is { } zone)
            {
                w.WriteNumber("zone", zone);
            }

            WriteOptional(w, "percentMin", relative.PercentMin);
            WriteOptional(w, "percentMax", relative.PercentMax);
            w.WriteEndObject();
        }

        if (step.Absolute is { } absolute)
        {
            w.WriteStartObject("absolute");
            w.WriteString("unit", Units.Name(absolute.Unit));
            WriteOptional(w, "min", absolute.Min);
            WriteOptional(w, "max", absolute.Max);
            w.WriteEndObject();
        }

        if (step.Label is not null)
        {
            w.WriteString("label", step.Label);
        }

        w.WriteEndObject();
    }

    private static void WriteOptional(Utf8JsonWriter w, string name, double? value)
    {
        if (value is { } v)
        {
            w.WriteNumber(name, v);
        }
    }

    // ---- lettura ----

    private static WorkoutDocument ReadDocument(JsonElement e)
    {
        var o = new Obj(e, "documento", "schemaVersion", "sport", "nodes", "segments");
        var sport = Sports.Parse(o.RequiredString("sport"));
        IReadOnlyList<WorkoutNode>? nodes = o.Has("nodes") ? ReadNodes(o.Array("nodes")) : null;
        IReadOnlyList<WorkoutSegment>? segments = o.Has("segments") ? o.Array("segments").EnumerateArray().Select(ReadSegment).ToList() : null;
        return new WorkoutDocument(o.RequiredInt("schemaVersion"), sport, nodes, segments);
    }

    private static WorkoutSegment ReadSegment(JsonElement e)
    {
        var type = Obj.PeekType(e, "segmento");
        switch (type)
        {
            case "sport":
                var s = new Obj(e, "segmento sport", "type", "sport", "nodes");
                return new SportSegment(Sports.Parse(s.RequiredString("sport")), s.Has("nodes") ? ReadNodes(s.Array("nodes")) : null!);
            case "transition":
                var t = new Obj(e, "segmento transition", "type", "durationSeconds");
                return new TransitionSegment(t.RequiredDouble("durationSeconds"));
            default:
                throw new WorkoutDocumentFormatException($"Discriminatore di segmento sconosciuto: '{type}'.");
        }
    }

    private static List<WorkoutNode> ReadNodes(JsonElement array) => array.EnumerateArray().Select(ReadNode).ToList();

    private static WorkoutNode ReadNode(JsonElement e)
    {
        var type = Obj.PeekType(e, "nodo");
        switch (type)
        {
            case "step":
                return ReadStep(e);
            case "repeat":
                var r = new Obj(e, "blocco repeat", "type", "repetitions", "children");
                return new RepeatBlock(r.RequiredInt("repetitions"), r.Has("children") ? ReadNodes(r.Array("children")) : null!);
            default:
                throw new WorkoutDocumentFormatException($"Discriminatore di nodo sconosciuto: '{type}'.");
        }
    }

    private static WorkoutStep ReadStep(JsonElement e)
    {
        var o = new Obj(e, "step", "type", "kind", "duration", "relative", "absolute", "label");
        StepDuration? duration = null;
        if (o.Has("duration"))
        {
            var d = new Obj(o.Object("duration"), "duration", "kind", "value");
            duration = new StepDuration(Durations.Parse(d.RequiredString("kind")), d.OptionalDouble("value"));
        }

        RelativeTarget? relative = null;
        if (o.Has("relative"))
        {
            var r = new Obj(o.Object("relative"), "relative", "metric", "zone", "percentMin", "percentMax");
            relative = new RelativeTarget(Metrics.Parse(r.RequiredString("metric")), r.OptionalInt("zone"), r.OptionalDouble("percentMin"), r.OptionalDouble("percentMax"));
        }

        AbsoluteTarget? absolute = null;
        if (o.Has("absolute"))
        {
            var a = new Obj(o.Object("absolute"), "absolute", "unit", "min", "max");
            absolute = new AbsoluteTarget(Units.Parse(a.RequiredString("unit")), a.OptionalDouble("min"), a.OptionalDouble("max"));
        }

        return new WorkoutStep(Kinds.Parse(o.RequiredString("kind")), duration, relative, absolute, o.OptionalString("label"));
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
                throw new WorkoutDocumentFormatException($"Atteso un oggetto JSON per {context}.");
            }

            foreach (var property in element.EnumerateObject())
            {
                if (System.Array.IndexOf(allowed, property.Name) < 0)
                {
                    throw new WorkoutDocumentFormatException($"Proprieta' sconosciuta '{property.Name}' in {context}.");
                }
            }

            _element = element;
            _context = context;
        }

        public static string PeekType(JsonElement e, string context)
        {
            if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String)
            {
                return type.GetString()!;
            }

            throw new WorkoutDocumentFormatException($"Discriminatore 'type' mancante o non testuale per {context}.");
        }

        public bool Has(string name) => _element.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null;

        public JsonElement Object(string name) => Get(name, JsonValueKind.Object);

        public JsonElement Array(string name) => Get(name, JsonValueKind.Array);

        public string RequiredString(string name) => Has(name) ? Get(name, JsonValueKind.String).GetString()! : throw Missing(name);

        public string? OptionalString(string name) => Has(name) ? Get(name, JsonValueKind.String).GetString() : null;

        public double RequiredDouble(string name) => Has(name) ? Get(name, JsonValueKind.Number).GetDouble() : throw Missing(name);

        public double? OptionalDouble(string name) => Has(name) ? Get(name, JsonValueKind.Number).GetDouble() : null;

        public int RequiredInt(string name) => OptionalInt(name) ?? throw Missing(name);

        public int? OptionalInt(string name)
        {
            if (!Has(name))
            {
                return null;
            }

            return Get(name, JsonValueKind.Number).TryGetInt32(out var value)
                ? value
                : throw new WorkoutDocumentFormatException($"'{name}' in {_context} non e' un intero a 32 bit.");
        }

        private JsonElement Get(string name, JsonValueKind kind)
        {
            var value = _element.GetProperty(name);
            return value.ValueKind == kind
                ? value
                : throw new WorkoutDocumentFormatException($"'{name}' in {_context}: atteso {kind}, trovato {value.ValueKind}.");
        }

        private WorkoutDocumentFormatException Missing(string name) => new($"Proprieta' obbligatoria '{name}' mancante in {_context}.");
    }

    /// <summary>Corrispondenza esplicita enum - nome nel contratto (niente convenzioni implicite per i nomi con barra o underscore).</summary>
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
            _names.TryGetValue(value, out var name) ? name : throw new WorkoutDocumentFormatException($"Valore non definito per {_what}: {value}.");

        public T Parse(string name) =>
            _values.TryGetValue(name, out var value) ? value : throw new WorkoutDocumentFormatException($"Valore sconosciuto per {_what}: '{name}'.");
    }
}
