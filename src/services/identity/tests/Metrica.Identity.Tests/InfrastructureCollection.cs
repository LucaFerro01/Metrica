using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// Un solo TimescaleDB e un solo NATS per tutti i test di persistenza e di host del servizio (nessun container per classe).
/// I container partono solo quando gira una classe di questa collection: i test del protettore dei token non li avviano.
/// Le classi della collection non girano in parallelo: un test ferma e riavvia NATS e altri impostano variabili d'ambiente
/// del processo (<c>ASPNETCORE_URLS</c>).
/// </summary>
[CollectionDefinition(Name)]
public sealed class InfrastructureCollection : ICollectionFixture<TimescaleFixture>, ICollectionFixture<NatsFixture>
{
    public const string Name = "identity-infrastructure";
}
