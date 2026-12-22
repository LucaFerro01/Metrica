using Microsoft.Extensions.Configuration;
using Metrica.Contracts;
using Metrica.Messaging;

namespace Metrica.TrainingPlan;

// Opzioni dei tre consumatori durevoli di training-plan (REQ-022; DEC-010). Come in analytics la logica di lettura e validazione e' in
// ConsumerSettings, comune a tutti i servizi: chiavi ammesse MaxDeliver, AckWaitSeconds e BackoffMilliseconds:N; una chiave sconosciuta o un
// valore non valido fanno fallire l'avvio con un messaggio che nomina la chiave. Le opzioni si leggono alla registrazione dei servizi (non
// pigramente): nei test un override passa da UseSetting. Il nome del durevole e' anche il subject DLQ (dlq.<nome>) e la colonna consumer dell'inbox.

/// <summary>Consumatore durevole <c>training-plan-activity-stored</c> di <see cref="EventNames.ActivityStoredSubject"/>; sezione <c>Consumers:ActivityStored</c>.</summary>
public static class ActivityStoredConsumer
{
    public const string DurableName = "training-plan-activity-stored";

    public const string SectionName = "Consumers:ActivityStored";

    /// <summary>Attesa dell'ack predefinita: l'evento porta lo stream dell'attivita' (fino a 8 MiB), che qui si scarta, ma va letto e deserializzato.</summary>
    public const int DefaultAckWaitSeconds = 120;

    /// <summary>Costruisce le opzioni dai valori predefiniti e dalla sezione <see cref="SectionName"/>.</summary>
    /// <exception cref="InvalidOperationException">Chiave sconosciuta o valore non valido (il messaggio nomina la chiave).</exception>
    public static ConsumerOptions CreateOptions(IConfiguration configuration) =>
        ConsumerSettings.Create(configuration, SectionName, DurableName, EventNames.ActivityStoredSubject, DefaultAckWaitSeconds);
}

/// <summary>Consumatore durevole <c>training-plan-activity-updated</c> di <see cref="EventNames.ActivityUpdatedSubject"/>; sezione <c>Consumers:ActivityUpdated</c>.</summary>
public static class ActivityUpdatedConsumer
{
    public const string DurableName = "training-plan-activity-updated";

    public const string SectionName = "Consumers:ActivityUpdated";

    /// <summary>Costruisce le opzioni dai valori predefiniti e dalla sezione <see cref="SectionName"/>.</summary>
    /// <exception cref="InvalidOperationException">Chiave sconosciuta o valore non valido (il messaggio nomina la chiave).</exception>
    public static ConsumerOptions CreateOptions(IConfiguration configuration) =>
        ConsumerSettings.Create(configuration, SectionName, DurableName, EventNames.ActivityUpdatedSubject, ActivityStoredConsumer.DefaultAckWaitSeconds);
}

/// <summary>
/// Consumatore durevole <c>training-plan-activity-deleted</c> di <see cref="EventNames.ActivityRemovedSubject"/> (<c>activities.activity.deleted</c>,
/// evento <c>ActivityRemoved</c>); il nome del durevole segue il subject, la sezione e' <c>Consumers:ActivityRemoved</c> come l'evento.
/// </summary>
public static class ActivityRemovedConsumer
{
    public const string DurableName = "training-plan-activity-deleted";

    public const string SectionName = "Consumers:ActivityRemoved";

    /// <summary>Costruisce le opzioni dai valori predefiniti e dalla sezione <see cref="SectionName"/>.</summary>
    /// <exception cref="InvalidOperationException">Chiave sconosciuta o valore non valido (il messaggio nomina la chiave).</exception>
    public static ConsumerOptions CreateOptions(IConfiguration configuration) =>
        ConsumerSettings.Create(configuration, SectionName, DurableName, EventNames.ActivityRemovedSubject, ActivityStoredConsumer.DefaultAckWaitSeconds);
}
