using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Metrica.Ingestion.Tests;

/// <summary>Costruttori di documenti JSON nella forma dell'API di Strava (dettaglio e stream con <c>key_by_type</c>) per i test della traduzione.</summary>
internal static class StravaJson
{
    public static readonly DateTimeOffset Start = new(2026, 3, 1, 8, 0, 0, TimeSpan.Zero);

    /// <summary>Dettaglio completo di base; <paramref name="edit"/> modifica o toglie i campi (valore <c>null</c> = campo tolto).</summary>
    public static JsonDocument Detail(long id = 4242, Action<Dictionary<string, object?>>? edit = null)
    {
        var detail = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["name"] = "Giro-segreto-del-test",
            ["sport_type"] = "Run",
            ["type"] = "Run",
            ["start_date"] = "2026-03-01T08:00:00Z",
            ["distance"] = 10000.12345,
            ["moving_time"] = 3000,
            ["elapsed_time"] = 3100,
            ["total_elevation_gain"] = 123.456,
            ["average_heartrate"] = 150.12345,
            ["max_heartrate"] = 180.0,
            ["average_watts"] = 210.5,
            ["average_cadence"] = 85.5,
            ["laps"] = new object[]
            {
                new Dictionary<string, object?> { ["start_date"] = "2026-03-01T08:00:00Z", ["elapsed_time"] = 1500, ["distance"] = 5000.5556, ["start_index"] = 0 },
                new Dictionary<string, object?> { ["start_date"] = "2026-03-01T08:25:00Z", ["elapsed_time"] = 1600, ["distance"] = 5000.1, ["start_index"] = 2 },
            },
            ["segment_efforts"] = new object[]
            {
                Effort(777, "Salita-del-test", elapsed: 60, startIndex: 1, endIndex: 3, distance: 400.4444, prRank: 1, komRank: null),
            },
        };
        edit?.Invoke(detail);
        return JsonSerializer.SerializeToDocument(detail.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value));
    }

    /// <summary>Uno sforzo nel dettaglio; <c>pr_rank</c> e <c>kom_rank</c> <c>null</c> restano nel JSON come <c>null</c>, come fa Strava.</summary>
    public static Dictionary<string, object?> Effort(
        object segmentId, string name, int elapsed = 60, int startIndex = 0, int endIndex = 1, double distance = 100, object? prRank = null, object? komRank = null) =>
        new()
        {
            ["id"] = 1,
            ["name"] = "sforzo-" + name,
            ["elapsed_time"] = elapsed,
            ["start_index"] = startIndex,
            ["end_index"] = endIndex,
            ["distance"] = distance,
            ["pr_rank"] = prRank,
            ["kom_rank"] = komRank,
            ["segment"] = new Dictionary<string, object?> { ["id"] = segmentId, ["name"] = name, ["distance"] = distance },
        };

    /// <summary>Stream di base di cinque punti: tempo 0, 10, 20, 30, 40 e colonne con valori che non cadono su un punto medio dell'arrotondamento.</summary>
    public static JsonDocument Streams(Action<Dictionary<string, object?>>? edit = null)
    {
        var streams = new Dictionary<string, object?>
        {
            ["time"] = Entry(new object[] { 0, 10, 20, 30, 40 }),
            ["latlng"] = Entry(new object[]
            {
                new[] { 45.12345678, 9.12345674 }, new[] { 45.2, 9.2 }, new[] { 45.3, 9.3 }, new[] { 45.4, 9.4 }, new[] { 45.5, 9.5 },
            }),
            ["altitude"] = Entry(new object[] { 100.04, 100.26, 101.0, 102.0, 103.0 }),
            ["heartrate"] = Entry(new object[] { 120.4, 121, 122, 123, 124 }),
            ["watts"] = Entry(new object[] { 200, 201, 202, 203, 204 }),
            ["cadence"] = Entry(new object[] { 80, 81, 82, 83, 84 }),
            ["velocity_smooth"] = Entry(new object[] { 3.0004, 3.1, 3.2, 3.3, 3.4 }),
        };
        edit?.Invoke(streams);
        return JsonSerializer.SerializeToDocument(streams.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value));
    }

    public static Dictionary<string, object?> Entry(object data) => new()
    {
        ["data"] = data,
        ["series_type"] = "distance",
        ["original_size"] = ((Array)data).Length,
        ["resolution"] = "high",
    };

    /// <summary>
    /// Stream con <paramref name="count"/> punti: tempo = indice, frequenza cardiaca = indice modulo 200 piu' uno (si riconosce quale punto e' stato
    /// scelto). Con <paramref name="allColumns"/> anche posizione (latitudine = indice modulo 90, longitudine = -(indice modulo 180)), quota, potenza,
    /// cadenza e velocita' funzioni dell'indice.
    /// </summary>
    public static JsonDocument BigStreams(int count, bool allColumns = false)
    {
        static string Column(int count, Func<int, string> value)
        {
            var text = new StringBuilder();
            text.Append("{\"data\":[");
            for (var i = 0; i < count; i++)
            {
                text.Append(value(i)).Append(i < count - 1 ? "," : string.Empty);
            }

            return text.Append("]}").ToString();
        }

        string Num(int v) => v.ToString(CultureInfo.InvariantCulture);
        var json = new StringBuilder("{\"time\":" + Column(count, Num) + ",\"heartrate\":" + Column(count, i => Num(i % 200 + 1)));
        if (allColumns)
        {
            json.Append(",\"latlng\":" + Column(count, i => $"[{Num(i % 90)},{Num(-(i % 180))}]"));
            json.Append(",\"altitude\":" + Column(count, i => Num(i % 1000)));
            json.Append(",\"watts\":" + Column(count, i => Num(i % 500)));
            json.Append(",\"cadence\":" + Column(count, i => Num(i % 250)));
            json.Append(",\"velocity_smooth\":" + Column(count, i => Num(i % 90)));
        }

        json.Append('}');
        return JsonDocument.Parse(json.ToString());
    }

    public static JsonDocument Parse(string json) => JsonDocument.Parse(json);
}
