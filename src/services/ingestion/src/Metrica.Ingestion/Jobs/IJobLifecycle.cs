namespace Metrica.Ingestion.Jobs;

/// <summary>Chiusura definitiva di un lavoro (non un tentativo): riuscito, fallito per sempre o annullato.</summary>
public abstract record JobFinish
{
    private JobFinish()
    {
    }

    /// <summary>Lavoro riuscito; <paramref name="Detail"/> e' quello di <see cref="JobResult"/>.</summary>
    public sealed record Succeeded(string? Detail) : JobFinish;

    /// <summary>Tentativi esauriti (o tipo di lavoro sconosciuto).</summary>
    public sealed record FailedPermanently : JobFinish;

    /// <summary>L'handler ha dichiarato il lavoro annullato.</summary>
    public sealed record Cancelled : JobFinish;
}

/// <summary>
/// Hook di fine lavoro (DEC-018). Il worker lo chiama <b>solo alla chiusura definitiva</b> (mai a ogni tentativo), nella stessa
/// transazione che chiude il lavoro: se l'hook lancia, la chiusura e' annullata e il lavoro resta in corso fino alla scadenza del lease.
/// L'implementazione di default non fa nulla; T10 la sostituisce per i conteggi della sincronizzazione.
/// </summary>
public interface IJobLifecycle
{
    Task OnFinishedAsync(SyncJob job, JobFinish finish, CancellationToken cancellationToken);
}

/// <summary>Implementazione di default di <see cref="IJobLifecycle"/>.</summary>
internal sealed class NoOpJobLifecycle : IJobLifecycle
{
    public Task OnFinishedAsync(SyncJob job, JobFinish finish, CancellationToken cancellationToken) => Task.CompletedTask;
}
