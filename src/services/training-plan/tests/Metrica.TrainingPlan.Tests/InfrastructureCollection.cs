using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Un solo TimescaleDB e un solo NATS per tutti i test dell'host che ne hanno bisogno (nessun container per classe). I container partono
/// solo quando gira una classe di questa collection: i test sui file di configurazione e sulla sicurezza non li avviano.
/// </summary>
[CollectionDefinition(Name)]
public sealed class InfrastructureCollection : ICollectionFixture<TimescaleFixture>, ICollectionFixture<NatsFixture>
{
    public const string Name = "training-plan-infrastructure";
}
