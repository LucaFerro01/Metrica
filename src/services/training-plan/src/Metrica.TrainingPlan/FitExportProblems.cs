using Microsoft.AspNetCore.Http;

namespace Metrica.TrainingPlan;

/// <summary>Codici stabili degli errori dell'esportazione FIT (suffisso di <c>type</c>), oltre a quelli di <see cref="ApiErrorCodes"/>.</summary>
public static class FitExportErrorCodes
{
    /// <summary>400: un allenamento multisport si esporta un segmento alla volta e <c>segment</c> manca.</summary>
    public const string SegmentRequired = "segment-required";

    /// <summary>400: <c>segment</c> non e' un intero non negativo, e' ripetuto o non indica un segmento di sport.</summary>
    public const string InvalidSegment = "invalid-segment";

    /// <summary>400: <c>segment</c> e' stato dato per un allenamento a sport singolo.</summary>
    public const string SegmentNotApplicable = "segment-not-applicable";

    /// <summary>422: il file avrebbe piu' passi (ripetizioni comprese) di quelli ammessi.</summary>
    public const string TooManySteps = "too-many-steps";
}

/// <summary>Risposte di errore dell'esportazione FIT: testi fissi, mai un valore ricevuto o un identificativo.</summary>
internal static class FitExportProblems
{
    public static IResult SegmentRequired() =>
        Results.Problem(
            type: ApiProblems.TypeOf(FitExportErrorCodes.SegmentRequired),
            title: "Segmento richiesto",
            statusCode: StatusCodes.Status400BadRequest,
            detail: "Un allenamento multisport si esporta un file per segmento di sport: indicare 'segment' (indice da zero).");

    public static IResult InvalidSegment() =>
        Results.Problem(
            type: ApiProblems.TypeOf(FitExportErrorCodes.InvalidSegment),
            title: "Segmento non valido",
            statusCode: StatusCodes.Status400BadRequest,
            detail: "'segment' deve essere un intero da zero che indica un segmento di sport dell'allenamento (le transizioni non contano), indicato una sola volta.");

    public static IResult SegmentNotApplicable() =>
        Results.Problem(
            type: ApiProblems.TypeOf(FitExportErrorCodes.SegmentNotApplicable),
            title: "Segmento non applicabile",
            statusCode: StatusCodes.Status400BadRequest,
            detail: "'segment' si usa solo per gli allenamenti multisport.");

    public static IResult TooManySteps() =>
        Results.Problem(
            type: ApiProblems.TypeOf(FitExportErrorCodes.TooManySteps),
            title: "Troppi passi per un file FIT",
            statusCode: StatusCodes.Status422UnprocessableEntity,
            detail: "L'allenamento ha piu' passi (ripetizioni comprese) di quelli ammessi in un file FIT.",
            extensions: new Dictionary<string, object?> { ["maxSteps"] = FitWorkoutWriter.MaxSteps });
}
