using Microsoft.EntityFrameworkCore;

namespace Metrica.Analytics;

/// <summary>Stato del ricalcolo di un utente: <c>idle</c> senza lavori aperti, <c>recomputing</c> altrimenti.</summary>
public enum RecomputeState
{
    Idle,
    Recomputing,
}

/// <summary>Risposta di <c>GET /status</c> (REQ-021): solo uno stato, un conteggio e la versione dell'algoritmo, nessun dato personale.</summary>
/// <param name="State"><c>idle</c> o <c>recomputing</c>.</param>
/// <param name="OpenJobs">Lavori di ricalcolo dell'utente in coda o in corso.</param>
/// <param name="AlgorithmVersion">Versione dell'algoritmo con cui si calcolano i risultati.</param>
public sealed record StatusResponse(RecomputeState State, int OpenJobs, int AlgorithmVersion);

/// <summary>
/// Stato del ricalcolo di un utente (REQ-021; DEC-010), riusabile dalle API di lettura per indicare «in aggiornamento» finche' esistono
/// lavori aperti. Legge soltanto (nessun blocco, READ COMMITTED) e ogni metodo riguarda SOLO l'utente indicato dal chiamante.
/// </summary>
public interface IRecomputeStatus
{
    /// <summary>Stato completo dell'utente.</summary>
    Task<StatusResponse> GetAsync(Guid userId, CancellationToken ct);

    /// <summary><c>true</c> se l'utente ha almeno un lavoro di ricalcolo in coda o in corso.</summary>
    Task<bool> IsRecomputingAsync(Guid userId, CancellationToken ct);
}

/// <inheritdoc />
internal sealed class RecomputeStatus(AnalyticsDbContext db, IAlgorithmVersionProvider versions) : IRecomputeStatus
{
    /// <inheritdoc />
    public async Task<StatusResponse> GetAsync(Guid userId, CancellationToken ct)
    {
        var open = await db.RecomputeJobs.AsNoTracking()
            .CountAsync(j => j.UserId == userId && (j.State == RecomputeJobStates.Queued || j.State == RecomputeJobStates.Running), ct);
        return new StatusResponse(open > 0 ? RecomputeState.Recomputing : RecomputeState.Idle, open, versions.Version);
    }

    /// <inheritdoc />
    public Task<bool> IsRecomputingAsync(Guid userId, CancellationToken ct) =>
        db.RecomputeJobs.AsNoTracking()
            .AnyAsync(j => j.UserId == userId && (j.State == RecomputeJobStates.Queued || j.State == RecomputeJobStates.Running), ct);
}
