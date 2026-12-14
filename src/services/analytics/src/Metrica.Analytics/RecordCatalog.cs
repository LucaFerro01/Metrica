using Metrica.Analytics.Formulas;

namespace Metrica.Analytics;

/// <summary>Una finestra di record: tipo, chiave e unita' del valore.</summary>
/// <param name="Kind"><c>power</c> (W) o <c>time</c> (s).</param>
/// <param name="WindowKey">Chiave della finestra, come in <c>best_efforts.window_key</c>.</param>
/// <param name="Unit"><c>W</c> o <c>s</c>.</param>
internal sealed record RecordWindow(string Kind, string WindowKey, string Unit);

/// <summary>
/// Le finestre di record per sport (REQ-014): bici = potenza media migliore su 5 s, 1, 5, 20 e 60 minuti; corsa = miglior tempo su 1 km,
/// 5 km, 10 km, mezza e maratona; nuoto = miglior tempo su 100 m, 400 m e 1500 m. Le chiavi sono quelle che <see cref="BestEfforts"/>
/// scrive in <c>best_efforts</c> (un test le confronta). Gli altri sport non hanno record.
/// </summary>
internal static class RecordCatalog
{
    /// <summary>Sport con record, nell'ordine della risposta (quello di <see cref="FormulaSport"/>).</summary>
    public static readonly string[] Sports = ["run", "ride", "swim"];

    private static readonly RecordWindow[] Run =
    [
        Time("1km"), Time("5km"), Time("10km"), Time("half"), Time("marathon"),
    ];

    private static readonly RecordWindow[] Ride =
    [
        Power("5s"), Power("1min"), Power("5min"), Power("20min"), Power("60min"),
    ];

    private static readonly RecordWindow[] Swim =
    [
        Time("100m"), Time("400m"), Time("1500m"),
    ];

    public static IReadOnlyList<RecordWindow> Windows(string sport) => sport switch
    {
        "run" => Run,
        "ride" => Ride,
        "swim" => Swim,
        _ => [],
    };

    /// <summary>Unita' del valore di un tipo di record.</summary>
    public static string UnitOf(string kind) => kind == RecordKinds.Power ? "W" : "s";

    private static RecordWindow Time(string key) => new(RecordKinds.Time, key, "s");

    private static RecordWindow Power(string key) => new(RecordKinds.Power, key, "W");
}
