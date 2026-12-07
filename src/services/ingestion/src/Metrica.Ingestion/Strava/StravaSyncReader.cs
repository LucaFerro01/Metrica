using Microsoft.EntityFrameworkCore;
using Metrica.Ingestion.Jobs;

namespace Metrica.Ingestion.Strava;

/// <summary>
/// Stato di sincronizzazione visibile all'utente (REQ-013, DEC-015, DEC-018). <c>Status</c> e' uno dei valori di <see cref="StravaSyncStatus"/>; «in
/// pausa» non e' uno stato: e' <paramref name="PausedUntil"/> valorizzato. Nessun token, scope, id di atleta, id di sincronizzazione o testo del server.
/// </summary>
/// <param name="Status"><c>not_started</c>, <c>running</c>, <c>completed</c>, <c>error</c> o <c>revoked</c>.</param>
/// <param name="FoundCount">Attivita' trovate nella finestra dalla sincronizzazione corrente.</param>
/// <param name="ImportedCount">Attivita' pubblicate (nuove o cambiate) dalla sincronizzazione corrente.</param>
/// <param name="FailedCount">Lavori falliti per sempre.</param>
/// <param name="ErrorCode"><c>reauth-required</c>, <c>missing-scope</c> o <c>backfill-failed</c> con stato <c>error</c>, altrimenti assente.</param>
/// <param name="LastSyncedAt">Ultima volta che una sincronizzazione e' arrivata a <c>completed</c>.</param>
/// <param name="PausedUntil">Fino a quando i limiti di richieste di Strava tengono ferma la sincronizzazione (calcolato in lettura), altrimenti assente.</param>
public sealed record StravaSyncResponse(
    string Status,
    int FoundCount,
    int ImportedCount,
    int FailedCount,
    string? ErrorCode,
    DateTimeOffset? LastSyncedAt,
    DateTimeOffset? PausedUntil);

/// <summary>
/// Legge lo stato di sincronizzazione di UN utente (quello passato: l'API usa solo l'utente della sessione). Un utente senza riga e' <c>not_started</c>
/// con zeri (la lettura non crea righe). <c>PausedUntil</c> e' quello del limitatore globale (<see cref="StravaRateLimiter.GetPausedUntilAsync"/>), solo se la
/// sincronizzazione e' <c>running</c> e l'utente ha lavori in coda (DEC-018).
/// </summary>
public sealed class StravaSyncReader(IngestionDbContext db, StravaRateLimiter limiter)
{
    public async Task<StravaSyncResponse> ReadAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var state = await db.StravaSyncStates.AsNoTracking()
            .Where(s => s.UserId == userId)
            .Select(s => new { s.Status, s.FoundCount, s.ImportedCount, s.FailedCount, s.ErrorCode, s.LastSyncedAt })
            .SingleOrDefaultAsync(cancellationToken);
        if (state is null)
        {
            return new StravaSyncResponse(StravaSyncStatus.NotStarted, 0, 0, 0, null, null, null);
        }

        DateTimeOffset? pausedUntil = null;
        if (state.Status == StravaSyncStatus.Running
            && await db.SyncJobs.AsNoTracking().AnyAsync(j => j.UserId == userId && j.State == SyncJobStates.Queued, cancellationToken))
        {
            pausedUntil = await limiter.GetPausedUntilAsync(cancellationToken);
        }

        return new StravaSyncResponse(
            state.Status,
            state.FoundCount,
            state.ImportedCount,
            state.FailedCount,
            state.Status == StravaSyncStatus.Error ? state.ErrorCode : null,
            state.LastSyncedAt,
            pausedUntil);
    }
}
