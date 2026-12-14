using System.Collections.Concurrent;

namespace Metrica.IntegrationTests.Support;

/// <summary>
/// AC-014 (REQ-026): registro condiviso, per tutto il processo di test, del controllo sui log di OGNI scenario. A fine di ogni
/// scenario (<see cref="EndToEndSystem.DisposeAsync"/>, a host fermati, quindi con anche i log dell'arresto) cerca nei log dei
/// servizi dello scenario (quattro, cinque con analytics) tutto cio' che lo scenario ha generato di sensibile (password anche dei tentativi falliti e delle nuove
/// password, token di identity e di Strava, codici, <c>state</c>, secret) e qualunque JWT o indirizzo email; non fa fallire lo
/// scenario (un'eccezione in <c>DisposeAsync</c> coprirebbe quella del test) ma registra l'esito. Lo legge
/// <see cref="LogLeakFixture"/>, che alla fine della collection (cioe' dopo TUTTI gli scenari, quelli <c>Identity</c> compresi)
/// fa fallire la corsa se c'e' anche una sola perdita, o se un controllo e' passato a vuoto.
/// </summary>
internal static class LogLeakLedger
{
    /// <summary>I quattro servizi di sempre; con <see cref="SystemOptions.Analytics"/> si aggiunge <c>analytics</c> (vedi <see cref="EndToEndSystem.RunningServices"/>).</summary>
    internal static readonly string[] FourServices = ["identity", "ingestion", "activities", "gateway"];
    private static readonly ConcurrentQueue<string> Problems = new();
    private static int _scenarios;
    private static long _entries;
    private static long _patterns;

    /// <summary>Scenari controllati.</summary>
    public static int Scenarios => Volatile.Read(ref _scenarios);

    /// <summary>Voci di log esaminate in tutto.</summary>
    public static long Entries => Interlocked.Read(ref _entries);

    /// <summary>Problemi trovati (perdite e controlli a vuoto), ciascuno con lo scenario.</summary>
    public static IReadOnlyList<string> Found => [.. Problems];

    /// <summary>
    /// Il controllo di <see cref="Scan"/> senza effetti sul registro: i problemi (perdite e controlli a vuoto) di uno scenario, vuoto se
    /// non ce ne sono. Separato per poterlo provare con una perdita iniettata e poi rimossa (<c>LogLeakDetectorTests</c>).
    /// </summary>
    internal static IReadOnlyList<string> Evaluate(
        string scenario, IReadOnlyList<LogEntry> entries, PrivacyProbes probes, IReadOnlyList<string>? services = null)
    {
        var problems = new List<string>();
        foreach (var service in (services ?? FourServices).Where(s => entries.All(e => e.Service != s)))
        {
            problems.Add($"[{scenario}] nessun log del servizio '{service}': il controllo sarebbe passato a vuoto.");
        }

        if (probes.SecretCount == 0)
        {
            problems.Add($"[{scenario}] nessun valore sensibile registrato dallo scenario.");
        }

        problems.AddRange(probes.Find(entries).Distinct().Take(10).Select(finding => $"[{scenario}] {finding}"));
        return problems;
    }

    public static void Scan(string scenario, EndToEndSystem system)
    {
        try
        {
            var entries = system.Logs.Entries;
            var probes = system.BuildLeakProbes();
            Interlocked.Increment(ref _scenarios);
            Interlocked.Add(ref _entries, entries.Count);
            Interlocked.Add(ref _patterns, probes.Count);

            foreach (var problem in Evaluate(scenario, entries, probes, system.RunningServices))
            {
                Problems.Enqueue(problem);
            }
        }
        catch (Exception ex)
        {
            Problems.Enqueue($"[{scenario}] controllo dei log non riuscito: {ex.GetType().Name}: {ex.Message}");
        }
    }
}

/// <summary>
/// Fixture della collection <see cref="E2eCollection"/>: alla sua eliminazione, dopo l'ultimo scenario, verifica il registro
/// <see cref="LogLeakLedger"/> (xUnit riporta l'errore come fallimento della collection e la corsa esce con un errore).
/// </summary>
public sealed class LogLeakFixture : IDisposable
{
    public void Dispose()
    {
        var problems = LogLeakLedger.Found;
        Assert.True(LogLeakLedger.Scenarios > 0, "AC-014: nessuno scenario ha registrato il controllo dei log (il controllo finale passerebbe a vuoto).");
        if (problems.Count > 0)
        {
            // Il rapporto dei test non mostra il messaggio di un errore di pulizia della collection: lo si scrive anche sull'errore standard.
            Console.Error.WriteLine($"AC-014: perdite nei log ({problems.Count}):{Environment.NewLine}{string.Join(Environment.NewLine, problems.Take(30))}");
        }

        Assert.True(
            problems.Count == 0,
            $"AC-014: controllo finale dei log dopo {LogLeakLedger.Scenarios} scenari ({LogLeakLedger.Entries} voci): {problems.Count} problemi:\n{string.Join('\n', problems.Take(30))}");
    }
}
