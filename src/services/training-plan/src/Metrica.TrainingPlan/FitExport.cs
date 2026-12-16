using System.Globalization;
using System.Text.RegularExpressions;
using Metrica.TrainingPlan.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Metrica.TrainingPlan;

/// <summary>
/// Logica comune dell'esportazione FIT di template e voci del calendario (REQ-030, REQ-031; DEC-016): validazione di <c>segment</c>, risoluzione dei target con le
/// soglie CORRENTI dell'atleta (le stesse letture di <c>GET /templates/{id}</c>: <c>GetThresholdsAsync</c> e <c>GetZonesAsync</c> con il token del chiamante, DEC-001),
/// scrittura del file e intestazioni della risposta. Mai log: nessun dato del piano o dell'atleta esce da qui se non nel file e nelle intestazioni documentate.
/// </summary>
internal static partial class FitExport
{
    public const string WarningsHeader = "X-Metrica-Export-Warnings";

    /// <summary>Intero senza zeri iniziali e al piu' 4 cifre (i segmenti di un documento sono molto meno).</summary>
    [GeneratedRegex("^(0|[1-9][0-9]{0,3})$")]
    private static partial Regex SegmentIndex();

    /// <summary>
    /// Sport, nodi e step risolti del file richiesto: lo sport singolo ha un solo file (<paramref name="segmentIndex"/> ignorato); nel multisport
    /// <paramref name="segmentIndex"/> e' l'indice (da zero) tra i SOLI segmenti di sport, le transizioni non contano. <c>null</c> se fuori intervallo.
    /// </summary>
    public static (WorkoutSport Sport, IReadOnlyList<WorkoutNode> Nodes, ResolvedSegment Resolved)? Segment(
        WorkoutDocument document, ResolvedWorkout resolved, int? segmentIndex)
    {
        if (!IsMultisport(document))
        {
            return resolved.Segments.Count == 0 ? null : (document.Sport, document.Nodes ?? [], resolved.Segments[0]);
        }

        var seen = 0;
        for (var i = 0; i < document.Segments!.Count && i < resolved.Segments.Count; i++)
        {
            if (document.Segments[i] is SportSegment segment)
            {
                if (seen == segmentIndex)
                {
                    return (segment.Sport, segment.Nodes, resolved.Segments[i]);
                }

                seen++;
            }
        }

        return null;
    }

    /// <summary>Vero se almeno uno step ha un target relativo (zona o percentuale): solo allora servono soglie e zone di analytics.</summary>
    private static bool HasRelativeTargets(WorkoutDocument document) =>
        Any(document.Nodes) || (document.Segments?.OfType<SportSegment>().Any(s => Any(s.Nodes)) ?? false);

    private static bool Any(IReadOnlyList<WorkoutNode>? nodes) =>
        nodes?.Any(n => n is WorkoutStep { Relative: not null } || (n is RepeatBlock block && Any(block.Children))) ?? false;

    public static bool IsMultisport(WorkoutDocument document) => document.Segments is not null && document.Nodes is null;

    private static bool TryParseSegment(string? text, out int index)
    {
        index = 0;
        return text is not null && SegmentIndex().IsMatch(text) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out index);
    }

    private static int SportSegments(WorkoutDocument document) => document.Segments?.Count(s => s is SportSegment) ?? 0;

    /// <summary>Esporta il documento: <c>title</c> e' il nome dell'allenamento (template o voce), <c>version</c> la versione della risorsa per l'ETag.</summary>
    public static async Task<IResult> ExportAsync(
        WorkoutDocument document, string title, int version, HttpContext context, IAnalyticsGateway analytics, TimeProvider clock, CancellationToken ct)
    {
        // 1. segment: nessuna chiamata ad analytics per una richiesta sbagliata
        var present = context.Request.Query.TryGetValue("segment", out var values);
        int? index = null;
        var multisport = IsMultisport(document);
        if (!multisport)
        {
            if (present)
            {
                return FitExportProblems.SegmentNotApplicable();
            }
        }
        else
        {
            if (!present)
            {
                return FitExportProblems.SegmentRequired();
            }

            if (values.Count != 1 || !TryParseSegment(values[0], out var parsed) || parsed >= SportSegments(document))
            {
                return FitExportProblems.InvalidSegment();
            }

            index = parsed;
        }

        // 2. soglie e zone di OGGI, con il token dell'utente (come GET /templates/{id}); mai eccezioni: al piu' "non disponibile"
        // Senza target relativi il file non dipende dalle soglie: nessuna chiamata ad analytics.
        var needsAthlete = HasRelativeTargets(document);
        var thresholds = AnalyticsResult<AthleteThresholds>.Unavailable("not-needed");
        var zones = AnalyticsResult<AthleteZones>.Unavailable("not-needed");
        if (needsAthlete)
        {
            var thresholdsTask = analytics.GetThresholdsAsync(ct);
            var zonesTask = analytics.GetZonesAsync(ct);
            thresholds = await thresholdsTask;
            zones = await zonesTask;
        }

        var analyticsAvailable = !needsAthlete || (thresholds.Reason is null && zones.Reason is null);

        var resolved = StepResolver.Resolve(
            document,
            thresholds.IsAvailable ? thresholds.Value! : AthleteThresholds.Empty,
            zones.IsAvailable ? zones.Value! : AthleteZones.Empty);
        if (Segment(document, resolved, index) is not { } selected)
        {
            return FitExportProblems.InvalidSegment();
        }

        FitWorkoutFile file;
        try
        {
            file = FitWorkoutWriter.Write(title, selected.Sport, selected.Nodes, selected.Resolved, clock.GetUtcNow());
        }
        catch (FitExportException ex) when (ex.Code == FitExportErrorCodes.TooManySteps)
        {
            return FitExportProblems.TooManySteps();
        }

        var warnings = new SortedSet<string>(file.Warnings, StringComparer.Ordinal);
        if (!analyticsAvailable && warnings.Count > 0)
        {
            warnings.Add(FitExportWarnings.AnalyticsUnavailable);   // spiega perche' mancano soglie e zone
        }

        var headers = context.Response.Headers;
        headers.ContentDisposition = FitDownload.ContentDisposition(title, multisport ? $"-{index + 1}-{SportName(selected.Sport)}" : null);
        headers.CacheControl = "no-store";
        headers.XContentTypeOptions = "nosniff";
        headers.ETag = ApiETag.Of(version);
        if (warnings.Count > 0)
        {
            headers[WarningsHeader] = string.Join(',', warnings);   // solo codici
        }

        return Results.Bytes(file.Content, "application/octet-stream");
    }

    private static string SportName(WorkoutSport sport) => sport switch
    {
        WorkoutSport.Run => "run",
        WorkoutSport.Ride => "ride",
        WorkoutSport.Swim => "swim",
        _ => "sport",
    };
}
