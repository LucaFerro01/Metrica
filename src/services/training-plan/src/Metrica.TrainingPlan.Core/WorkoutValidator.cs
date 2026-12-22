namespace Metrica.TrainingPlan.Core;

/// <summary>Errore di validazione: <paramref name="Field"/> e' una posizione in stile JSON path (<c>nodes[2].children[0].duration.value</c>), <paramref name="Type"/> un codice stabile.</summary>
public sealed record ValidationError(string Field, string Type);

/// <summary>Codici stabili di <see cref="ValidationError.Type"/>, letti dai client (stile degli errori di analytics).</summary>
public static class ValidationErrorTypes
{
    public const string Required = "required";
    public const string InvalidType = "invalid-type";
    public const string OutOfRange = "out-of-range";
    public const string IncompatibleUnit = "incompatible-unit";
    public const string NestingTooDeep = "nesting-too-deep";
    public const string TooManySteps = "too-many-steps";
    public const string MinGreaterThanMax = "min-greater-than-max";
    public const string NotFinite = "not-finite";

    // ---- piani periodizzati (REQ-017) ----

    /// <summary>Buco: un mesociclo inizia dopo la settimana in cui finisce il precedente (<c>startWeek</c> troppo alta).</summary>
    public const string Gap = "gap";

    /// <summary>Sovrapposizione: un mesociclo inizia prima della fine del precedente (<c>startWeek</c> troppo bassa).</summary>
    public const string Overlap = "overlap";

    /// <summary>Ordine delle fasi incoerente: taper non seguito dalla fase gara (o non ultimo), gara non in coda.</summary>
    public const string PhaseOrder = "phase-order";

    /// <summary>Con le date note, il taper non termina il giorno della gara (o il giorno di gara non cade nella settimana di gara).</summary>
    public const string TaperNotAtRace = "taper-not-at-race";

    /// <summary>Lo sport di un allenamento non e' compatibile con lo sport del piano.</summary>
    public const string SportMismatch = "sport-mismatch";
}

/// <summary>Validatore del modello degli step (REQ-008): totale, raccoglie tutti gli errori senza lanciare eccezioni.</summary>
public static class WorkoutValidator
{
    /// <summary>Valida il documento e, se indicato, il nome del template (1–120 caratteri dopo il trim; la descrizione e' del chiamante). Le etichette con NUL o surrogate non accoppiate sono <c>invalid-type</c>.</summary>
    public static IReadOnlyList<ValidationError> Validate(WorkoutDocument document, string? name = null)
    {
        var run = new Run();
        if (name is not null)
        {
            var trimmed = name.Trim();
            if (trimmed.Length == 0)
            {
                run.Add("name", ValidationErrorTypes.Required);
            }
            else if (trimmed.Length > WorkoutLimits.MaxNameLength)
            {
                run.Add("name", ValidationErrorTypes.OutOfRange);
            }
            else if (TextRules.HasInvalidCharacters(trimmed))
            {
                run.Add("name", ValidationErrorTypes.InvalidType);
            }
        }

        if (document is null)
        {
            run.Add("document", ValidationErrorTypes.Required);
            return run.Errors;
        }

        if (document.SchemaVersion != WorkoutDocument.CurrentSchemaVersion)
        {
            run.Add("schemaVersion", ValidationErrorTypes.OutOfRange);
        }

        var sportDefined = Enum.IsDefined(document.Sport);
        if (!sportDefined)
        {
            run.Add("sport", ValidationErrorTypes.InvalidType);
        }

        if (document.Sport == WorkoutSport.Multisport)
        {
            ValidateMultisport(document, run);
        }
        else
        {
            if (document.Segments is not null)
            {
                run.Add("segments", ValidationErrorTypes.InvalidType);
            }

            run.ValidateNodes(document.Nodes, "nodes", sportDefined ? document.Sport : null, 0);
        }

        if (run.Steps > WorkoutLimits.MaxSteps)
        {
            run.Add(document.Sport == WorkoutSport.Multisport ? "segments" : "nodes", ValidationErrorTypes.TooManySteps);
        }

        return run.Errors;
    }

    private static void ValidateMultisport(WorkoutDocument document, Run run)
    {
        if (document.Nodes is not null)
        {
            run.Add("nodes", ValidationErrorTypes.InvalidType);
        }

        var segments = document.Segments;
        if (segments is null || segments.Count == 0)
        {
            run.Add("segments", ValidationErrorTypes.Required);
            return;
        }

        var sportSegments = 0;
        for (var i = 0; i < segments.Count; i++)
        {
            var path = $"segments[{i}]";
            switch (segments[i])
            {
                case null:
                    run.Add(path, ValidationErrorTypes.Required);
                    break;
                case SportSegment segment:
                    sportSegments++;
                    var valid = Enum.IsDefined(segment.Sport) && segment.Sport != WorkoutSport.Multisport;
                    if (!valid)
                    {
                        run.Add(path + ".sport", ValidationErrorTypes.InvalidType);   // un segmento non e' a sua volta multisport
                    }

                    run.ValidateNodes(segment.Nodes, path + ".nodes", valid ? segment.Sport : null, 0);
                    break;
                case TransitionSegment transition:
                    run.CheckNumber(transition.DurationSeconds, path + ".durationSeconds", WorkoutLimits.MaxTimeSeconds);
                    break;
                default:
                    run.Add(path, ValidationErrorTypes.InvalidType);
                    break;
            }
        }

        if (sportSegments < 2)
        {
            run.Add("segments", ValidationErrorTypes.Required);
        }
    }

    private sealed class Run
    {
        public List<ValidationError> Errors { get; } = [];

        public int Steps { get; private set; }

        public void Add(string field, string type) => Errors.Add(new ValidationError(field, type));

        /// <summary>Valida una lista di nodi; <paramref name="level"/> e' il numero di blocchi ripetuti che la contengono.</summary>
        public void ValidateNodes(IReadOnlyList<WorkoutNode>? nodes, string path, WorkoutSport? sport, int level)
        {
            if (nodes is null || nodes.Count == 0)
            {
                Add(path, ValidationErrorTypes.Required);
                return;
            }

            for (var i = 0; i < nodes.Count; i++)
            {
                var nodePath = $"{path}[{i}]";
                switch (nodes[i])
                {
                    case null:
                        Add(nodePath, ValidationErrorTypes.Required);
                        break;
                    case WorkoutStep step:
                        Steps++;
                        ValidateStep(step, nodePath, sport);
                        break;
                    case RepeatBlock block:
                        ValidateRepeat(block, nodePath, sport, level + 1);
                        break;
                    default:
                        Add(nodePath, ValidationErrorTypes.InvalidType);
                        break;
                }
            }
        }

        private void ValidateRepeat(RepeatBlock block, string path, WorkoutSport? sport, int level)
        {
            // Il livello oltre il limite si segnala una volta sola, sul primo blocco troppo profondo.
            if (level == WorkoutLimits.MaxRepeatLevels + 1)
            {
                Add(path, ValidationErrorTypes.NestingTooDeep);
            }

            if (block.Repetitions < WorkoutLimits.MinRepetitions || block.Repetitions > WorkoutLimits.MaxRepetitions)
            {
                Add(path + ".repetitions", ValidationErrorTypes.OutOfRange);
            }

            ValidateNodes(block.Children, path + ".children", sport, level);
        }

        private void ValidateStep(WorkoutStep step, string path, WorkoutSport? sport)
        {
            if (!Enum.IsDefined(step.Kind))
            {
                Add(path + ".kind", ValidationErrorTypes.InvalidType);
            }

            ValidateDuration(step.Duration, path + ".duration");
            if (step.Relative is not null)
            {
                ValidateRelative(step.Relative, path + ".relative", sport);
            }

            if (step.Absolute is not null)
            {
                ValidateAbsolute(step.Absolute, path + ".absolute", sport);
            }

            if (step.Label is { Length: > WorkoutLimits.MaxLabelLength })
            {
                Add(path + ".label", ValidationErrorTypes.OutOfRange);
            }
            else if (TextRules.HasInvalidCharacters(step.Label))
            {
                Add(path + ".label", ValidationErrorTypes.InvalidType);   // NUL o surrogata non accoppiata (TextRules)
            }
        }

        private void ValidateDuration(StepDuration? duration, string path)
        {
            if (duration is null)
            {
                Add(path, ValidationErrorTypes.Required);
                return;
            }

            switch (duration.Kind)
            {
                case DurationKind.Time:
                    CheckRequired(duration.Value, path + ".value", WorkoutLimits.MaxTimeSeconds);
                    break;
                case DurationKind.Distance:
                    CheckRequired(duration.Value, path + ".value", WorkoutLimits.MaxDistanceMeters);
                    break;
                case DurationKind.Open:
                    if (duration.Value is not null)
                    {
                        Add(path + ".value", ValidationErrorTypes.InvalidType);
                    }

                    break;
                default:
                    Add(path + ".kind", ValidationErrorTypes.InvalidType);
                    break;
            }
        }

        private void ValidateRelative(RelativeTarget target, string path, WorkoutSport? sport)
        {
            var metricDefined = Enum.IsDefined(target.Metric);
            if (!metricDefined)
            {
                Add(path + ".metric", ValidationErrorTypes.InvalidType);
            }
            else if (sport is { } s && !WorkoutLimits.IsMetricCompatible(s, target.Metric))
            {
                Add(path + ".metric", ValidationErrorTypes.IncompatibleUnit);
            }

            var hasZone = target.Zone is not null;
            var hasPercent = target.PercentMin is not null || target.PercentMax is not null;
            if (hasZone && hasPercent)
            {
                Add(path, ValidationErrorTypes.InvalidType);
            }
            else if (!hasZone && !hasPercent)
            {
                Add(path, ValidationErrorTypes.Required);
            }
            else if (hasZone)
            {
                var count = metricDefined ? WorkoutLimits.ZoneCount(target.Metric) : int.MaxValue;
                if (target.Zone < 1 || target.Zone > count)
                {
                    Add(path + ".zone", ValidationErrorTypes.OutOfRange);
                }
            }
            else
            {
                var minOk = CheckBound(target.PercentMin, path + ".percentMin", WorkoutLimits.MaxPercent);
                var maxOk = CheckBound(target.PercentMax, path + ".percentMax", WorkoutLimits.MaxPercent);
                if (minOk && maxOk && target.PercentMin > target.PercentMax)
                {
                    Add(path + ".percentMin", ValidationErrorTypes.MinGreaterThanMax);
                }
            }
        }

        private void ValidateAbsolute(AbsoluteTarget target, string path, WorkoutSport? sport)
        {
            if (!Enum.IsDefined(target.Unit))
            {
                Add(path + ".unit", ValidationErrorTypes.InvalidType);
            }
            else if (sport is { } s && !WorkoutLimits.IsUnitCompatible(s, target.Unit))
            {
                Add(path + ".unit", ValidationErrorTypes.IncompatibleUnit);
            }

            var minOk = CheckBound(target.Min, path + ".min", double.PositiveInfinity);
            var maxOk = CheckBound(target.Max, path + ".max", double.PositiveInfinity);
            if (minOk && maxOk && target.Min > target.Max)
            {
                Add(path + ".min", ValidationErrorTypes.MinGreaterThanMax);   // per i ritmi minimo e massimo sono solo limiti numerici
            }
        }

        /// <summary>Valore obbligatorio, finito e in (0, <paramref name="max"/>]; restituisce se e' valido.</summary>
        private bool CheckBound(double? value, string path, double max)
        {
            if (value is null)
            {
                Add(path, ValidationErrorTypes.Required);
                return false;
            }

            return CheckNumber(value.Value, path, max);
        }

        private void CheckRequired(double? value, string path, double max)
        {
            if (value is null)
            {
                Add(path, ValidationErrorTypes.Required);
                return;
            }

            CheckNumber(value.Value, path, max);
        }

        public bool CheckNumber(double value, string path, double max)
        {
            if (!double.IsFinite(value))
            {
                Add(path, ValidationErrorTypes.NotFinite);
                return false;
            }

            if (value <= 0 || value > max)
            {
                Add(path, ValidationErrorTypes.OutOfRange);
                return false;
            }

            return true;
        }
    }
}
