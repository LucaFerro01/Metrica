using System.Globalization;
using System.Text.Json;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Metrica.Contracts;

namespace Metrica.IntegrationTests.Support;

/// <summary>Messaggio letto dallo stream: sequenza, subject, intestazioni, dimensione sul server e (se richiesto) payload.</summary>
internal sealed record StreamMessage(ulong Sequence, string Subject, IReadOnlyDictionary<string, string> Headers, int SizeBytes, byte[] Data)
{
    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

    /// <summary>Busta dell'evento (richiede il payload).</summary>
    public EventEnvelope<ActivityImported> Envelope =>
        JsonSerializer.Deserialize<EventEnvelope<ActivityImported>>(Data, ContractJson.Options)!;
}

/// <summary>
/// Letture dal SERVER NATS (non dal codice sotto test): contenuto degli stream <c>EVENTS</c> e <c>DLQ</c> e consumatore
/// durevole. Ogni lettura usa un consumatore effimero di sola lettura (nessuna conferma), quindi non altera lo stato.
/// </summary>
internal sealed class NatsProbe(INatsJSContext js)
{
    public const string ActivitiesDurable = "activities-activity-imported";

    public static readonly string DlqSubject = $"dlq.{ActivitiesDurable}";

    public INatsJSContext Js { get; } = js;

    /// <summary>Messaggi dello stream sul subject (o tutti), in ordine di sequenza. Con <paramref name="withPayload"/> falso il server manda solo le intestazioni e la dimensione.</summary>
    public async Task<IReadOnlyList<StreamMessage>> ReadAsync(string stream, string? subject, bool withPayload)
    {
        var consumer = await Js.CreateOrUpdateConsumerAsync(
            stream,
            new ConsumerConfig
            {
                Name = $"probe-{Guid.NewGuid():N}",
                FilterSubject = subject,
                DeliverPolicy = ConsumerConfigDeliverPolicy.All,
                AckPolicy = ConsumerConfigAckPolicy.None,
                HeadersOnly = !withPayload,
                InactiveThreshold = TimeSpan.FromSeconds(30),
            });

        var pending = (int)consumer.Info.NumPending;
        var messages = new List<StreamMessage>();
        if (pending == 0)
        {
            return messages;
        }

        await foreach (var message in consumer.FetchAsync<byte[]>(
            new NatsJSFetchOpts { MaxMsgs = pending, Expires = TimeSpan.FromSeconds(20) },
            NatsRawSerializer<byte[]>.Default))
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (message.Headers is { } h)
            {
                foreach (var (key, value) in h)
                {
                    headers[key] = value.ToString();
                }
            }

            // Con le sole intestazioni il server dichiara la dimensione del messaggio vero in Nats-Msg-Size.
            var size = withPayload
                ? message.Data?.Length ?? 0
                : headers.TryGetValue("Nats-Msg-Size", out var declared) ? int.Parse(declared, CultureInfo.InvariantCulture) : -1;
            messages.Add(new StreamMessage(message.Metadata!.Value.Sequence.Stream, message.Subject, headers, size, message.Data ?? []));
            if (messages.Count >= pending)
            {
                break;
            }
        }

        return messages;
    }

    public Task<IReadOnlyList<StreamMessage>> EventsAsync(bool withPayload = true) =>
        ReadAsync(EventNames.EventsStream, EventNames.ActivityImportedSubject, withPayload);

    public Task<IReadOnlyList<StreamMessage>> DlqAsync(bool withPayload = true) =>
        ReadAsync(EventNames.DlqStream, DlqSubject, withPayload);

    /// <summary>Numero di messaggi dello stream sul subject, dalle informazioni del SERVER (nessun consumatore).</summary>
    public async Task<int> CountAsync(string stream, string subject)
    {
        var info = await Js.GetStreamAsync(stream, new StreamInfoRequest { SubjectsFilter = subject });
        // Con un carattere jolly nel filtro il server restituisce un conteggio per ogni subject concreto: si sommano.
        return info.Info.State.Subjects is { } subjects ? (int)subjects.Values.Sum() : 0;
    }

    public Task<int> EventsCountAsync() => CountAsync(EventNames.EventsStream, EventNames.ActivityImportedSubject);

    public Task<int> DlqCountAsync() => CountAsync(EventNames.DlqStream, DlqSubject);

    public async Task<ConsumerInfo?> DurableAsync()
    {
        try
        {
            return (await Js.GetConsumerAsync(EventNames.EventsStream, ActivitiesDurable)).Info;
        }
        catch (NatsJSApiException)
        {
            return null;
        }
    }

    /// <summary>Il consumatore di activities ha elaborato (o confermato) tutto: nulla in attesa ne' non confermato.</summary>
    public async Task<bool> DurableDrainedAsync() => await DurableAsync() is { NumPending: 0, NumAckPending: 0 };

    /// <summary>Pubblica un payload sul subject reale degli eventi (come farebbe ingestion).</summary>
    public async Task PublishEventAsync(byte[] payload, string? msgId = null)
    {
        var ack = await Js.PublishAsync(
            EventNames.ActivityImportedSubject,
            payload,
            NatsRawSerializer<byte[]>.Default,
            msgId is null ? null : new NatsJSPubOpts { MsgId = msgId });
        if (ack.Error is { } error)
        {
            throw new NatsJSApiException(error);
        }
    }

    public Task PublishEventAsync(EventEnvelope<ActivityImported> envelope, string? msgId = null) =>
        PublishEventAsync(JsonSerializer.SerializeToUtf8Bytes(envelope, ContractJson.Options), msgId);

    /// <summary>Consumatori durevoli di ingestion con la sincronizzazione Strava accesa (<c>ConnectionLinked</c>, <c>ConnectionRevoked</c>).</summary>
    public static readonly string[] IngestionDurables = ["ingestion-connection-linked", "ingestion-connection-revoked"];

    /// <summary>Consumatori durevoli di analytics: <c>ActivityStored</c>, <c>ActivityUpdated</c>, <c>ActivityRemoved</c> (subject <c>activities.activity.stored|updated|deleted</c>).</summary>
    public static readonly string[] AnalyticsDurables = ["analytics-activity-stored", "analytics-activity-updated", "analytics-activity-deleted"];

    /// <summary>Consumatori durevoli di training-plan: <c>ActivityStored</c>, <c>ActivityUpdated</c>, <c>ActivityRemoved</c> (stessi subject di analytics).</summary>
    public static readonly string[] TrainingPlanDurables = ["training-plan-activity-stored", "training-plan-activity-updated", "training-plan-activity-deleted"];

    /// <summary>Tutti i consumatori durevoli dei servizi sullo stream <c>EVENTS</c>: si cancellano tra gli scenari (ogni host li ricrea all'avvio).</summary>
    private static readonly string[] AllDurables =
    [
        ActivitiesDurable, "activities-activity-deleted", "activities-activity-source-revoked", .. IngestionDurables, .. AnalyticsDurables, .. TrainingPlanDurables,
    ];

    /// <summary>Subject su cui <c>activities</c> pubblica gli eventi per analytics (e che analytics consuma).</summary>
    public static readonly string[] ActivityEventSubjects =
        [EventNames.ActivityStoredSubject, EventNames.ActivityUpdatedSubject, EventNames.ActivityRemovedSubject];

    /// <summary>Messaggi dello stream <c>EVENTS</c> sui subject di <c>activities</c> (stored, updated, deleted), con il payload.</summary>
    public async Task<IReadOnlyList<StreamMessage>> ActivityEventsAsync(bool withPayload = true) =>
        await ReadAsync(EventNames.EventsStream, "activities.>", withPayload);

    /// <summary>Tutti i messaggi dello stream <c>EVENTS</c> con il payload, di qualunque subject.</summary>
    public Task<IReadOnlyList<StreamMessage>> AllEventsAsync() => ReadAsync(EventNames.EventsStream, null, withPayload: true);

    /// <summary>Messaggi nello stream <c>EVENTS</c> sul subject (anche con caratteri jolly).</summary>
    public Task<int> EventsCountAsync(string subject) => CountAsync(EventNames.EventsStream, subject);

    /// <summary>Messaggi in tutta la <c>DLQ</c> (di qualunque consumatore), dal SERVER.</summary>
    public async Task<int> DlqTotalAsync() => (int)(await Js.GetStreamAsync(EventNames.DlqStream)).Info.State.Messages;

    /// <summary>Svuota i messaggi dello stream <c>EVENTS</c> sul subject (anche con jolly): l'orologio di un'attivita' preesistente senza eventi.</summary>
    public async Task PurgeEventsAsync(string subject) =>
        await Js.PurgeStreamAsync(EventNames.EventsStream, new StreamPurgeRequest { Filter = subject });

    /// <summary>Tutti e tre i consumatori di analytics hanno elaborato (o confermato) tutto: nulla in attesa ne' non confermato.</summary>
    public async Task<bool> AnalyticsDrainedAsync()
    {
        foreach (var durable in AnalyticsDurables)
        {
            try
            {
                if ((await Js.GetConsumerAsync(EventNames.EventsStream, durable)).Info is not { NumPending: 0, NumAckPending: 0 })
                {
                    return false;
                }
            }
            catch (NatsJSApiException)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>I tre consumatori di training-plan hanno elaborato (o confermato) tutto.</summary>
    public async Task<bool> TrainingPlanDrainedAsync()
    {
        foreach (var durable in TrainingPlanDurables)
        {
            try
            {
                if ((await Js.GetConsumerAsync(EventNames.EventsStream, durable)).Info is not { NumPending: 0, NumAckPending: 0 })
                {
                    return false;
                }
            }
            catch (NatsJSApiException)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Pubblica una busta qualunque sul subject indicato (come farebbe il servizio che lo possiede), con un identificativo di deduplica opzionale.</summary>
    public async Task PublishAsync<T>(string subject, EventEnvelope<T> envelope, string? msgId = null)
    {
        var ack = await Js.PublishAsync(
            subject,
            JsonSerializer.SerializeToUtf8Bytes(envelope, ContractJson.Options),
            NatsRawSerializer<byte[]>.Default,
            msgId is null ? null : new NatsJSPubOpts { MsgId = msgId });
        if (ack.Error is { } error)
        {
            throw new NatsJSApiException(error);
        }
    }

    /// <summary>Il consumatore durevole esiste sullo stream <c>EVENTS</c>.</summary>
    public async Task<bool> ConsumerExistsAsync(string name)
    {
        try
        {
            await Js.GetConsumerAsync(EventNames.EventsStream, name);
            return true;
        }
        catch (NatsJSApiException)
        {
            return false;
        }
    }

    /// <summary>Riporta NATS a uno stato pulito tra gli scenari: nessun consumatore durevole, <c>EVENTS</c> e <c>DLQ</c> vuoti.</summary>
    public async Task ResetAsync()
    {
        foreach (var durable in AllDurables)
        {
            try
            {
                await Js.DeleteConsumerAsync(EventNames.EventsStream, durable);
            }
            catch (NatsJSApiException)
            {
                // Non esiste ancora.
            }
        }

        await Js.PurgeStreamAsync(EventNames.EventsStream, new StreamPurgeRequest());
        await Js.PurgeStreamAsync(EventNames.DlqStream, new StreamPurgeRequest());
    }
}
