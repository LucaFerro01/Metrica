using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using FormulaSex = Metrica.Analytics.Formulas.FormulaSex;
using Metrica.TrainingPlan.Core;

namespace Metrica.TrainingPlan;

/// <summary>Opzioni del client di analytics (sezione <c>Analytics</c>).</summary>
internal sealed class AnalyticsOptions
{
    public const string SectionName = "Analytics";

    /// <summary>Indirizzo interno di analytics (come il cluster del gateway).</summary>
    public string InternalAddress { get; set; } = "http://127.0.0.1:5084";

    /// <summary>Tempo massimo di una chiamata, in secondi (un solo tentativo, nessun ripetizione).</summary>
    public double TimeoutSeconds { get; set; } = 5;
}

/// <summary>
/// Validazione di <see cref="AnalyticsOptions"/> all'avvio (<c>ValidateOnStart</c>): <c>Analytics:InternalAddress</c> deve essere un indirizzo HTTP o HTTPS assoluto,
/// <c>Analytics:TimeoutSeconds</c> un numero finito maggiore di 0. I messaggi nominano la chiave e mai il valore.
/// </summary>
internal sealed class AnalyticsOptionsValidator : Microsoft.Extensions.Options.IValidateOptions<AnalyticsOptions>
{
    public Microsoft.Extensions.Options.ValidateOptionsResult Validate(string? name, AnalyticsOptions options)
    {
        var failures = new List<string>();
        if (!Uri.TryCreate(options.InternalAddress, UriKind.Absolute, out var address)
            || (address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps))
        {
            failures.Add($"{AnalyticsOptions.SectionName}:{nameof(AnalyticsOptions.InternalAddress)} deve essere un indirizzo HTTP o HTTPS assoluto.");
        }

        if (!double.IsFinite(options.TimeoutSeconds) || options.TimeoutSeconds <= 0)
        {
            failures.Add($"{AnalyticsOptions.SectionName}:{nameof(AnalyticsOptions.TimeoutSeconds)} deve essere un numero maggiore di 0.");
        }

        return failures.Count == 0 ? Microsoft.Extensions.Options.ValidateOptionsResult.Success : Microsoft.Extensions.Options.ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>
/// Client tipizzato di <c>analytics</c> (DEC-001): inoltra l'<c>Authorization</c> della richiesta in corso e nessun'altra intestazione,
/// un solo tentativo con timeout breve, mai eccezioni per problemi di HTTP/rete/JSON (<see cref="IAnalyticsGateway"/>).
/// </summary>
/// <remarks>
/// <b>Privacy.</b> Nei log solo operazione fissa, codice del motivo e conteggi; mai token, soglie, limiti delle zone, TSS, identificativi,
/// URL con query, corpi. Le eccezioni non si registrano (il messaggio puo' contenere indirizzi). Il logging standard di <c>HttpClient</c>
/// e' rimosso alla registrazione (<see cref="AnalyticsClientRegistration"/>). Il token non e' salvato: si legge a ogni chiamata.
/// </remarks>
internal sealed partial class AnalyticsClient(
    HttpClient http,
    IHttpContextAccessor accessor,
    TimeProvider clock,
    ILogger<AnalyticsClient> logger) : IAnalyticsGateway
{
    /// <summary>Massimo di id per chiamata di <c>GET /activities/load</c>.</summary>
    internal const int MaxIdsPerRequest = 100;

    /// <summary>Massimo di giorni (estremi inclusi) di <c>GET /summaries</c>.</summary>
    internal const int MaxSummaryDays = 1830;

    private const string ProblemTypePrefix = "urn:metrica:problem:";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [GeneratedRegex("^[a-z0-9-]{1,64}$")]
    private static partial Regex ProblemCode();

    /// <inheritdoc />
    public async Task<AnalyticsResult<AthleteThresholds>> GetThresholdsAsync(CancellationToken ct)
    {
        var read = await GetAsync<ProfileDto>("thresholds", "/profile", ct);
        return read.Map(MapThresholds);
    }

    /// <inheritdoc />
    public async Task<AnalyticsResult<AthleteZones>> GetZonesAsync(CancellationToken ct)
    {
        var read = await GetAsync<ZonesDto>("zones", "/zones", ct);
        return read.Map(MapZones);
    }

    /// <inheritdoc />
    public async Task<AnalyticsResult<IReadOnlyDictionary<Guid, ActivityLoad>>> GetActivityLoadAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var distinct = ids.Distinct().ToList();
        if (distinct.Count == 0)
        {
            return AnalyticsResult<IReadOnlyDictionary<Guid, ActivityLoad>>.Available(new Dictionary<Guid, ActivityLoad>());
        }

        var requested = distinct.ToHashSet();
        var loads = new Dictionary<Guid, ActivityLoad>();
        var chunks = 0;
        foreach (var chunk in distinct.Chunk(MaxIdsPerRequest))
        {
            chunks++;
            // Id in forma canonica minuscola, separati da ',' senza spazi (contratto di analytics).
            var query = "ids=" + string.Join(',', chunk.Select(id => id.ToString("D", CultureInfo.InvariantCulture)));
            var read = await GetAsync<List<ActivityLoadDto>>("activity-load", "/activities/load?" + query, ct);
            if (read.Reason is { } reason)
            {
                return AnalyticsResult<IReadOnlyDictionary<Guid, ActivityLoad>>.Unavailable(reason);
            }

            foreach (var entry in read.Value!)
            {
                if (entry is { ActivityId: { } id, Tss: { } tss, Method: { } method }
                    && double.IsFinite(tss)
                    && requested.Contains(id))
                {
                    loads[id] = new ActivityLoad(tss, method);
                }
            }
        }

        LogLoadRead(chunks, distinct.Count, loads.Count);
        return AnalyticsResult<IReadOnlyDictionary<Guid, ActivityLoad>>.Available(loads);
    }

    /// <inheritdoc />
    public async Task<AnalyticsResult<IReadOnlyList<WeeklySummary>>> GetWeeklySummariesAsync(DateOnly from, DateOnly to, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        if (to > today)
        {
            to = today;
        }

        if (from > to)
        {
            return AnalyticsResult<IReadOnlyList<WeeklySummary>>.Available([]);
        }

        if (to.DayNumber - from.DayNumber + 1 > MaxSummaryDays)
        {
            LogUnavailable("summaries", AnalyticsReasons.BadRequest);
            return AnalyticsResult<IReadOnlyList<WeeklySummary>>.Unavailable(AnalyticsReasons.BadRequest);
        }

        var path = string.Create(CultureInfo.InvariantCulture, $"/summaries?period=week&from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}");
        var read = await GetAsync<SummariesDto>("summaries", path, ct);
        return read.Map(MapSummaries);
    }

    // ------------------------------------------------------------------ Trasporto

    private async Task<AnalyticsResult<T>> GetAsync<T>(string operation, string pathAndQuery, CancellationToken ct)
        where T : class
    {
        var token = ForwardedAuthorization();
        if (token is null)
        {
            LogUnavailable(operation, AnalyticsReasons.NoToken);
            return AnalyticsResult<T>.Unavailable(AnalyticsReasons.NoToken);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, pathAndQuery);
        request.Headers.Authorization = token;   // l'unica intestazione inoltrata
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                var reason = ReasonFor(response.StatusCode);
                if (reason == AnalyticsReasons.BadRequest)
                {
                    LogBadRequest(operation, await ReadProblemCodeAsync(response, ct));
                }

                LogUnavailable(operation, reason);
                return AnalyticsResult<T>.Unavailable(reason);
            }

            try
            {
                await using var body = await response.Content.ReadAsStreamAsync(ct);
                var value = await JsonSerializer.DeserializeAsync<T>(body, Json, ct);
                if (value is not null)
                {
                    return AnalyticsResult<T>.Available(value);
                }
            }
            catch (JsonException)
            {
            }

            LogUnavailable(operation, AnalyticsReasons.InvalidResponse);
            return AnalyticsResult<T>.Unavailable(AnalyticsReasons.InvalidResponse);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;   // annullamento del chiamante: non e' un problema di analytics
        }
        catch (OperationCanceledException)
        {
            LogUnavailable(operation, AnalyticsReasons.Timeout);
            return AnalyticsResult<T>.Unavailable(AnalyticsReasons.Timeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            LogUnavailable(operation, AnalyticsReasons.Network);
            return AnalyticsResult<T>.Unavailable(AnalyticsReasons.Network);
        }
    }

    /// <summary>L'unico <c>Authorization</c> della richiesta in corso, o <c>null</c> se manca, e' ripetuto o non e' ben formato.</summary>
    private AuthenticationHeaderValue? ForwardedAuthorization()
    {
        var values = accessor.HttpContext?.Request.Headers.Authorization;
        if (values is not { Count: 1 } || !AuthenticationHeaderValue.TryParse(values.Value[0], out var parsed))
        {
            return null;
        }

        return parsed;
    }

    private static string ReasonFor(HttpStatusCode status) => (int)status switch
    {
        401 or 403 => AnalyticsReasons.Unauthorized,
        404 => AnalyticsReasons.NotFound,
        >= 500 => AnalyticsReasons.ServerError,
        >= 400 => AnalyticsReasons.BadRequest,
        _ => AnalyticsReasons.InvalidResponse,   // 3xx (i reindirizzamenti non si seguono) e simili
    };

    /// <summary>Il solo codice del tipo del problema (<c>urn:metrica:problem:&lt;codice&gt;</c>), se ben formato; altrimenti <c>unknown</c>. Mai il resto del corpo.</summary>
    private static async Task<string> ReadProblemCodeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            using var document = await JsonDocument.ParseAsync(body, cancellationToken: ct);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String
                && type.GetString() is { } text
                && text.StartsWith(ProblemTypePrefix, StringComparison.Ordinal)
                && ProblemCode().IsMatch(text[ProblemTypePrefix.Length..]))
            {
                return text[ProblemTypePrefix.Length..];
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException)
        {
        }

        return "unknown";
    }

    // ------------------------------------------------------------------ Mappatura

    private static AthleteThresholds MapThresholds(ProfileDto profile)
    {
        var thresholds = AthleteThresholds.Empty;
        foreach (var kind in profile.Kinds ?? [])
        {
            var entry = kind?.InForce;
            if (entry?.Kind is not { } name)
            {
                continue;
            }

            // Valori non finiti o non positivi: assenti. Le unita' sono quelle del profilo (W, m/s, bpm): nessuna conversione.
            double? number = entry.ValueNumber is { } v && double.IsFinite(v) && v > 0 ? v : null;
            thresholds = name switch
            {
                "ftp" => thresholds with { FtpWatts = number },
                "run_threshold_pace" => thresholds with { RunThresholdSpeedMetersPerSecond = number },
                "css" => thresholds with { CssMetersPerSecond = number },
                "hr_max" => thresholds with { HrMax = number },
                "hr_rest" => thresholds with { HrRest = number },
                "sex" => thresholds with
                {
                    Sex = entry.ValueText switch { "male" => FormulaSex.Male, "female" => FormulaSex.Female, _ => null },
                },
                _ => thresholds,
            };
        }

        return thresholds;
    }

    private static AthleteZones MapZones(ZonesDto zones)
    {
        var sets = new Dictionary<ZoneMetric, ZoneSetInput>();
        foreach (var set in zones.Metrics ?? [])
        {
            if (set?.Metric is not { } metric
                || !Metrics.TryGetValue(metric, out var known))
            {
                continue;   // metrica sconosciuta: ignorata
            }

            if (set.Unit != known.UnitText)
            {
                sets[known.Metric] = new ZoneSetInput(known.Unit, null, "unexpected-unit");
            }
            else if (set.Zones is null)
            {
                sets[known.Metric] = new ZoneSetInput(known.Unit, null, set.OmittedReason ?? "no-zones");
            }
            else
            {
                // Le fasce passano com'e': per i ritmi il limite inferiore e' il numero maggiore (il piu' lento), come nel Core.
                sets[known.Metric] = new ZoneSetInput(
                    known.Unit,
                    set.Zones.Where(z => z is not null).Select(z => new ZoneBand(z!.Number, z.LowerBound, z.UpperBound)).ToList());
            }
        }

        return new AthleteZones(sets);
    }

    private static readonly Dictionary<string, (ZoneMetric Metric, TargetUnit Unit, string UnitText)> Metrics = new()
    {
        ["hr"] = (ZoneMetric.Hr, TargetUnit.Bpm, "bpm"),
        ["power"] = (ZoneMetric.Power, TargetUnit.Watt, "W"),
        ["run_pace"] = (ZoneMetric.RunPace, TargetUnit.SecondsPerKm, "s/km"),
        ["swim_pace"] = (ZoneMetric.SwimPace, TargetUnit.SecondsPer100m, "s/100m"),
    };

    private static IReadOnlyList<WeeklySummary> MapSummaries(SummariesDto summaries) =>
        (summaries.Periods ?? [])
            .Where(p => p?.Total is not null && p.Start is not null && p.End is not null)
            .Select(p => new WeeklySummary(p!.Start!.Value, p.End!.Value, p.Total!.Tss, p.Total!.DistanceMeters, p.Total!.MovingSeconds, p.Total!.ActivityCount))
            .ToList();

    // ------------------------------------------------------------------ Log: solo operazioni fisse, codici e conteggi

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Analytics non disponibile: operazione {Operation}, motivo {Reason}.")]
    private partial void LogUnavailable(string operation, string reason);

    [LoggerMessage(EventId = 2, Level = LogLevel.Error, Message = "Analytics ha risposto 400 (difetto di questo servizio): operazione {Operation}, tipo di problema {ProblemCode}.")]
    private partial void LogBadRequest(string operation, string problemCode);

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "Carico svolto letto da analytics: {Chunks} richieste, {Requested} attivita' chieste, {Found} con carico.")]
    private partial void LogLoadRead(int chunks, int requested, int found);

    // ------------------------------------------------------------------ Forma delle risposte di analytics (JSON camelCase; solo i campi usati)

    private sealed record ProfileValueDto(string? Kind, double? ValueNumber, string? ValueText);

    private sealed record ProfileKindDto(ProfileValueDto? InForce);

    private sealed record ProfileDto(List<ProfileKindDto?>? Kinds);

    private sealed record ZoneBandDto(int Number, double? LowerBound, double? UpperBound);

    private sealed record ZoneSetDto(string? Metric, string? Unit, string? OmittedReason, List<ZoneBandDto?>? Zones);

    private sealed record ZonesDto(List<ZoneSetDto?>? Metrics);

    private sealed record ActivityLoadDto(Guid? ActivityId, double? Tss, string? Method);

    private sealed record SummaryTotalsDto(double DistanceMeters, double MovingSeconds, double Tss, int ActivityCount);

    private sealed record SummaryPeriodDto(DateOnly? Start, DateOnly? End, SummaryTotalsDto? Total);

    private sealed record SummariesDto(List<SummaryPeriodDto?>? Periods);
}

/// <summary>Piccolo aiuto per trasformare il valore di un esito senza ripetere la gestione del motivo.</summary>
internal static class AnalyticsResultExtensions
{
    public static AnalyticsResult<TOut> Map<TIn, TOut>(this AnalyticsResult<TIn> result, Func<TIn, TOut> map) =>
        result.Reason is { } reason ? AnalyticsResult<TOut>.Unavailable(reason) : AnalyticsResult<TOut>.Available(map(result.Value!));
}
