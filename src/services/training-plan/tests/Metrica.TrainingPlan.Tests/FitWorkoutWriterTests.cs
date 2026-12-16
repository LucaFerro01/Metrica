using System.Globalization;
using System.Text;
using Dynastream.Fit;
using Metrica.TrainingPlan.Core;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// <c>FitWorkoutWriter</c> (REQ-030, REQ-031; AC-019): il file si rilegge con il DECODER dell'SDK Garmin (non con il nostro codice) e i valori grezzi sono
/// quelli della specifica FIT verificati sull'SDK 21.221.0: durata a tempo in millisecondi, a distanza in centimetri, velocita' in m/s x 1000,
/// frequenza cardiaca in bpm + 100, potenza in watt + 1000, ripetizione = passo di tipo <c>repeat_until_steps_cmplt</c> con indice del primo passo e conteggio.
/// </summary>
[Trait("Area", "FitExport")]
public sealed class FitWorkoutWriterTests
{
    // Valori dell'SDK (byte): sport, durate, target, intensita'.
    private const int Running = 1, Cycling = 2, Swimming = 5;
    private const int DurationTime = 0, DurationDistance = 1, DurationOpen = 5, DurationRepeat = 6;
    private const int TargetSpeed = 0, TargetHeartRate = 1, TargetOpen = 2, TargetPower = 4;

    private static string Run(string nodes) => $$"""{"schemaVersion":1,"sport":"run","nodes":[{{nodes}}]}""";

    private static string Ride(string nodes) => $$"""{"schemaVersion":1,"sport":"ride","nodes":[{{nodes}}]}""";

    private static string Swim(string nodes) => $$"""{"schemaVersion":1,"sport":"swim","nodes":[{{nodes}}]}""";

    private static string TimeStep(int seconds, string? extra = null, string kind = "work") =>
        $$"""{"type":"step","kind":"{{kind}}","duration":{"kind":"time","value":{{seconds}}}{{(extra is null ? "" : "," + extra)}}}""";

    private static string Abs(string unit, double min, double max) =>
        string.Create(CultureInfo.InvariantCulture, $"\"absolute\":{{\"unit\":\"{unit}\",\"min\":{min},\"max\":{max}}}");

    private static string RelZone(string metric, int zone) => $"\"relative\":{{\"metric\":\"{metric}\",\"zone\":{zone}}}";

    private static string RelPercent(string metric, int percent) => $"\"relative\":{{\"metric\":\"{metric}\",\"percentMin\":{percent},\"percentMax\":{percent}}}";

    // ---------- struttura del file ----------

    [Fact]
    public void FileId_IsAWorkoutFile_WithGenericThirdPartyIdentity_AndTheInjectedCreationTime()
    {
        var fit = FitSamples.Decode(Run(TimeStep(60)));

        Assert.Equal(5, fit.FileType);                 // file di tipo workout
        Assert.Equal(255, fit.Manufacturer);           // Manufacturer.Development: nessun costruttore reale
        Assert.Equal(0, fit.Product);
        Assert.Null(fit.Serial);                       // nessun numero di serie
        Assert.Equal<System.DateTime?>(FitSamples.Created.UtcDateTime, fit.TimeCreated);
        Assert.Equal(0, fit.SubSport);                 // generico
        Assert.Equal(0, fit.OtherMessages);            // solo FileId, Workout e WorkoutStep
    }

    [Fact]
    public void Ac001_ARunWithARepeat_HasTheStepsAndTheRepeatStepWithIndexAndCount()
    {
        var json = Run(
            TimeStep(600, Abs("m/s", 3.0, 3.0), "warmup") + ","
            + """{"type":"repeat","repetitions":5,"children":[""" + TimeStep(180, RelZone("run_pace", 4)) + "," + TimeStep(120, Abs("m/s", 2.0, 3.0), "recovery") + "]},"
            + TimeStep(600, Abs("m/s", 3.0, 3.0), "cooldown"));

        var fit = FitSamples.Decode(json);

        Assert.Equal(Running, fit.Sport);
        Assert.Equal(5, fit.NumValidSteps);
        Assert.Equal([0, 1, 2, 3, 4], fit.Steps.Select(s => s.Index));
        // 0 riscaldamento: 600 s = 600000 ms, velocita' 3,0 m/s = 3000
        Assert.Equal((DurationTime, 600_000u, TargetSpeed, 3000u, 3000u), (fit.Steps[0].DurationType!.Value, fit.Steps[0].DurationValue!.Value, fit.Steps[0].TargetType!.Value, fit.Steps[0].CustomLow!.Value, fit.Steps[0].CustomHigh!.Value));
        Assert.Equal(2, fit.Steps[0].Intensity);       // warmup
        // 1 lavoro: zona 4 di ritmo = 250-200 s/km = 4,0-5,0 m/s
        Assert.Equal((180_000u, 4000u, 5000u), (fit.Steps[1].DurationValue!.Value, fit.Steps[1].CustomLow!.Value, fit.Steps[1].CustomHigh!.Value));
        Assert.Equal(0, fit.Steps[1].Intensity);       // active
        // 2 recupero 2,0-3,0 m/s
        Assert.Equal((120_000u, 2000u, 3000u), (fit.Steps[2].DurationValue!.Value, fit.Steps[2].CustomLow!.Value, fit.Steps[2].CustomHigh!.Value));
        Assert.Equal(4, fit.Steps[2].Intensity);       // recovery
        // 3 ripetizione: torna al passo 1, 5 volte
        Assert.Equal((DurationRepeat, 1u, 5u), (fit.Steps[3].DurationType!.Value, fit.Steps[3].DurationValue!.Value, fit.Steps[3].TargetValue!.Value));
        Assert.Equal(TargetOpen, fit.Steps[3].TargetType);   // il passo di ripetizione ha target open (doc Garmin, "Repeat steps")
        // 4 defaticamento
        Assert.Equal(3, fit.Steps[4].Intensity);       // cooldown
        Assert.Equal(600_000u, fit.Steps[4].DurationValue);
    }

    [Fact]
    public void NestedRepeats_PointToTheirOwnFirstStep()
    {
        // 0 a | [ 1 b | [ 2 c, 3 d ] x4 -> 4 | 5 e ] x3 -> 6 | 7 f
        var json = Run(
            TimeStep(10) + ","
            + """{"type":"repeat","repetitions":3,"children":[""" + TimeStep(20) + ","
            + """{"type":"repeat","repetitions":4,"children":[""" + TimeStep(30) + "," + TimeStep(40) + "]},"
            + TimeStep(50) + "]},"
            + TimeStep(60));

        var fit = FitSamples.Decode(json);

        Assert.Equal(8, fit.Steps.Count);
        Assert.Equal(8, fit.NumValidSteps);
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7], fit.Steps.Select(s => s.Index));
        Assert.Equal([10_000u, 20_000u, 30_000u, 40_000u], fit.Steps.Take(4).Select(s => s.DurationValue!.Value));
        Assert.Equal((DurationRepeat, 2u, 4u), (fit.Steps[4].DurationType!.Value, fit.Steps[4].DurationValue!.Value, fit.Steps[4].TargetValue!.Value));   // interno: dal passo 2, 4 volte
        Assert.Equal(TargetOpen, fit.Steps[4].TargetType);   // il passo di ripetizione ha target open (doc Garmin, "Repeat steps")
        Assert.Equal(50_000u, fit.Steps[5].DurationValue);
        Assert.Equal((DurationRepeat, 1u, 3u), (fit.Steps[6].DurationType!.Value, fit.Steps[6].DurationValue!.Value, fit.Steps[6].TargetValue!.Value));   // esterno: dal passo 1, 3 volte
        Assert.Equal(TargetOpen, fit.Steps[6].TargetType);   // il passo di ripetizione ha target open (doc Garmin, "Repeat steps")
        Assert.Equal(60_000u, fit.Steps[7].DurationValue);
    }

    [Fact]
    public void ABlockWhoseOnlyChildIsARepeat_StillPointsToTheFirstRealStep()
    {
        // [ [ a ] x3 ] x2 -> 0 a, 1 repeat(0,3), 2 repeat(0,2)
        var json = Run("""{"type":"repeat","repetitions":2,"children":[{"type":"repeat","repetitions":3,"children":[""" + TimeStep(30) + "]}]}");

        var fit = FitSamples.Decode(json);

        Assert.Equal(3, fit.Steps.Count);
        Assert.Equal((DurationRepeat, 0u, 3u), (fit.Steps[1].DurationType!.Value, fit.Steps[1].DurationValue!.Value, fit.Steps[1].TargetValue!.Value));
        Assert.Equal(TargetOpen, fit.Steps[1].TargetType);   // il passo di ripetizione ha target open (doc Garmin, "Repeat steps")
        Assert.Equal((DurationRepeat, 0u, 2u), (fit.Steps[2].DurationType!.Value, fit.Steps[2].DurationValue!.Value, fit.Steps[2].TargetValue!.Value));
        Assert.Equal(TargetOpen, fit.Steps[2].TargetType);   // il passo di ripetizione ha target open (doc Garmin, "Repeat steps")
    }

    // ---------- durate ----------

    [Fact]
    public void Durations_AreTimeInMilliseconds_DistanceInCentimeters_Open_WithoutValue()
    {
        var json = Run(
            TimeStep(90) + ","
            + """{"type":"step","kind":"work","duration":{"kind":"distance","value":1234.5}},"""
            + """{"type":"step","kind":"cooldown","duration":{"kind":"open"}}""");

        var fit = FitSamples.Decode(json);

        Assert.Equal((DurationTime, 90_000u), (fit.Steps[0].DurationType!.Value, fit.Steps[0].DurationValue!.Value));
        Assert.Equal((DurationDistance, 123_450u), (fit.Steps[1].DurationType!.Value, fit.Steps[1].DurationValue!.Value));
        Assert.Equal(DurationOpen, fit.Steps[2].DurationType);
        Assert.Null(fit.Steps[2].DurationValue);
    }

    // ---------- target ----------

    [Fact]
    public void AbsolutePowerTargets_AreWattsPlus1000()
    {
        var fit = FitSamples.Decode(Ride(TimeStep(600, Abs("watt", 200, 210))));

        Assert.Equal(Cycling, fit.Sport);
        Assert.Equal((TargetPower, 1200u, 1210u), (fit.Steps[0].TargetType!.Value, fit.Steps[0].CustomLow!.Value, fit.Steps[0].CustomHigh!.Value));
    }

    [Fact]
    public void Ac019_ARelativePowerTarget_IsResolvedWithTheCurrentFtp_AsAbsoluteWatts()
    {
        // 95% di 250 W = 237,5 W -> arrotondato a 238 W (+1000); zona 2 = 150-200 W
        var json = Ride(
            TimeStep(600, RelZone("power", 2), "warmup") + ","
            + TimeStep(1200, RelPercent("power", 95)));

        var fit = FitSamples.Decode(json);

        Assert.Equal((TargetPower, 1150u, 1200u), (fit.Steps[0].TargetType!.Value, fit.Steps[0].CustomLow!.Value, fit.Steps[0].CustomHigh!.Value));
        Assert.Equal((TargetPower, 1238u, 1238u), (fit.Steps[1].TargetType!.Value, fit.Steps[1].CustomLow!.Value, fit.Steps[1].CustomHigh!.Value));
    }

    [Fact]
    public void HeartRateTargets_AreBpmPlus100_AbsoluteAndRelative()
    {
        // assoluto 140-150 bpm; relativo 80% della FC massima 190 = 152 bpm
        var json = Run(
            TimeStep(300, Abs("bpm", 140, 150)) + ","
            + TimeStep(300, RelPercent("hr", 80)));

        var fit = FitSamples.Decode(json);

        Assert.Equal((TargetHeartRate, 240u, 250u), (fit.Steps[0].TargetType!.Value, fit.Steps[0].CustomLow!.Value, fit.Steps[0].CustomHigh!.Value));
        Assert.Equal((TargetHeartRate, 252u, 252u), (fit.Steps[1].TargetType!.Value, fit.Steps[1].CustomLow!.Value, fit.Steps[1].CustomHigh!.Value));
    }

    [Fact]
    public void PaceTargets_AreSpeedInMetersPerSecondTimes1000_WithTheSlowerPaceAsTheLowSpeed()
    {
        // corsa 300-270 s/km (min 270, max 300): 3,333 e 3,704 m/s; nuoto 92-85 s/100 m: 1,087 e 1,176 m/s
        var run = FitSamples.Decode(Run(TimeStep(600, Abs("s/km", 270, 300))));
        var swim = FitSamples.Decode(Swim(TimeStep(600, Abs("s/100m", 85, 92))));

        Assert.Equal((TargetSpeed, 3333u, 3704u), (run.Steps[0].TargetType!.Value, run.Steps[0].CustomLow!.Value, run.Steps[0].CustomHigh!.Value));
        Assert.Equal(Swimming, swim.Sport);
        Assert.Equal((TargetSpeed, 1087u, 1176u), (swim.Steps[0].TargetType!.Value, swim.Steps[0].CustomLow!.Value, swim.Steps[0].CustomHigh!.Value));
    }

    [Fact]
    public void ASingleValueTarget_HasEqualLowAndHigh()
    {
        var fit = FitSamples.Decode(Run(TimeStep(60, Abs("m/s", 3.5, 3.5))));

        Assert.Equal((3500u, 3500u), (fit.Steps[0].CustomLow!.Value, fit.Steps[0].CustomHigh!.Value));
    }

    // ---------- step non risolti ----------

    [Fact]
    public void AnUnresolvedStep_HasAnOpenTarget_AndTheWarningCodes()
    {
        var file = FitSamples.Export(
            Run(TimeStep(600, RelPercent("run_pace", 90)) + "," + TimeStep(60, Abs("m/s", 3, 3))),
            thresholds: AthleteThresholds.Empty, zones: AthleteZones.Empty);

        var fit = FitDecoder.Decode(file.Content);

        Assert.Equal(TargetOpen, fit.Steps[0].TargetType);
        Assert.Null(fit.Steps[0].CustomLow);
        Assert.Null(fit.Steps[0].CustomHigh);
        Assert.Equal(TargetSpeed, fit.Steps[1].TargetType);   // lo step assoluto resta con il suo target
        Assert.Equal(["thresholds-missing", "unresolved-target"], file.Warnings.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AZoneWithAnOpenBound_IsExportedWithoutTarget_AndSignalled_WithoutThresholdsMissing()
    {
        var file = FitSamples.Export(Ride(TimeStep(600, RelZone("power", 7))));

        var fit = FitDecoder.Decode(file.Content);

        Assert.Equal(TargetOpen, fit.Steps[0].TargetType);
        Assert.Equal(["unresolved-target"], file.Warnings);
    }

    [Fact]
    public void AStepWithoutAnyTarget_IsOpenAndNotAWarning()
    {
        var file = FitSamples.Export(Run(TimeStep(600)));

        Assert.Equal(TargetOpen, FitDecoder.Decode(file.Content).Steps[0].TargetType);
        Assert.Empty(file.Warnings);
    }

    [Fact]
    public void AFullyResolvedWorkout_HasNoWarnings()
    {
        Assert.Empty(FitSamples.Export(Ride(TimeStep(600, Abs("watt", 200, 210)))).Warnings);
    }

    // ---------- note e nomi ----------

    [Fact]
    public void StepLabel_BecomesTheSanitisedNotes_WithinTheByteLimit()
    {
        var label = "Spingi\r\nforte\t\u0007 è" + new string('x', 100);
        var json = Run(TimeStep(60, "\"label\":" + System.Text.Json.JsonSerializer.Serialize(label)));

        var fit = FitSamples.Decode(json);

        var notes = fit.Steps[0].Notes!;
        Assert.StartsWith("Spingi forte èx", notes, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(notes) <= FitWorkoutWriter.MaxNotesBytes);
        Assert.DoesNotContain(notes, char.IsControl);
    }

    [Fact]
    public void NotesOfDifferentLengths_InOneFile_AreEncodedExactly_ShortAfterLongAndViceVersa()
    {
        var notes = new[] { "lunga lunga lunga lunga lunga lunga", "b", "", "una nota media", "c", new string('z', 80), "ok" };
        var steps = string.Join(",", notes.Select(n => TimeStep(60, n.Length == 0 ? null : "\"label\":\"" + n + "\"")));

        var fit = FitSamples.Decode(Run(steps));

        Assert.Equal(7, fit.Steps.Count);
        Assert.Equal(["lunga lunga lunga lunga lunga lunga", "b", null, "una nota media", "c", new string('z', FitWorkoutWriter.MaxNotesBytes), "ok"],
            fit.Steps.Select(s => string.IsNullOrEmpty(s.Notes) ? null : s.Notes));
        Assert.All(fit.Steps, s => Assert.Equal(60_000u, s.DurationValue));
    }

    [Fact]
    public void TheWorkoutName_IsSanitised_AndTruncatedOnACharacterBoundary()
    {
        // 7 x "e grave" (2 byte) = 14 byte; l'ottavo supererebbe 15
        var fit = FitSamples.Decode(Run(TimeStep(60)), name: "èèèèèèèèèè");

        Assert.Equal("èèèèèèè", fit.WorkoutName);
    }

    [Theory]
    [InlineData("aaaaaaaaaaaaa\U0001F600", "aaaaaaaaaaaaa")]                  // 13 + 4 byte > 15: la coppia di surrogate non si spezza
    [InlineData("aaaaaaaaaaaa\U0001F600", "aaaaaaaaaaaa")]                     // 12 + 4 = 16 > 15: l'emoji non entra
    [InlineData("aaaaaaaaaaa\U0001F600", "aaaaaaaaaaa\U0001F600")]              // 11 + 4 = 15: entra
    [InlineData("日本語のタイトル", "日本語のタ")]   // 3 byte per carattere: 5 caratteri = 15 byte
    [InlineData("  a\r\n\tb\0c  ", "a b c")]
    [InlineData("", "")]
    [InlineData("   \t ", "")]
    public void SanitizeText_RemovesControlCharacters_CollapsesSpaces_AndNeverBreaksUtf8(string input, string expected)
    {
        var result = FitWorkoutWriter.SanitizeText(input, FitWorkoutWriter.MaxNameBytes);

        Assert.Equal(expected, result);
        Assert.True(Encoding.UTF8.GetByteCount(result) <= FitWorkoutWriter.MaxNameBytes);
        Assert.DoesNotContain('�', result);
        var strict = new UTF8Encoding(false, true);
        Assert.Equal(result, strict.GetString(strict.GetBytes(result)));   // UTF-8 valido, nessuna surrogata spaiata
    }

    [Fact]
    public void AnEmptyOrHostileName_FallsBackToAGenericName()
    {
        Assert.Equal("Allenamento", FitSamples.Decode(Run(TimeStep(60)), name: "").WorkoutName);
        Assert.Equal("Allenamento", FitSamples.Decode(Run(TimeStep(60)), name: " \r\n\t ").WorkoutName);
    }

    // ---------- limiti ----------

    [Fact]
    public void TheMaximumNumberOfSteps_Passes_OneMoreIsRejectedWithAStableCode()
    {
        static (string Json, int Count) Steps(int steps, bool withRepeat)
        {
            var nodes = Enumerable.Range(0, steps).Select(_ => TimeStep(10));
            var text = string.Join(",", nodes);
            if (withRepeat)
            {
                text += """,{"type":"repeat","repetitions":2,"children":[""" + TimeStep(10) + "]}";
            }

            return (Run(text), steps + (withRepeat ? 2 : 0));
        }

        var ok = FitSamples.Export(Steps(FitWorkoutWriter.MaxSteps, false).Json);
        Assert.Equal(FitWorkoutWriter.MaxSteps, FitDecoder.Decode(ok.Content).Steps.Count);

        // 248 passi + 1 passo figlio + 1 ripetizione = 250: passa; con un passo in piu' (251) no
        Assert.Equal(FitWorkoutWriter.MaxSteps, FitDecoder.Decode(FitSamples.Export(Steps(FitWorkoutWriter.MaxSteps - 2, true).Json).Content).Steps.Count);
        var tooMany = Assert.Throws<FitExportException>(() => FitSamples.Export(Steps(FitWorkoutWriter.MaxSteps - 1, true).Json));
        Assert.Equal("too-many-steps", tooMany.Code);
        Assert.Equal("too-many-steps", Assert.Throws<FitExportException>(() => FitSamples.Export(Steps(FitWorkoutWriter.MaxSteps + 1, false).Json)).Code);
    }

    // ---------- determinismo e integrita' ----------

    [Fact]
    public void TheSameInput_GivesTheSameBytes_AndOnlyTheCreationTimeChangesTheFile()
    {
        var json = Run(TimeStep(600, Abs("m/s", 3, 3)) + """,{"type":"repeat","repetitions":3,"children":[""" + TimeStep(60) + "]}");

        var a = FitSamples.Export(json).Content;
        var b = FitSamples.Export(json).Content;
        var later = FitSamples.Export(json, created: FitSamples.Created.AddDays(1)).Content;

        Assert.Equal(a, b);
        Assert.NotEqual(a, later);
        var (da, dl) = (FitDecoder.Decode(a), FitDecoder.Decode(later));
        Assert.Equal(da with { TimeCreated = null }, dl with { TimeCreated = null }, new DecodedFitComparer());
        Assert.NotEqual<System.DateTime?>(da.TimeCreated, dl.TimeCreated);
    }

    /// <summary>
    /// L'SDK Garmin 21.221.0 altera il suo profilo STATICO quando un messaggio ha meno campi della definizione gia' scritta (<c>Mesg.Write</c> riusa e riempie il
    /// <c>Field</c> condiviso): senza la difesa del writer i byte dipendono dalle esportazioni precedenti e due esportazioni insieme toccano lo stesso stato.
    /// </summary>
    [Fact]
    public void TheOutput_DoesNotDependOnTheHistoryOfPreviousExports_AndTheSdkProfileStaysClean()
    {
        var plain = Run(TimeStep(60));
        var rich = Run(
            TimeStep(600, Abs("m/s", 3, 3) + ",\"label\":\"una nota abbastanza lunga\"") + ","
            + """{"type":"repeat","repetitions":3,"children":[""" + TimeStep(60, Abs("watt", 100, 120)) + "," + TimeStep(30) + "]}");

        var first = FitSamples.Export(plain).Content;
        var firstRich = FitSamples.Export(rich).Content;
        for (var i = 0; i < 3; i++)
        {
            FitSamples.Export(rich);
            FitSamples.Export(plain);
        }

        Assert.Equal(first, FitSamples.Export(plain).Content);
        Assert.Equal(firstRich, FitSamples.Export(rich).Content);
        Assert.Empty(new WorkoutStepMesg().Fields);   // nessun campo "ereditato" dal profilo statico
        Assert.Empty(new WorkoutMesg().Fields);
        Assert.Empty(new FileIdMesg().Fields);
    }

    [Fact]
    public void ConcurrentExports_GiveTheSameBytesAsSequentialOnes()
    {
        var documents = new[]
        {
            Run(TimeStep(60)),
            Ride(TimeStep(600, Abs("watt", 200, 210) + ",\"label\":\"nota\"")),
            Run(TimeStep(10) + """,{"type":"repeat","repetitions":4,"children":[""" + TimeStep(20, Abs("bpm", 140, 150)) + "," + TimeStep(30) + "]}"),
            Swim("""{"type":"step","kind":"work","duration":{"kind":"distance","value":100}}"""),
        };
        var expected = documents.Select(d => FitSamples.Export(d).Content).ToArray();
        var mismatches = 0;

        Parallel.For(0, 400, new ParallelOptions { MaxDegreeOfParallelism = 16 }, i =>
        {
            if (!FitSamples.Export(documents[i % documents.Length]).Content.AsSpan().SequenceEqual(expected[i % documents.Length]))
            {
                Interlocked.Increment(ref mismatches);
            }
        });

        Assert.Equal(0, mismatches);
    }

    [Fact]
    public void ACorruptedFile_IsRejectedByTheTestDecoder()
    {
        var content = FitSamples.Export(Run(TimeStep(60))).Content;
        Assert.NotNull(FitDecoder.Decode(content));

        var flipped = (byte[])content.Clone();
        flipped[content.Length / 2] ^= 0xFF;
        Assert.ThrowsAny<Exception>(() => FitDecoder.Decode(flipped));

        var truncated = content[..^3];
        Assert.ThrowsAny<Exception>(() => FitDecoder.Decode(truncated));
    }

    [Fact]
    public void TheFileCarriesNoTextBeyondTheSanitisedNameAndNotes()
    {
        var content = FitSamples.Export(Run(TimeStep(60, "\"label\":\"nota\"")), name: "Mio").Content;

        var text = Encoding.Latin1.GetString(content);
        Assert.Contains("Mio", text, StringComparison.Ordinal);
        Assert.Contains("nota", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Test", text, StringComparison.Ordinal);
    }

    /// <summary>Uguaglianza per valore dei passi (i record contengono una lista).</summary>
    private sealed class DecodedFitComparer : IEqualityComparer<DecodedFit>
    {
        public bool Equals(DecodedFit? x, DecodedFit? y) =>
            x is not null && y is not null
            && (x.FileType, x.Manufacturer, x.Product, x.Serial, x.Sport, x.SubSport, x.NumValidSteps, x.WorkoutName, x.OtherMessages)
               == (y.FileType, y.Manufacturer, y.Product, y.Serial, y.Sport, y.SubSport, y.NumValidSteps, y.WorkoutName, y.OtherMessages)
            && x.Steps.SequenceEqual(y.Steps);

        public int GetHashCode(DecodedFit obj) => obj.Steps.Count;
    }
}
