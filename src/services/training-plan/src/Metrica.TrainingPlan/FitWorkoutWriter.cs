using System.Text;
using Dynastream.Fit;
using Metrica.TrainingPlan.Core;
using FitDateTime = Dynastream.Fit.DateTime;
using FitFile = Dynastream.Fit.File;
using FitSport = Dynastream.Fit.Sport;

namespace Metrica.TrainingPlan;

/// <summary>File FIT prodotto e codici degli avvisi (solo codici, mai valori).</summary>
internal sealed record FitWorkoutFile(byte[] Content, IReadOnlyList<string> Warnings);

/// <summary>Errore di esportazione con codice stabile (422): il file non e' rappresentabile.</summary>
internal sealed class FitExportException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

/// <summary>Codici degli avvisi dell'esportazione (intestazione <c>X-Metrica-Export-Warnings</c>): solo codici, mai valori, soglie o identificativi.</summary>
internal static class FitExportWarnings
{
    /// <summary>Almeno uno step con un target (relativo o assoluto) e' stato esportato senza target.</summary>
    public const string UnresolvedTarget = "unresolved-target";

    /// <summary>Per almeno uno step manca una soglia o una zona dell'atleta (o non e' utilizzabile).</summary>
    public const string ThresholdsMissing = "thresholds-missing";

    /// <summary>Analytics non ha risposto: soglie e zone non disponibili (accompagna gli step non risolti).</summary>
    public const string AnalyticsUnavailable = "analytics-unavailable";
}

/// <summary>
/// Scrittore dei file FIT workout (REQ-030, REQ-031; DEC-016). Funzione pura: dallo sport, dai nodi del documento e dagli step RISOLTI con le soglie
/// correnti ai byte del file; l'unico ingresso non deterministico, l'ora di creazione, e' un parametro.
/// </summary>
/// <remarks>
/// <para><b>Che cosa dice l'SDK Garmin.Fit.Sdk 21.221.0 (verificato per riflessione e con prove di codifica, non da dispositivo).</b></para>
/// <list type="bullet">
/// <item><b>Un solo sport per file.</b> <c>WorkoutMesg</c> ha <c>sport</c> e <c>sub_sport</c> (esiste <c>Sport.Multisport</c>, ma <c>WorkoutStepMesg</c> non ha un campo sport):
/// non c'e' modo di dire a quale sport appartiene uno step, quindi un multisport in UN file non e' rappresentabile. DEC-016 (un file per segmento) e' l'unica strada.</item>
/// <item><b>Ripetizioni.</b> Un passo con <c>duration_type = repeat_until_steps_cmplt</c> (6): <c>duration_value</c> = indice (<c>message_index</c>) del primo passo da ripetere,
/// <c>target_value</c> = numero di ripetizioni. Si scrive DOPO i passi del blocco. Il formato non pone un limite all'annidamento; i dispositivi reali non sono verificati.</item>
/// <item><b>Durate.</b> Tempo (<c>duration_type</c> 0): <c>duration_value</c> in MILLISECONDI; distanza (1): in CENTIMETRI; fine libera = <c>open</c> (5), senza valore.</item>
/// <item><b>Target personalizzati</b> (<c>target_type</c> + <c>custom_target_value_low/high</c>, uint32): velocita' (0) in m/s x 1000; frequenza cardiaca (1): il campo vale
/// «% della FC massima se &lt; 100, altrimenti bpm + 100»; potenza (4): «% di FTP se &lt; 1000, altrimenti watt + 1000». <b>Gli offset NON sono applicati dall'SDK</b>
/// (i sottocampi hanno <c>offset = 0</c> e unita' «% or bpm» / «% or watts»): li aggiunge questo scrittore, e il test li verifica con il decoder.</item>
/// <item><b>Limiti di lunghezza dei testi</b> (array di caratteri del profilo FIT, terminatore compreso): nome dell'allenamento e dello step 16, note dello step 50. L'SDK C# non li espone:
/// sono i valori di uno specchio di terze parti del profilo (wkt_name 16, wkt_step_name 16, notes 50), da riverificare con il profilo ufficiale o un dispositivo. Il file non porta mai altro testo dell'utente (niente descrizione).</item>
/// </list>
/// <para>Esportazione: step con target <b>risolto</b> e finito diventano un target personalizzato in valori assoluti (arrotondati all'intero: W, bpm, mm/s); gli altri
/// (non risolti, con un limite aperto, o fuori scala) sono esportati con target <c>open</c> e segnalati. Nessun testo dell'utente senza ripulitura.</para>
/// </remarks>
internal static class FitWorkoutWriter
{
    /// <summary>
    /// Byte UTF-8 del nome dell'allenamento: 16 del campo stringa <c>wkt_name</c> meno il terminatore. Fonte: specchio di terze parti del profilo FIT ufficiale
    /// (<c>wkt_name</c> 16, <c>wkt_step_name</c> 16, <c>notes</c> 50), non verificato sul profilo Garmin ne' su un dispositivo.
    /// </summary>
    public const int MaxNameBytes = 15;

    /// <summary>Byte UTF-8 delle note di uno step: 50 del campo <c>notes</c> meno il terminatore (stessa fonte di <see cref="MaxNameBytes"/>).</summary>
    public const int MaxNotesBytes = 49;

    /// <summary>
    /// Messaggi <c>WorkoutStep</c> per file (passi e passi di ripetizione): oltre, 422 <c>too-many-steps</c>. E' un limite del SERVIZIO, non del formato FIT
    /// (<c>message_index</c> arriva a 65534): il template ne ammette 200 senza contare i blocchi di ripetizione.
    /// </summary>
    public const int MaxSteps = 250;

    private const string FallbackName = "Allenamento";
    private const double MaxWatts = 5000;
    private const double MaxBpm = 300;
    private const double MaxMetersPerSecond = 100;

    /// <summary>
    /// Difesa in profondita' (vedi <see cref="AssignLocalNumbers"/>): la codifica dell'SDK passa da uno stato statico condiviso; serializzarla costa microsecondi.
    /// </summary>
    private static readonly object EncodeLock = new();

    static FitWorkoutWriter()
    {
        // Inizializzazione pigra dei profili dell'SDK (dizionario statico NON thread-safe): la fa il costruttore statico, una volta sola e prima di ogni uso concorrente.
        _ = new FileIdMesg();
        _ = new WorkoutMesg();
        _ = new WorkoutStepMesg();
    }

    /// <summary>
    /// Un numero di messaggio locale per FORMA di messaggio (numero globale e insieme dei campi presenti). Motivo, verificato sul sorgente dell'SDK 21.221.0:
    /// se un messaggio ha MENO campi della definizione gia' scritta sullo stesso numero locale, <c>Mesg.Write</c> aggiunge i campi mancanti prendendo l'oggetto
    /// <c>Field</c> del profilo STATICO CONDIVISO (<c>Profile.GetField</c>) e lo riempie di valori non validi: il profilo viene alterato per sempre (i file successivi
    /// escono con campi in piu' e diversi a seconda della storia, e due esportazioni insieme modificano la stessa lista senza protezione). Con una definizione per forma ogni
    /// messaggio ha esattamente i campi della sua definizione e quel ramo non viene mai percorso: i byte dipendono solo dall'ingresso.
    /// </summary>
    private static void AssignLocalNumbers(IEnumerable<Mesg> messages)
    {
        var shapes = new Dictionary<string, byte>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            var key = message.Num + ":" + string.Join(',', message.Fields.Select(f => f.Num).Order());
            if (!shapes.TryGetValue(key, out var local))
            {
                if (shapes.Count >= 16)
                {
                    throw new InvalidOperationException("Troppe forme di messaggio per i 16 numeri locali del FIT.");
                }

                local = (byte)shapes.Count;
                shapes[key] = local;
            }

            message.LocalNum = local;
        }
    }

    public static FitWorkoutFile Write(
        string name, WorkoutSport sport, IReadOnlyList<WorkoutNode> nodes, ResolvedSegment resolved, DateTimeOffset timeCreated)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(resolved);
        var fitSport = sport switch
        {
            WorkoutSport.Run => FitSport.Running,
            WorkoutSport.Ride => FitSport.Cycling,
            WorkoutSport.Swim => FitSport.Swimming,
            _ => throw new ArgumentOutOfRangeException(nameof(sport), "Un file FIT workout descrive un solo sport."),
        };

        // Il Core numera i percorsi come "nodes[i]" (sport singolo) o "segments[k].nodes[i]" (multisport); i figli di un blocco terminano con ".children".
        var steps = new List<WorkoutStepMesg>();
        var byPath = resolved.Steps.ToDictionary(s => s.Path, StringComparer.Ordinal);
        var warnings = new SortedSet<string>(StringComparer.Ordinal);
        Emit(nodes, resolved.Path == "nodes" ? "nodes" : resolved.Path + ".nodes");

        var fileId = new FileIdMesg();
        fileId.SetType(FitFile.Workout);
        fileId.SetManufacturer(Manufacturer.Development);   // nessun costruttore reale: file di terze parti
        fileId.SetProduct(0);
        fileId.SetTimeCreated(new FitDateTime(timeCreated.UtcDateTime));

        var workoutName = SanitizeText(name, MaxNameBytes);
        var workout = new WorkoutMesg();
        workout.SetSport(fitSport);
        workout.SetSubSport(SubSport.Generic);
        workout.SetNumValidSteps((ushort)steps.Count);
        workout.SetWktName(workoutName.Length == 0 ? FallbackName : workoutName);

        var messages = new List<Mesg>(steps.Count + 2) { fileId, workout };
        messages.AddRange(steps);
        AssignLocalNumbers(messages);

        lock (EncodeLock)
        {
            using var stream = new MemoryStream();
            var encoder = new Encode(ProtocolVersion.V20);
            encoder.Open(stream);
            foreach (var message in messages)
            {
                encoder.Write(message);
            }

            encoder.Close();
            return new FitWorkoutFile(stream.ToArray(), [.. warnings]);
        }

        void Emit(IReadOnlyList<WorkoutNode> list, string listPath)
        {
            for (var i = 0; i < list.Count; i++)
            {
                var path = $"{listPath}[{i}]";
                switch (list[i])
                {
                    case WorkoutStep step when byPath.TryGetValue(path, out var resolvedStep):
                        steps.Add(Step(step, resolvedStep, NextIndex(), warnings));
                        break;
                    case RepeatBlock block:
                        var first = steps.Count;
                        Emit(block.Children, path + ".children");
                        if (steps.Count > first)   // un blocco senza passi non ha nulla da ripetere
                        {
                            steps.Add(Repeat(NextIndex(), first, block.Repetitions));
                        }

                        break;
                }
            }
        }

        ushort NextIndex()
        {
            if (steps.Count >= MaxSteps)
            {
                throw new FitExportException(FitExportErrorCodes.TooManySteps);
            }

            return (ushort)steps.Count;
        }
    }

    private static WorkoutStepMesg Repeat(ushort index, int firstStep, int repetitions)
    {
        var mesg = new WorkoutStepMesg();
        mesg.SetMessageIndex(index);
        mesg.SetDurationType(WktStepDuration.RepeatUntilStepsCmplt);
        mesg.SetDurationValue((uint)firstStep);                  // indice del primo passo da ripetere
        mesg.SetTargetType(WktStepTarget.Open);                  // doc Garmin, "Repeat steps": target_type = open (2)
        mesg.SetTargetValue((uint)Math.Max(repetitions, 1));     // numero di ripetizioni
        return mesg;
    }

    private static WorkoutStepMesg Step(WorkoutStep step, ResolvedStep resolved, ushort index, SortedSet<string> warnings)
    {
        var mesg = new WorkoutStepMesg();
        mesg.SetMessageIndex(index);

        var value = step.Duration?.Value;
        switch (step.Duration?.Kind)
        {
            case DurationKind.Time when value is { } seconds && double.IsFinite(seconds) && seconds > 0:
                mesg.SetDurationType(WktStepDuration.Time);
                mesg.SetDurationValue(Scaled(seconds, 1000));          // millisecondi
                break;
            case DurationKind.Distance when value is { } meters && double.IsFinite(meters) && meters > 0:
                mesg.SetDurationType(WktStepDuration.Distance);
                mesg.SetDurationValue(Scaled(meters, 100));            // centimetri
                break;
            default:
                mesg.SetDurationType(WktStepDuration.Open);
                break;
        }

        mesg.SetIntensity(step.Kind switch
        {
            StepKind.Warmup => Intensity.Warmup,
            StepKind.Cooldown => Intensity.Cooldown,
            StepKind.Recovery => Intensity.Recovery,
            StepKind.Work => Intensity.Active,
            _ => Intensity.Other,
        });

        if (TryTarget(resolved.Target, out var type, out var low, out var high))
        {
            mesg.SetTargetType(type);
            mesg.SetCustomTargetValueLow(low);
            mesg.SetCustomTargetValueHigh(high);
        }
        else
        {
            mesg.SetTargetType(WktStepTarget.Open);
            NoteUnresolved(resolved, warnings);
        }

        var notes = SanitizeText(step.Label, MaxNotesBytes);
        if (notes.Length > 0)
        {
            mesg.SetNotes(notes);
        }

        return mesg;
    }

    /// <summary>Uno step con un target dichiarato e non esportato: avviso (uno step senza alcun target non lo e').</summary>
    private static void NoteUnresolved(ResolvedStep step, SortedSet<string> warnings)
    {
        if (step.Status.IsResolved)
        {
            warnings.Add(FitExportWarnings.UnresolvedTarget);   // risolto ma non rappresentabile: limite aperto o fuori scala
            return;
        }

        if (step.Status.Reason == StepReasons.NoTarget)
        {
            return;
        }

        warnings.Add(FitExportWarnings.UnresolvedTarget);
        if (step.Status.Reason is StepReasons.MissingThreshold or StepReasons.InvalidThreshold or StepReasons.MissingZone or StepReasons.InvalidZone)
        {
            warnings.Add(FitExportWarnings.ThresholdsMissing);
        }
    }

    /// <summary>Il target come campi FIT in valori assoluti; <c>false</c> se manca, ha un limite aperto o non e' un numero esportabile.</summary>
    private static bool TryTarget(ResolvedTarget? target, out WktStepTarget type, out uint low, out uint high)
    {
        type = WktStepTarget.Open;
        low = high = 0;
        if (target is not { Min: { } min, Max: { } max } || !double.IsFinite(min) || !double.IsFinite(max) || min > max)
        {
            return false;
        }

        switch (target.Unit)
        {
            case TargetUnit.Watt:
                if (!InRange(min, max, MaxWatts))
                {
                    return false;
                }

                (type, low, high) = (WktStepTarget.Power, Whole(min) + 1000, Whole(max) + 1000);   // watt + 1000
                return true;
            case TargetUnit.Bpm:
                if (!InRange(min, max, MaxBpm))
                {
                    return false;
                }

                (type, low, high) = (WktStepTarget.HeartRate, Whole(min) + 100, Whole(max) + 100);   // bpm + 100
                return true;
            default:
                // Velocita' in m/s: per un ritmo (s/km, s/100 m) il valore minore e' il piu' veloce, quindi il limite BASSO di velocita' e' il ritmo maggiore.
                var slow = UnitConversions.ToMetersPerSecond(target.Unit, target.Unit == TargetUnit.MetersPerSecond ? min : max);
                var fast = UnitConversions.ToMetersPerSecond(target.Unit, target.Unit == TargetUnit.MetersPerSecond ? max : min);
                if (slow is not { } lowSpeed || fast is not { } highSpeed || !InRange(lowSpeed, highSpeed, MaxMetersPerSecond) || Scaled(lowSpeed, 1000) == 0)
                {
                    return false;
                }

                (type, low, high) = (WktStepTarget.Speed, Scaled(lowSpeed, 1000), Scaled(highSpeed, 1000));   // m/s x 1000
                return true;
        }
    }

    private static bool InRange(double min, double max, double limit) => min > 0 && max <= limit && Math.Round(min, MidpointRounding.AwayFromZero) >= 1;

    private static uint Whole(double value) => (uint)Math.Round(value, MidpointRounding.AwayFromZero);

    /// <summary>Valore scalato e arrotondato, almeno 1 e al piu' <see cref="uint.MaxValue"/>.</summary>
    private static uint Scaled(double value, double scale) =>
        (uint)Math.Clamp(Math.Round(value * scale, MidpointRounding.AwayFromZero), 1, uint.MaxValue);

    /// <summary>
    /// Testo libero adatto a un campo stringa FIT: controlli, formattazione (compresa la direzione del testo), separatori e caratteri non assegnati o non
    /// validi diventano uno spazio; gli spazi consecutivi si fondono e i bordi si tagliano; il risultato sta in <paramref name="maxBytes"/> byte UTF-8, tagliato
    /// sempre su un confine di carattere (mai una sequenza spezzata, mai una coppia di surrogate divisa).
    /// </summary>
    public static string SanitizeText(string? text, int maxBytes)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        var bytes = 0;
        var pendingSpace = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (IsSeparator(rune))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            var needed = rune.Utf8SequenceLength + (pendingSpace ? 1 : 0);
            if (bytes + needed > maxBytes)
            {
                break;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                bytes++;
                pendingSpace = false;
            }

            builder.Append(rune.ToString());
            bytes += rune.Utf8SequenceLength;
        }

        return builder.ToString();
    }

    private static bool IsSeparator(Rune rune)
    {
        if (rune.Value == 0xFFFD || Rune.IsWhiteSpace(rune))   // U+FFFD: sequenza non valida (surrogata spaiata)
        {
            return true;
        }

        return Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.Control
            or System.Globalization.UnicodeCategory.Format
            or System.Globalization.UnicodeCategory.LineSeparator
            or System.Globalization.UnicodeCategory.ParagraphSeparator
            or System.Globalization.UnicodeCategory.PrivateUse
            or System.Globalization.UnicodeCategory.OtherNotAssigned
            or System.Globalization.UnicodeCategory.Surrogate;
    }
}
