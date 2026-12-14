using Metrica.TestInfrastructure;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Un solo TimescaleDB e un solo NATS per tutti i test dell'host (nessun container per classe). I container partono solo quando
/// gira una classe di questa collection: i test sui file di configurazione non li avviano.
/// </summary>
[CollectionDefinition(Name)]
public sealed class InfrastructureCollection : ICollectionFixture<TimescaleFixture>, ICollectionFixture<NatsFixture>
{
    public const string Name = "analytics-infrastructure";
}
