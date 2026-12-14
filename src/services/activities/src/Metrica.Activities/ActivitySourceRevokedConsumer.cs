using Microsoft.Extensions.Configuration;
using Metrica.Contracts;
using Metrica.Messaging;

namespace Metrica.Activities;

/// <summary>
/// Opzioni del consumatore durevole <c>activities-activity-source-revoked</c> (REQ-020; DEC-014): stessa forma di
/// <see cref="ActivityImportedConsumer"/>, sezione <c>Consumers:ActivitySourceRevoked</c>.
/// </summary>
public static class ActivitySourceRevokedConsumer
{
    /// <summary>Nome del consumatore durevole (anche subject DLQ <c>dlq.activities-activity-source-revoked</c> e colonna <c>consumer</c> dell'inbox).</summary>
    public const string DurableName = "activities-activity-source-revoked";

    /// <summary>Sezione di configurazione delle opzioni.</summary>
    public const string SectionName = "Consumers:ActivitySourceRevoked";

    /// <summary>Costruisce le opzioni dai valori predefiniti e dalla sezione <see cref="SectionName"/>.</summary>
    /// <exception cref="InvalidOperationException">Chiave sconosciuta o valore non valido (il messaggio nomina la chiave).</exception>
    public static ConsumerOptions CreateOptions(IConfiguration configuration) =>
        ConsumerSettings.Create(configuration, SectionName, DurableName, EventNames.ActivitySourceRevokedSubject, ActivityImportedConsumer.DefaultAckWaitSeconds);
}
