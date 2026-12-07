using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Metrica.Ingestion.Jobs;

namespace Metrica.Ingestion.Strava;

/// <summary>Tipo e costruzione del lavoro <c>webhook_event</c>: il payload ha solo l'id della riga di <c>webhook_events</c> e se e' una revoca.</summary>
public static class StravaWebhookJobs
{
    /// <summary>Elabora un evento del webhook ricevuto (<see cref="WebhookEventHandler"/>).</summary>
    public const string WebhookEventKind = "webhook_event";

    /// <summary>Lavoro ad alta priorita', senza utente (si risolve nel lavoro: DEC-004) e senza sincronizzazione (DEC-018); nessuna deduplica (un evento, un lavoro).</summary>
    public static NewSyncJob WebhookEvent(Guid eventId, bool deauthorized) =>
        new(
            WebhookEventKind,
            JsonSerializer.Serialize(new Dictionary<string, object> { ["eventId"] = eventId, ["deauthorized"] = deauthorized }),
            SyncJobPriority.High);

    internal static (Guid EventId, bool Deauthorized) ReadPayload(SyncJob job)
    {
        try
        {
            using var document = JsonDocument.Parse(job.Payload);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("eventId", out var id) && id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var eventId))
            {
                var deauthorized = root.TryGetProperty("deauthorized", out var flag) && flag.ValueKind == JsonValueKind.True;
                return (eventId, deauthorized);
            }
        }
        catch (JsonException)
        {
            // messaggio fisso sotto: mai il contenuto
        }

        throw new InvalidOperationException("Payload del lavoro non valido (eventId).");
    }
}

/// <summary>
/// Gestore del lavoro <c>webhook_event</c> (T12; REQ-005, REQ-009, REQ-020; DEC-004, DEC-019). Risolve l'atleta in utente chiedendo a <c>identity</c>
/// (<see cref="IIdentityTokenClient.FindUserByAthleteAsync"/>) e smista:
/// <list type="bullet">
/// <item>atleta non collegato: evento scartato (<c>processed_at</c> valorizzato, nessun lavoro);</item>
/// <item><c>activity</c> <c>create</c>/<c>update</c>: <c>activity_fetch</c> ad alta priorita', dedup <c>activity:&lt;id&gt;</c>, senza sync_id;</item>
/// <item><c>activity</c> <c>delete</c>: <c>activity_delete</c> con l'istante di cancellazione fissato ora nel payload;</item>
/// <item><c>athlete</c> <c>update</c> con <c>authorized=false</c>: revoca di T11 (<c>triggerId</c> = id dell'evento, senza ordine di collegamento) e poi
/// <c>POST /internal/strava/deauthorized</c> (DEC-019);</item>
/// <item>ogni altro evento: marcato elaborato, nessun effetto.</item>
/// </list>
/// <c>processed_at</c> si scrive a fine elaborazione (per i lavori accodati, nella stessa transazione dell'accodamento). Un errore di <c>identity</c>
/// (<see cref="IdentityClientException"/>) e' un tentativo fallito con backoff: l'evento resta in <c>webhook_events</c> non elaborato e non si perde.
/// La revoca vale solo se NON c'e' un ricollegamento piu' recente dell'evento (<c>received_at</c> contro <c>last_connection_event_at</c>, sotto lock): in quel
/// caso ne' revoca ne' <c>deauthorized</c>. Se un tentativo cade dopo la revoca ma prima di <c>deauthorized</c>, il successivo ripete la revoca (senza
/// ricollegamenti nel frattempo e' un nuovo passaggio dello stesso effetto: stesso id di envelope, nessun secondo evento) e poi <c>deauthorized</c>; se invece
/// l'utente si e' ricollegato nel frattempo il ritentativo salta tutto.
/// Nessun log, nessun dato oltre agli identificativi.
/// </summary>
public sealed class WebhookEventHandler(
    IngestionDbContext db,
    SyncJobQueue queue,
    IIdentityTokenClient identity,
    StravaSyncRevoker revoker,
    TimeProvider clock) : ISyncJobHandler
{
    public string Kind => StravaWebhookJobs.WebhookEventKind;

    public async Task<JobResult> HandleAsync(SyncJob job, CancellationToken cancellationToken)
    {
        var (eventId, deauthorized) = StravaWebhookJobs.ReadPayload(job);
        var row = await db.WebhookEvents.AsNoTracking().SingleOrDefaultAsync(e => e.Id == eventId, cancellationToken);
        if (row is null || row.ProcessedAt is not null)
        {
            return JobResult.Succeeded(JobDetails.Skipped);   // riga assente o gia' elaborata (retry dopo il commit)
        }

        var userId = await identity.FindUserByAthleteAsync(row.OwnerId, cancellationToken);
        if (userId is not { } user)
        {
            await MarkProcessedAsync(eventId, cancellationToken);
            return JobResult.Succeeded(JobDetails.Skipped);
        }

        switch (row.ObjectType, row.AspectType)
        {
            case ("activity", "create" or "update"):
                await EnqueueAndMarkAsync(eventId, StravaImportJobs.Fetch(user, row.ObjectId, null, SyncJobPriority.High), cancellationToken);
                break;

            case ("activity", "delete"):
                await EnqueueAndMarkAsync(eventId, StravaImportJobs.Delete(user, row.ObjectId, clock.GetUtcNow()), cancellationToken);
                break;

            case ("athlete", "update") when deauthorized:
                if (await RevokeUnlessRelinkedAsync(user, row, cancellationToken))
                {
                    await identity.MarkDeauthorizedAsync(row.OwnerId, cancellationToken);   // fuori dalla transazione: chiamata di rete
                }

                await MarkProcessedAsync(eventId, cancellationToken);
                break;

            default:
                await MarkProcessedAsync(eventId, cancellationToken);
                return JobResult.Succeeded(JobDetails.Skipped);
        }

        return JobResult.Succeeded();
    }

    /// <summary>
    /// Sotto il lock di riga di <c>strava_sync_state</c>: se esiste un collegamento PIU' RECENTE dell'evento (<c>last_connection_event_at</c> contro
    /// <c>received_at</c>, al microsecondo) la revoca e' superata (l'utente si e' ricollegato) e non si fa nulla; altrimenti revoca nella stessa transazione.
    /// Senza riga di stato il lock la crea con l'epoca Unix e la revoca vale. Restituisce se si deve segnare la connessione in identity.
    /// </summary>
    private async Task<bool> RevokeUnlessRelinkedAsync(Guid user, WebhookEvent row, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var state = await ActivityJobSupport.LockSyncStateAsync(db, user, clock.GetUtcNow(), cancellationToken);
        if (state.LastConnectionEventAt > StoredInstants.Truncate(row.ReceivedAt))
        {
            await transaction.CommitAsync(cancellationToken);   // conserva la riga creata dal lock
            return false;
        }

        await revoker.RevokeAsync(user, row.Id.ToString(), null, row.Id, cancellationToken);   // si unisce alla transazione
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async Task EnqueueAndMarkAsync(Guid eventId, NewSyncJob next, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await queue.EnqueueAsync(next, cancellationToken);   // null se c'e' gia' un lavoro in coda con la stessa chiave: fa gia' lo stesso compito
        await MarkProcessedAsync(eventId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task MarkProcessedAsync(Guid eventId, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        await db.WebhookEvents.Where(e => e.Id == eventId && e.ProcessedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.ProcessedAt, now), cancellationToken);
    }
}

/// <summary>Registrazione del webhook di Strava: ricezione, gestore del lavoro <c>webhook_event</c> e funzione di revoca.</summary>
public static class StravaWebhookServiceCollectionExtensions
{
    /// <summary>
    /// Registra <see cref="WebhookIntake"/> e <see cref="WebhookEventHandler"/> come <see cref="ISyncJobHandler"/> (scoped): da qui il tipo
    /// <c>webhook_event</c> ha un gestore e puo' essere accodato. Richiede <c>AddSyncJobs</c>, <c>AddStravaClients</c>, <c>AddStravaImportJobs</c>
    /// (per <c>activity_fetch</c> e <c>activity_delete</c>) e <c>AddOutbox&lt;IngestionDbContext&gt;</c>. Il worker resta inerte con <c>Sync:Enabled=false</c>.
    /// </summary>
    public static IServiceCollection AddStravaWebhook(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<StravaSyncRevoker>();
        services.TryAddScoped<WebhookIntake>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ISyncJobHandler, WebhookEventHandler>());
        return services;
    }
}
