using System.Globalization;
using System.Text;
using System.Text.Json;
using Metrica.Contracts;
using Metrica.Ingestion.Parsing;

namespace Metrica.Ingestion.Strava;

/// <summary>
/// Traduce il dettaglio e gli stream di un'attivita' di Strava nel modello comune (<see cref="ActivityImported"/>, T09; REQ-015, REQ-017,
/// DEC-010, DEC-013, DEC-017). Funzione pura: nessun orologio, database o log; l'istante di versione e' un parametro.
/// </summary>
/// <remarks>
/// <para><b>Regole.</b> <c>Source</c> = <c>strava</c>, <c>ExternalId</c> = id dell'attivita'. Sport da <c>sport_type</c> (ripiego su <c>type</c>):
/// corsa (<c>Run</c>, <c>TrailRun</c>, <c>VirtualRun</c>) = <c>run</c>; bici (<c>Ride</c>, <c>MountainBikeRide</c>, <c>GravelRide</c>, <c>EBikeRide</c>,
/// <c>EMountainBikeRide</c>, <c>VirtualRide</c>, <c>Handcycle</c>, <c>Velomobile</c>) = <c>ride</c>; <c>Swim</c> = <c>swim</c>; ogni altro valore,
/// anche nuovo o assente, = <c>other</c>. Riepilogo, durate e distanza sono quelli dichiarati da Strava (mai ricalcolati), arrotondati come per i
/// file (<see cref="Rounding"/>); i valori fuori scala (<see cref="Plausibility"/>) o non finiti sono scartati (assenti, oppure 0 per i campi
/// obbligatori) e il risultato si serializza sempre con <see cref="ContractJson.Options"/>. Un testo con un surrogato isolato (escape JSON
/// come <c>\ud83d</c>) e' trattato come assente.</para>
/// <para><b>Stream.</b> Colonne arrotondate come per i file (tempo 0,001 s; posizione 7 decimali; quota 0,1 m; velocita' 0,001 m/s; frequenza,
/// potenza e cadenza interi). Senza <c>time</c> (o con una risposta che non e' un oggetto, come <c>[]</c>) lo stream e' assente (solo riepilogo). Una
/// colonna di lunghezza diversa dal tempo e' scartata; un punto con tempo non finito e' scartato; il tempo e' reso non negativo e non decrescente.
/// Oltre <see cref="StreamLimits.MaxPoints"/> punti (DEC-010) si tengono i punti di indice <c>floor(k * (n - 1) / (MaxPoints - 1))</c> per
/// <c>k = 0..MaxPoints-1</c> (passo uniforme, primo e ultimo punto sempre inclusi, colonne allineate): deterministico e senza perdere la fine del percorso.</para>
/// <para><b>Giri e segmenti.</b> Al massimo 1.000 giri e <see cref="SegmentEffortData.MaxSegmentsPerActivity"/> segmenti (si tengono i primi, nell'ordine di
/// Strava). Id e nome del segmento sono TRONCATI ai limiti del contratto (senza spezzare una coppia surrogata) e privati dei caratteri di controllo e
/// dei surrogati isolati: mai un'attivita' mandata in DLQ per un nome lungo. Gli istanti di inizio e fine dello sforzo sono scarti dall'inizio dell'attivita':
/// con lo stream, dal tempo agli indici <c>start_index</c> / <c>end_index</c> (sullo stream completo, prima della riduzione; fine = inizio + durata se
/// l'indice finale manca o precede l'inizio); senza stream (o con indice non valido), da <c>start_date</c> dello sforzo (fine = inizio + durata); senza nessuno
/// dei due lo sforzo e' scartato, come uno sforzo che inizia prima dell'attivita'. Piazzamenti (<c>pr_rank</c>, <c>kom_rank</c>) fuori da 1-32.767
/// sono assenti. Di un segmento si portano solo i dati dello sforzo dell'atleta (nessuna classifica, REQ-017).</para>
/// </remarks>
public static class ActivityMapper
{
    /// <summary>Valore di <see cref="ActivityImported.Source"/> per le attivita' di Strava.</summary>
    public const string Source = "strava";

    private const int MaxLaps = 1000;
    private const int MaxRank = short.MaxValue;
    private const double MaxLatitude = 90;
    private const double MaxLongitude = 180;

    /// <summary>Traduce l'attivita'.</summary>
    /// <param name="activityId">Id dell'attivita' su Strava: diventa <c>ExternalId</c>.</param>
    /// <param name="detail">Risposta di <c>GET /activities/{id}?include_all_efforts=true</c>.</param>
    /// <param name="streams">Risposta di <c>GET /activities/{id}/streams?key_by_type=true</c>; <c>null</c> se l'attivita' non ha stream.</param>
    /// <param name="sourceUpdatedAt">Istante di recupero (DEC-017).</param>
    /// <exception cref="StravaMappingException">Manca la data di inizio o il documento non e' un oggetto.</exception>
    public static ActivityImported Map(long activityId, JsonDocument detail, JsonDocument? streams, DateTimeOffset sourceUpdatedAt)
    {
        ArgumentNullException.ThrowIfNull(detail);
        var root = detail.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new StravaMappingException("dettaglio non valido");
        }

        var start = ReadInstant(root, "start_date") ?? throw new StravaMappingException("data di inizio mancante");
        var (columns, fullTime) = BuildStream(streams?.RootElement);

        var moving = Plausibility.In(Number(root, "moving_time"), 0, Plausibility.MaxDuration);
        var elapsed = Plausibility.In(Number(root, "elapsed_time"), 0, Plausibility.MaxDuration) ?? moving ?? 0;

        return new ActivityImported(
            Source,
            activityId.ToString(CultureInfo.InvariantCulture),
            MapSport(root),
            start,
            Rounding.Round(elapsed, Rounding.SummaryDecimals),
            Rounding.Round(moving ?? 0, Rounding.SummaryDecimals),
            Rounding.Round(Plausibility.In(Number(root, "distance"), 0, Plausibility.MaxDistance) ?? 0, Rounding.SummaryDecimals),
            Rounding.Round(Plausibility.In(Number(root, "total_elevation_gain"), 0, Plausibility.MaxAscent), Rounding.AltitudeDecimals),
            new ActivitySummary(
                Summary(root, "average_heartrate", Plausibility.MinHeartRate, Plausibility.MaxHeartRate),
                Summary(root, "max_heartrate", Plausibility.MinHeartRate, Plausibility.MaxHeartRate),
                Summary(root, "average_watts", Plausibility.MinPower, Plausibility.MaxPower),
                Summary(root, "average_cadence", Plausibility.MinCadence, Plausibility.MaxCadence)),
            ReadLaps(root, start, fullTime),
            columns,
            sourceUpdatedAt,
            ReadSegments(root, start, fullTime));
    }

    private static Sport MapSport(JsonElement root)
    {
        var raw = Text(root, "sport_type");
        if (string.IsNullOrEmpty(raw))
        {
            raw = Text(root, "type");
        }

        return raw switch
        {
            "Run" or "TrailRun" or "VirtualRun" => Sport.Run,
            "Ride" or "MountainBikeRide" or "GravelRide" or "EBikeRide" or "EMountainBikeRide" or "VirtualRide" or "Handcycle" or "Velomobile" => Sport.Ride,
            "Swim" => Sport.Swim,
            _ => Sport.Other,
        };
    }

    private static double? Summary(JsonElement root, string name, double min, double max) =>
        Rounding.Round(Plausibility.In(Number(root, name), min, max), Rounding.SummaryDecimals);

    // ---- Giri

    private static List<LapData> ReadLaps(JsonElement root, DateTimeOffset start, double[] fullTime)
    {
        var laps = new List<LapData>();
        if (!root.TryGetProperty("laps", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return laps;
        }

        foreach (var lap in array.EnumerateArray())
        {
            if (lap.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var lapStart = ReadInstant(lap, "start_date")
                ?? (TimeAtIndex(fullTime, Number(lap, "start_index")) is { } offset ? start.AddSeconds(offset) : start);
            var lapElapsed = Plausibility.In(Number(lap, "elapsed_time"), 0, Plausibility.MaxDuration) ?? 0;
            var lapDistance = Plausibility.In(Number(lap, "distance"), 0, Plausibility.MaxDistance) ?? 0;
            laps.Add(new LapData(
                lapStart,
                Rounding.Round(lapElapsed, Rounding.SummaryDecimals),
                Rounding.Round(lapDistance, Rounding.SummaryDecimals)));
            if (laps.Count == MaxLaps)
            {
                break;
            }
        }

        return [.. laps.OrderBy(l => l.StartTime)];
    }

    // ---- Segmenti

    private static List<SegmentEffortData> ReadSegments(JsonElement root, DateTimeOffset start, double[] fullTime)
    {
        var segments = new List<SegmentEffortData>();
        if (!root.TryGetProperty("segment_efforts", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return segments;
        }

        foreach (var effort in array.EnumerateArray())
        {
            if (effort.ValueKind != JsonValueKind.Object
                || !effort.TryGetProperty("segment", out var segment)
                || segment.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var id = Truncate(Clean(IdentifierText(segment, "id")), SegmentEffortData.MaxExternalSegmentIdLength);
            if (id.Length == 0)
            {
                continue;
            }

            var elapsed = Plausibility.In(Number(effort, "elapsed_time"), 0, Plausibility.MaxDuration)
                ?? Plausibility.In(Number(effort, "moving_time"), 0, Plausibility.MaxDuration)
                ?? 0;
            double startOffset;
            double endOffset;
            if (TimeAtIndex(fullTime, Number(effort, "start_index")) is { } fromStream)
            {
                // Con lo stream a disposizione gli indici sono la fonte preferita (come per i giri): si riferiscono allo stream completo.
                startOffset = fromStream;
                endOffset = TimeAtIndex(fullTime, Number(effort, "end_index")) is { } e && e >= fromStream ? e : fromStream + elapsed;
            }
            else if (ReadInstant(effort, "start_date") is { } effortStart)
            {
                startOffset = (effortStart - start).TotalSeconds;
                endOffset = startOffset + elapsed;
            }
            else
            {
                continue;   // senza un istante lo sforzo non si colloca nell'attivita'
            }

            // Uno sforzo che inizia prima dell'attivita' e' un dato incoerente: scartato (meglio di un intervallo falsato da un limite a zero).
            if (!double.IsFinite(startOffset) || !double.IsFinite(endOffset) || startOffset < 0 || endOffset > Plausibility.MaxDuration)
            {
                continue;
            }

            endOffset = Math.Max(startOffset, endOffset);
            var name = Text(segment, "name") ?? Text(effort, "name") ?? string.Empty;
            var distance = Plausibility.In(Number(effort, "distance"), 0, Plausibility.MaxDistance)
                ?? Plausibility.In(Number(segment, "distance"), 0, Plausibility.MaxDistance)
                ?? 0;
            segments.Add(new SegmentEffortData(
                id,
                Truncate(Clean(name), SegmentEffortData.MaxNameLength),
                Rounding.Round(distance, Rounding.SummaryDecimals),
                Rounding.Round(elapsed, Rounding.SummaryDecimals),
                Rounding.Round(startOffset, Rounding.TimeDecimals),
                Rounding.Round(endOffset, Rounding.TimeDecimals),
                Rank(effort, "pr_rank"),
                Rank(effort, "kom_rank")));
            if (segments.Count == SegmentEffortData.MaxSegmentsPerActivity)
            {
                break;
            }
        }

        return segments;
    }

    private static int? Rank(JsonElement effort, string name) =>
        effort.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var rank) && rank is >= 1 and <= MaxRank
            ? rank
            : null;

    /// <summary>Id del segmento: un numero (come manda Strava) o un testo.</summary>
    private static string IdentifierText(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var p))
        {
            return string.Empty;
        }

        return p.ValueKind switch
        {
            JsonValueKind.Number => p.GetRawText(),
            JsonValueKind.String => SafeString(p) ?? string.Empty,
            _ => string.Empty,
        };
    }

    /// <summary>Toglie i caratteri di controllo (compreso NUL) e i surrogati isolati: PostgreSQL non li memorizza e a un utente non servono.</summary>
    private static string Clean(string value)
    {
        var text = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsControl(c))
            {
                continue;
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    text.Append(c).Append(value[i + 1]);
                    i++;
                }

                continue;
            }

            if (!char.IsLowSurrogate(c))
            {
                text.Append(c);
            }
        }

        return text.ToString();
    }

    /// <summary>Accorcia a <paramref name="max"/> caratteri senza lasciare meta' di una coppia surrogata.</summary>
    private static string Truncate(string value, int max)
    {
        if (value.Length <= max)
        {
            return value;
        }

        var length = char.IsHighSurrogate(value[max - 1]) ? max - 1 : max;
        return value[..length];
    }

    // ---- Stream

    /// <summary>Colonne dello stream (gia' ridotte e arrotondate) e tempo dello stream COMPLETO per indice originale (<c>NaN</c> = punto scartato).</summary>
    private static (StreamColumns Columns, double[] FullTime) BuildStream(JsonElement? streams)
    {
        var empty = (new StreamColumns([], null, null, null, null, null, null, null), Array.Empty<double>());
        if (streams is not { ValueKind: JsonValueKind.Object } root)
        {
            return empty;
        }

        var raw = ReadData(root, "time");
        if (raw is null || raw.Count == 0)
        {
            return empty;
        }

        var n = raw.Count;
        var time = new double[n];
        var previous = 0.0;
        for (var i = 0; i < n; i++)
        {
            if (raw[i].ValueKind == JsonValueKind.Number && raw[i].TryGetDouble(out var t) && double.IsFinite(t))
            {
                previous = Math.Max(previous, t);   // non negativo e non decrescente
                time[i] = Rounding.Round(previous, Rounding.TimeDecimals);
            }
            else
            {
                time[i] = double.NaN;
            }
        }

        var kept = Enumerable.Range(0, n).Where(i => !double.IsNaN(time[i])).ToArray();
        if (kept.Length == 0)
        {
            return empty;
        }

        var picked = Reduce(kept);
        var latLng = ReadLatLng(root, n);
        var altitude = ReadColumn(root, "altitude", n, Plausibility.MinAltitude, Plausibility.MaxAltitude, Rounding.AltitudeDecimals, picked);
        var heartRate = ReadColumn(root, "heartrate", n, Plausibility.MinHeartRate, Plausibility.MaxHeartRate, 0, picked);
        var power = ReadColumn(root, "watts", n, Plausibility.MinPower, Plausibility.MaxPower, 0, picked);
        var cadence = ReadColumn(root, "cadence", n, Plausibility.MinCadence, Plausibility.MaxCadence, 0, picked);
        var speed = ReadColumn(root, "velocity_smooth", n, Plausibility.MinSpeed, Plausibility.MaxSpeed, Rounding.SpeedDecimals, picked);

        double?[]? lat = null;
        double?[]? lng = null;
        if (latLng is { } pairs)
        {
            lat = picked.Select(i => pairs.Latitude[i]).ToArray();
            lng = picked.Select(i => pairs.Longitude[i]).ToArray();
        }

        var columns = new StreamColumns(
            picked.Select(i => time[i]).ToArray(),
            Present(lat),
            Present(lng),
            Present(altitude),
            Present(heartRate),
            Present(power),
            Present(cadence),
            Present(speed));
        return (columns, time);
    }

    /// <summary>Riduzione uniforme (DEC-010): oltre il tetto, indice <c>floor(k * (m - 1) / (max - 1))</c> sui punti validi; primo e ultimo inclusi.</summary>
    private static int[] Reduce(int[] kept)
    {
        var max = StreamLimits.MaxPoints;
        if (kept.Length <= max)
        {
            return kept;
        }

        var picked = new int[max];
        for (var k = 0; k < max; k++)
        {
            picked[k] = kept[(int)((long)k * (kept.Length - 1) / (max - 1))];
        }

        return picked;
    }

    /// <summary>Una colonna senza alcun valore e' assente (non una colonna di soli <c>null</c>).</summary>
    private static double?[]? Present(double?[]? column) => column is not null && column.Any(v => v.HasValue) ? column : null;

    private static List<JsonElement>? ReadData(JsonElement root, string key)
    {
        if (!root.TryGetProperty(key, out var entry)
            || entry.ValueKind != JsonValueKind.Object
            || !entry.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var items = new List<JsonElement>(data.GetArrayLength());
        items.AddRange(data.EnumerateArray());
        return items;
    }

    /// <summary>Valori dei soli punti scelti (per indice ORIGINALE); <c>null</c> se la colonna manca o ha lunghezza diversa dal tempo.</summary>
    private static double?[]? ReadColumn(JsonElement root, string key, int n, double min, double max, int decimals, int[] picked)
    {
        var data = ReadData(root, key);
        if (data is null || data.Count != n)
        {
            return null;
        }

        var column = new double?[picked.Length];
        for (var k = 0; k < picked.Length; k++)
        {
            column[k] = Rounding.Round(Plausibility.In(Number(data[picked[k]]), min, max), decimals);
        }

        return column;
    }

    private static (double?[] Latitude, double?[] Longitude)? ReadLatLng(JsonElement root, int n)
    {
        var data = ReadData(root, "latlng");
        if (data is null || data.Count != n)
        {
            return null;
        }

        var lat = new double?[n];
        var lng = new double?[n];
        for (var i = 0; i < n; i++)
        {
            var pair = data[i];
            if (pair.ValueKind != JsonValueKind.Array || pair.GetArrayLength() < 2)
            {
                continue;
            }

            var la = Plausibility.In(Number(pair[0]), -MaxLatitude, MaxLatitude);
            var lo = Plausibility.In(Number(pair[1]), -MaxLongitude, MaxLongitude);
            if (la is { } y && lo is { } x)
            {
                lat[i] = Rounding.Round(y, Rounding.CoordinateDecimals);
                lng[i] = Rounding.Round(x, Rounding.CoordinateDecimals);
            }
        }

        return (lat, lng);
    }

    private static double? TimeAtIndex(double[] fullTime, double? index)
    {
        if (index is not { } i || i < 0 || i >= fullTime.Length || i != Math.Floor(i))
        {
            return null;
        }

        var t = fullTime[(int)i];
        return double.IsNaN(t) ? null : t;
    }

    // ---- JSON

    private static double? Number(JsonElement element) =>
        element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var value) && double.IsFinite(value) ? value : null;

    private static double? Number(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var p) ? Number(p) : null;

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? SafeString(p) : null;

    /// <summary><c>GetString</c> lancia con un surrogato isolato (escape JSON): il testo e' trattato come assente, mai un errore per l'attivita'.</summary>
    private static string? SafeString(JsonElement element)
    {
        try
        {
            return element.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static DateTimeOffset? ReadInstant(JsonElement element, string name) =>
        Text(element, name) is { } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var instant)
        && Plausibility.TimeInRange(instant)
            ? instant
            : null;
}
