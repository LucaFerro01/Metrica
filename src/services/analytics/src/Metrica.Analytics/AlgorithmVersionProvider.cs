using Metrica.Analytics.Formulas;

namespace Metrica.Analytics;

/// <summary>
/// Versione dell'algoritmo con cui si salvano i risultati (<c>algorithm_version</c>, REQ-019). Il calcolatore la legge da qui e non
/// direttamente da <see cref="AlgorithmInfo.Version"/>, cosi' i test possono simulare un incremento di versione.
/// </summary>
public interface IAlgorithmVersionProvider
{
    int Version { get; }
}

/// <summary>Versione predefinita: la costante delle formule (<see cref="AlgorithmInfo.Version"/>).</summary>
public sealed class AlgorithmVersionProvider : IAlgorithmVersionProvider
{
    public int Version => AlgorithmInfo.Version;
}
