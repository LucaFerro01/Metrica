using Microsoft.Extensions.Configuration;
using Metrica.Contracts;
using Metrica.Messaging;

namespace Metrica.Activities;

/// <summary>
/// Opzioni del consumatore durevole <c>activities-activity-imported</c> (REQ-014, REQ-015, REQ-017; DEC-001, DEC-005):
/// valori predefiniti del piano, sostituibili dalla sezione <c>Consumers:ActivityImported</c> e validati all'avvio.
/// </summary>
/// <remarks>
/// <para><b>Chiavi</b> (tutte facoltative): <c>MaxDeliver</c> (intero 1-100, predefinito 5), <c>AckWaitSeconds</c> (intero 1-86400,
/// predefinito 60), <c>BackoffMilliseconds:0</c>, <c>:1</c>... (da 1 a 10 interi 1-3.600.000, predefinito 1 s, 2 s, 5 s, 10 s: la
/// lista configurata SOSTITUISCE quella predefinita). Il nome del durevole, il subject (<see cref="EventNames.ActivityImportedSubject"/>)
/// e la concorrenza (1) non sono configurabili. Una chiave sconosciuta (un refuso) o un valore non valido fanno fallire
/// l'avvio con un messaggio che nomina la chiave: mai ignorati in silenzio. La logica e' in <see cref="ConsumerSettings"/>, comune
/// ai tre consumatori di <c>activities</c> (<see cref="ActivityDeletedConsumer"/>, <see cref="ActivitySourceRevokedConsumer"/>).</para>
/// <para><b>Quando si legge.</b> <c>AddEventConsumer</c> riceve un oggetto costruito alla registrazione (non pigro): questa
/// classe legge <c>builder.Configuration</c> mentre <c>Program</c> registra i servizi. Un override aggiunto DOPO la
/// costruzione dell'host (<c>ConfigureAppConfiguration</c> delle <c>WebApplicationFactory</c>) non arriva qui: nei test serve
/// <c>UseSetting</c>, come per <c>Dev:UserId</c>.</para>
/// <para><b>Backoff predefinito crescente</b> 1 s, 2 s, 5 s, 10 s (18 s in tutto prima della DLQ con 5 tentativi): un messaggio che
/// fallisce di continuo occupa lo slot del consumatore per questo tempo (decisione registrata in T07, <c>MaxAckPending = MaxConcurrency</c>).</para>
/// </remarks>
public static class ActivityImportedConsumer
{
    /// <summary>Nome del consumatore durevole, senza punti: e' anche il subject DLQ (<c>dlq.activities-activity-imported</c>) e la colonna <c>consumer</c> dell'inbox.</summary>
    public const string DurableName = "activities-activity-imported";

    /// <summary>Sezione di configurazione delle opzioni.</summary>
    public const string SectionName = "Consumers:ActivityImported";

    public const int DefaultMaxDeliver = ConsumerSettings.DefaultMaxDeliver;

    public const int DefaultAckWaitSeconds = ConsumerSettings.DefaultAckWaitSeconds;

    public const int MaxMaxDeliver = ConsumerSettings.MaxMaxDeliver;

    public const int MaxAckWaitSeconds = ConsumerSettings.MaxAckWaitSeconds;

    public const int MaxBackoffMilliseconds = ConsumerSettings.MaxBackoffMilliseconds;

    public const int MaxBackoffSteps = ConsumerSettings.MaxBackoffSteps;

    /// <summary>Costruisce le opzioni dai valori predefiniti e dalla sezione <see cref="SectionName"/>.</summary>
    /// <exception cref="InvalidOperationException">Chiave sconosciuta o valore non valido (il messaggio nomina la chiave).</exception>
    public static ConsumerOptions CreateOptions(IConfiguration configuration) =>
        ConsumerSettings.Create(configuration, SectionName, DurableName, EventNames.ActivityImportedSubject);
}
