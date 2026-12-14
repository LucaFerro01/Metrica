using Microsoft.Extensions.Configuration;
using Metrica.Contracts;
using Metrica.Messaging;

namespace Metrica.Activities;

/// <summary>
/// Opzioni del consumatore durevole <c>activities-activity-deleted</c> (REQ-020, REQ-021; DEC-005): stessa forma di
/// <see cref="ActivityImportedConsumer"/>, sezione <c>Consumers:ActivityDeleted</c>. Come per quello, le opzioni si leggono alla
/// registrazione dei servizi: nei test un override passa da <c>UseSetting</c>.
/// </summary>
public static class ActivityDeletedConsumer
{
    /// <summary>Nome del consumatore durevole (anche subject DLQ <c>dlq.activities-activity-deleted</c> e colonna <c>consumer</c> dell'inbox).</summary>
    public const string DurableName = "activities-activity-deleted";

    /// <summary>Sezione di configurazione delle opzioni.</summary>
    public const string SectionName = "Consumers:ActivityDeleted";

    /// <summary>Costruisce le opzioni dai valori predefiniti e dalla sezione <see cref="SectionName"/>.</summary>
    /// <exception cref="InvalidOperationException">Chiave sconosciuta o valore non valido (il messaggio nomina la chiave).</exception>
    public static ConsumerOptions CreateOptions(IConfiguration configuration) =>
        ConsumerSettings.Create(configuration, SectionName, DurableName, EventNames.ActivityDeletedSubject, ActivityImportedConsumer.DefaultAckWaitSeconds);
}
