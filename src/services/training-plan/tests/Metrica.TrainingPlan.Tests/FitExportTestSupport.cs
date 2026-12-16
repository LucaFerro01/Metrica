using Dynastream.Fit;
using Metrica.TrainingPlan.Core;

namespace Metrica.TrainingPlan.Tests;

/// <summary>Un passo di workout riletto dal decoder dell'SDK, con i valori GREZZI scritti nel file.</summary>
internal sealed record DecodedStep(
    int Index,
    int? DurationType,
    uint? DurationValue,
    int? TargetType,
    uint? TargetValue,
    uint? CustomLow,
    uint? CustomHigh,
    int? Intensity,
    string? Notes);

/// <summary>Il file riletto dal decoder dell'SDK (non dal nostro codice): FileId, Workout e passi.</summary>
internal sealed record DecodedFit(
    int? FileType,
    int? Manufacturer,
    int? Product,
    long? Serial,
    System.DateTime? TimeCreated,
    int? Sport,
    int? SubSport,
    int? NumValidSteps,
    string? WorkoutName,
    IReadOnlyList<DecodedStep> Steps,
    int OtherMessages);

/// <summary>
/// Rilettura con il decoder del SDK Garmin (intestazione, CRC con <c>CheckIntegrity</c>, lettura completa dei messaggi). Un file malformato per il
/// decoder fa FALLIRE il test: ogni asserzione di contenuto passa da qui.
/// </summary>
internal static class FitDecoder
{
    private static readonly System.Text.UTF8Encoding Strict = new(false, true);

    /// <summary>Testo FIT (UTF-8 con terminatore NUL): UTF-8 non valido fa fallire il test.</summary>
    private static string? Text(byte[]? bytes) => bytes is null ? null : Strict.GetString(bytes).TrimEnd('\0');

    public static DecodedFit Decode(byte[] content)
    {
        Assert.NotEmpty(content);
        var decode = new Decode();
        Assert.True(decode.IsFIT(new MemoryStream(content)), "il file non ha un'intestazione FIT valida");
        Assert.True(decode.CheckIntegrity(new MemoryStream(content)), "il CRC (intestazione o file) non e' corretto");

        // Intestazione a 14 byte con CRC, protocollo 2.0, ".FIT", dimensione dei dati coerente con la lunghezza del file.
        Assert.Equal(14, content[0]);
        Assert.Equal(".FIT", System.Text.Encoding.ASCII.GetString(content, 8, 4));
        Assert.Equal(content.Length - 14 - 2, (int)BitConverter.ToUInt32(content, 4));

        int? fileType = null, manufacturer = null, product = null, numValid = null, sport = null, subSport = null;
        long? serial = null;
        System.DateTime? created = null;
        string? name = null;
        var steps = new List<DecodedStep>();
        var other = 0;
        var fileIds = 0;
        var workouts = 0;

        decode.MesgEvent += (_, e) =>
        {
            switch (e.mesg.Num)
            {
                case MesgNum.FileId:
                    fileIds++;
                    var id = new FileIdMesg(e.mesg);
                    fileType = (int?)(byte?)id.GetFieldValue(0);
                    manufacturer = id.GetManufacturer();
                    product = id.GetProduct();
                    serial = id.GetSerialNumber();
                    created = id.GetTimeCreated()?.GetDateTime();
                    break;
                case MesgNum.Workout:
                    workouts++;
                    var workout = new WorkoutMesg(e.mesg);
                    sport = (int?)workout.GetSport();
                    subSport = (int?)workout.GetSubSport();
                    numValid = workout.GetNumValidSteps();
                    name = workout.HasField(WorkoutMesg.FieldDefNum.WktName) ? Text(workout.GetWktName()) : null;
                    break;
                case MesgNum.WorkoutStep:
                    var step = new WorkoutStepMesg(e.mesg);
                    steps.Add(new DecodedStep(
                        step.GetMessageIndex() ?? -1,
                        (int?)step.GetDurationType(),
                        step.GetDurationValue(),
                        (int?)step.GetTargetType(),
                        step.GetTargetValue(),
                        step.GetCustomTargetValueLow(),
                        step.GetCustomTargetValueHigh(),
                        (int?)step.GetIntensity(),
                        step.HasField(WorkoutStepMesg.FieldDefNum.Notes) ? Text(step.GetNotes()) : null));
                    break;
                default:
                    other++;
                    break;
            }
        };

        Assert.True(decode.Read(new MemoryStream(content)), "il decoder non ha letto il file fino in fondo");
        Assert.Equal(1, fileIds);
        Assert.Equal(1, workouts);
        return new DecodedFit(fileType, manufacturer, product, serial, created, sport, subSport, numValid, name, steps, other);
    }
}

/// <summary>Costruzione di file con il writer a partire da documenti JSON e soglie sintetiche.</summary>
internal static class FitSamples
{
    public static readonly DateTimeOffset Created = new(2026, 9, 15, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Soglie sintetiche come in <see cref="SyntheticAnalytics"/>: FTP 250 W, corsa 4,0 m/s, CSS 1,0 m/s, FC max 190.</summary>
    public static readonly AthleteThresholds Full = new(FtpWatts: 250, RunThresholdSpeedMetersPerSecond: 4.0, CssMetersPerSecond: 1.0, HrMax: 190, HrRest: 50);

    /// <summary>Zona 4 di ritmo di corsa 250-200 s/km (5,0-4,0 m/s), potenza zona 2 150-200 W, zona 7 senza limite superiore, nuoto zona 2 120-110 s/100 m.</summary>
    public static readonly AthleteZones Zones = AthleteZones.Of(
        (ZoneMetric.RunPace, new ZoneSetInput(TargetUnit.SecondsPerKm, [new ZoneBand(4, 250, 200)])),
        (ZoneMetric.Power, new ZoneSetInput(TargetUnit.Watt, [new ZoneBand(2, 150, 200), new ZoneBand(7, 300, null)])),
        (ZoneMetric.SwimPace, new ZoneSetInput(TargetUnit.SecondsPer100m, [new ZoneBand(2, 120, 110)])));

    public static WorkoutDocument Document(string json) => WorkoutDocumentJson.Deserialize(json);

    /// <summary>Il primo segmento di sport (o l'unico) del documento: nodi e risoluzione, come nel servizio.</summary>
    public static FitWorkoutFile Export(
        string documentJson, string name = "Test", int segment = 0, AthleteThresholds? thresholds = null, AthleteZones? zones = null, DateTimeOffset? created = null)
    {
        var document = Document(documentJson);
        var resolved = StepResolver.Resolve(document, thresholds ?? Full, zones ?? Zones);
        var (sport, nodes, resolvedSegment) = FitExport.Segment(document, resolved, document.Sport == WorkoutSport.Multisport ? segment : null)!.Value;
        return FitWorkoutWriter.Write(name, sport, nodes, resolvedSegment, created ?? Created);
    }

    public static DecodedFit Decode(string documentJson, string name = "Test", AthleteThresholds? thresholds = null, AthleteZones? zones = null) =>
        FitDecoder.Decode(Export(documentJson, name, 0, thresholds, zones).Content);
}
