namespace Metrica.Ingestion.Jobs;

/// <summary>
/// Gestore di un tipo di lavoro (uno per <see cref="Kind"/>). Si registra come servizio <c>scoped</c>: il worker ne risolve un'istanza in un
/// ambito nuovo per ogni lavoro. Un'eccezione non gestita e' un tentativo fallito (con backoff); per sospendere il lavoro per i limiti di
/// richieste si lancia <see cref="StravaRateLimitedException"/>, che non consuma il tentativo.
/// </summary>
public interface ISyncJobHandler
{
    /// <summary>Tipo di lavoro gestito (corrisponde a <see cref="SyncJob.Kind"/>).</summary>
    string Kind { get; }

    Task<JobResult> HandleAsync(SyncJob job, CancellationToken cancellationToken);
}

/// <summary>Esito di un lavoro riuscito o annullato (un fallimento e' un'eccezione).</summary>
public enum JobOutcome
{
    Succeeded,
    Cancelled,
}

/// <summary>Esito del gestore: <paramref name="Detail"/> e' <see cref="JobDetails.Published"/> o <see cref="JobDetails.Skipped"/> per i lavori di importazione.</summary>
public sealed record JobResult(JobOutcome Outcome, string? Detail = null)
{
    public static JobResult Succeeded(string? detail = null) => new(JobOutcome.Succeeded, detail);

    public static JobResult Cancelled() => new(JobOutcome.Cancelled);
}

/// <summary>Valori di <see cref="JobResult.Detail"/> dei lavori di importazione.</summary>
public static class JobDetails
{
    /// <summary>L'attivita' e' stata pubblicata (evento in outbox).</summary>
    public const string Published = "published";

    /// <summary>Nulla da pubblicare (attivita' invariata o gia' cancellata).</summary>
    public const string Skipped = "skipped";
}
