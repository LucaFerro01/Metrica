using Microsoft.Extensions.Configuration;
using Metrica.Contracts;
using Metrica.Messaging;

namespace Metrica.Analytics;

// Opzioni dei tre consumatori durevoli di analytics (REQ-005; DEC-002, DEC-006). La logica di lettura e validazione e' in ConsumerSettings,
// comune a tutti i servizi: chiavi ammesse MaxDeliver, AckWaitSeconds e BackoffMilliseconds:N; una chiave sconosciuta o un valore non valido
// fanno fallire l'avvio con un messaggio che nomina la chiave. Le opzioni si leggono alla registrazione dei servizi (non pigramente): nei
// test un override passa da UseSetting. Il nome del durevole e' anche il subject DLQ (dlq.<nome>) e la colonna consumer dell'inbox.

/// <summary>Consumatore durevole <c>analytics-activity-stored</c> di <see cref="EventNames.ActivityStoredSubject"/>; sezione <c>Consumers:ActivityStored</c>.</summary>
public static class ActivityStoredConsumer
{
    public const string DurableName = "analytics-activity-stored";

    public const string SectionName = "Consumers:ActivityStored";

    /// <summary>Attesa dell'ack predefinita: un evento con lo stream di 100.000 punti richiede piu' dei 60 s di altri consumatori.</summary>
    public const int DefaultAckWaitSeconds = 120;

    /// <summary>Costruisce le opzioni dai valori predefiniti e dalla sezione <see cref="SectionName"/>.</summary>
    /// <exception cref="InvalidOperationException">Chiave sconosciuta o valore non valido (il messaggio nomina la chiave).</exception>
    public static ConsumerOptions CreateOptions(IConfiguration configuration) =>
        ConsumerSettings.Create(configuration, SectionName, DurableName, EventNames.ActivityStoredSubject, DefaultAckWaitSeconds);
}

/// <summary>Consumatore durevole <c>analytics-activity-updated</c> di <see cref="EventNames.ActivityUpdatedSubject"/>; sezione <c>Consumers:ActivityUpdated</c>.</summary>
public static class ActivityUpdatedConsumer
{
    public const string DurableName = "analytics-activity-updated";

    public const string SectionName = "Consumers:ActivityUpdated";

    /// <summary>Costruisce le opzioni dai valori predefiniti e dalla sezione <see cref="SectionName"/>.</summary>
    /// <exception cref="InvalidOperationException">Chiave sconosciuta o valore non valido (il messaggio nomina la chiave).</exception>
    public static ConsumerOptions CreateOptions(IConfiguration configuration) =>
        ConsumerSettings.Create(configuration, SectionName, DurableName, EventNames.ActivityUpdatedSubject, ActivityStoredConsumer.DefaultAckWaitSeconds);
}

/// <summary>
/// Consumatore durevole <c>analytics-activity-deleted</c> di <see cref="EventNames.ActivityRemovedSubject"/> (<c>activities.activity.deleted</c>,
/// evento <c>ActivityRemoved</c>); il nome del durevole segue il subject, la sezione e' <c>Consumers:ActivityRemoved</c> come l'evento.
/// </summary>
public static class ActivityRemovedConsumer
{
    public const string DurableName = "analytics-activity-deleted";

    public const string SectionName = "Consumers:ActivityRemoved";

    /// <summary>Costruisce le opzioni dai valori predefiniti e dalla sezione <see cref="SectionName"/>.</summary>
    /// <exception cref="InvalidOperationException">Chiave sconosciuta o valore non valido (il messaggio nomina la chiave).</exception>
    public static ConsumerOptions CreateOptions(IConfiguration configuration) =>
        ConsumerSettings.Create(configuration, SectionName, DurableName, EventNames.ActivityRemovedSubject, ActivityStoredConsumer.DefaultAckWaitSeconds);
}
