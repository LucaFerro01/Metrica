using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Metrica.Contracts;
using Metrica.Ingestion.Jobs;
using Metrica.Messaging;

namespace Metrica.Ingestion.Strava;

/// <summary>
/// Opzioni del consumatore durevole <c>ingestion-connection-linked</c> (T11, REQ-011; DEC-018): valori predefiniti come quelli dei consumatori di
/// <c>activities</c>, sostituibili dalla sezione <c>Consumers:ConnectionLinked</c> (chiavi <c>MaxDeliver</c>, <c>AckWaitSeconds</c>,
/// <c>BackoffMilliseconds:N</c>; nome, subject e concorrenza non sono configurabili) e validati: chiave sconosciuta o valore non valido fanno fallire l'avvio.
/// </summary>
public static class ConnectionLinkedConsumer
{
    /// <summary>Nome del durevole, senza punti: e' anche il subject DLQ (<c>dlq.ingestion-connection-linked</c>) e la colonna <c>consumer</c> dell'inbox.</summary>
    public const string DurableName = "ingestion-connection-linked";

    /// <summary>Sezione di configurazione delle opzioni.</summary>
    public const string SectionName = "Consumers:ConnectionLinked";

    /// <summary>Costruisce le opzioni dai valori predefiniti e dalla sezione <see cref="SectionName"/>.</summary>
    /// <exception cref="InvalidOperationException">Chiave sconosciuta o valore non valido (il messaggio nomina la chiave).</exception>
    public static ConsumerOptions CreateOptions(IConfiguration configuration) =>
        ConnectionConsumerSettings.Create(configuration, SectionName, DurableName, EventNames.ConnectionLinkedSubject);
}

/// <summary>Opzioni del consumatore durevole <c>ingestion-connection-revoked</c> (T11, REQ-020; DEC-014): come <see cref="ConnectionLinkedConsumer"/>, sezione <c>Consumers:ConnectionRevoked</c>.</summary>
public static class ConnectionRevokedConsumer
{
    /// <summary>Nome del durevole, senza punti (anche subject DLQ <c>dlq.ingestion-connection-revoked</c> e colonna <c>consumer</c> dell'inbox).</summary>
    public const string DurableName = "ingestion-connection-revoked";

    /// <summary>Sezione di configurazione delle opzioni.</summary>
    public const string SectionName = "Consumers:ConnectionRevoked";

    /// <summary>Costruisce le opzioni dai valori predefiniti e dalla sezione <see cref="SectionName"/>.</summary>
    /// <exception cref="InvalidOperationException">Chiave sconosciuta o valore non valido (il messaggio nomina la chiave).</exception>
    public static ConsumerOptions CreateOptions(IConfiguration configuration) =>
        ConnectionConsumerSettings.Create(configuration, SectionName, DurableName, EventNames.ConnectionRevokedSubject);
}

/// <summary>
/// Sezioni e creazione delle opzioni dei consumatori degli eventi di collegamento: la lettura e la validazione sono in
/// <see cref="ConsumerSettings"/> (comune a tutti i servizi); qui restano solo le sezioni e l'AckWait predefinito.
/// </summary>
internal static class ConnectionConsumerSettings
{
    public const int DefaultAckWaitSeconds = 60;

    public const string SectionRoot = "Consumers";

    public static readonly string[] SectionNames = ["ConnectionLinked", "ConnectionRevoked"];

    public static ConsumerOptions Create(IConfiguration configuration, string sectionName, string durableName, string filterSubject) =>
        ConsumerSettings.Create(configuration, sectionName, durableName, filterSubject, DefaultAckWaitSeconds);
}

/// <summary>Opzioni segnaposto della sezione <c>Consumers</c>: serve solo a validarne le chiavi all'avvio (<see cref="ConsumersOptionsValidator"/>).</summary>
internal sealed class ConsumersOptions;

/// <summary>
/// Servizio in background che parte SOLO se <c>Sync:Enabled</c> e' vero. La decisione si prende all'avvio dell'host, leggendo le opzioni
/// (non alla registrazione): con la sincronizzazione spenta il consumatore interno non si crea nemmeno, quindi non si crea il durevole su NATS
/// e gli host esistenti non cambiano comportamento.
/// </summary>
internal sealed class SyncGatedHostedService(IServiceProvider services, Func<IServiceProvider, IHostedService> create) : IHostedService, IDisposable
{
    private IHostedService? _inner;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!services.GetRequiredService<IOptions<SyncOptions>>().Value.Enabled)
        {
            return;
        }

        _inner = create(services);
        await _inner.StartAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => _inner?.StopAsync(cancellationToken) ?? Task.CompletedTask;

    public void Dispose() => (_inner as IDisposable)?.Dispose();
}

/// <summary>Registrazione degli eventi di collegamento e di revoca (T11).</summary>
public static class StravaConnectionServiceCollectionExtensions
{
    /// <summary>
    /// Registra <see cref="StravaSyncRevoker"/> (funzione condivisa di revoca, usata anche dal webhook di T12), i gestori di <c>ConnectionLinked</c> e
    /// <c>ConnectionRevoked</c> e i due consumatori durevoli <c>ingestion-connection-linked</c> e <c>ingestion-connection-revoked</c> (inbox e DLQ di
    /// <c>AddEventConsumer</c>), attivi SOLO con <c>Sync:Enabled=true</c> (vedi <c>SyncGatedHostedService</c>). Le opzioni <c>Consumers:*</c> sono
    /// validate all'avvio (chiavi sconosciute rifiutate). Richiede <c>AddSyncJobs</c>, <c>AddStravaBackfill</c>, <c>AddNatsMessaging</c> e <c>AddOutbox</c>.
    /// </summary>
    /// <remarks>
    /// I VALORI di <c>MaxDeliver</c>, <c>AckWaitSeconds</c> e <c>BackoffMilliseconds</c> si leggono ORA da <paramref name="configuration"/> (come in
    /// <c>activities</c>: <c>AddEventConsumer</c> vuole le opzioni gia' costruite): un override aggiunto dopo la costruzione dell'host
    /// (<c>ConfigureAppConfiguration</c> delle <c>WebApplicationFactory</c>) non arriva qui, serve <c>UseSetting</c>. La validazione delle chiavi e
    /// l'interruttore <c>Sync:Enabled</c> sono invece pigri e vedono ogni sorgente.
    /// </remarks>
    public static IServiceCollection AddStravaConnectionEvents(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<ConsumersOptions>().BindConfiguration(ConnectionConsumerSettings.SectionRoot).ValidateOnStart();
        services.AddSingleton<IValidateOptions<ConsumersOptions>, ConsumersOptionsValidator>();

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<StravaSyncRevoker>();

        AddGated<ConnectionLinked, ConnectionLinkedHandler>(services, ConnectionLinkedConsumer.CreateOptions(configuration));
        AddGated<ConnectionRevoked, ConnectionRevokedHandler>(services, ConnectionRevokedConsumer.CreateOptions(configuration));
        return services;
    }

    /// <summary>
    /// <c>AddEventConsumer</c> su una collezione d'appoggio (il costruttore del consumatore non e' pubblico): i servizi di supporto si copiano com'e'
    /// e il servizio in background si sostituisce con la versione condizionata a <c>Sync:Enabled</c>.
    /// </summary>
    private static void AddGated<TData, THandler>(IServiceCollection services, ConsumerOptions options)
        where THandler : class, IEventHandler<TData>
    {
        var scratch = new ServiceCollection();
        scratch.AddEventConsumer<IngestionDbContext, TData, THandler>(options);
        foreach (var descriptor in scratch)
        {
            if (descriptor.ServiceType == typeof(IHostedService))
            {
                var create = descriptor.ImplementationFactory
                    ?? throw new InvalidOperationException("Il consumatore non espone una factory del servizio in background.");
                services.AddSingleton<IHostedService>(sp => new SyncGatedHostedService(sp, p => (IHostedService)create(p)));
            }
            else
            {
                services.TryAdd(descriptor);
            }
        }
    }
}
