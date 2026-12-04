using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Metrica.Ingestion.Jobs;

/// <summary>Nuovo lavoro da accodare.</summary>
/// <param name="Kind">Tipo di lavoro (al massimo 32 caratteri).</param>
/// <param name="Payload">JSON del lavoro: solo identificativi, mai token o contenuti.</param>
/// <param name="Priority">Vedi <see cref="SyncJobPriority"/>.</param>
/// <param name="UserId">Proprietario (assente: il lavoro non si annulla per utente).</param>
/// <param name="SyncId">Sincronizzazione di cui fa parte (assente per i lavori del webhook).</param>
/// <param name="DedupKey">Se un lavoro <c>queued</c> ha gia' questa chiave il nuovo non si accoda.</param>
/// <param name="NotBefore">Non prima di questo istante (predefinito: subito).</param>
public sealed record NewSyncJob(
    string Kind,
    string Payload,
    short Priority,
    Guid? UserId = null,
    Guid? SyncId = null,
    string? DedupKey = null,
    DateTimeOffset? NotBefore = null);

/// <summary>Esito di <see cref="SyncJobQueue.FailAsync"/>.</summary>
public enum JobFailResult
{
    /// <summary>Tornato in coda con backoff.</summary>
    WillRetry,

    /// <summary>Tentativi esauriti: stato <c>failed</c>.</summary>
    FailedPermanently,

    /// <summary>
    /// Sarebbe tornato in coda ma ce n'e' gia' uno <c>queued</c> con la stessa chiave di deduplica: chiuso <c>cancelled</c> con codice
    /// <c>superseded</c> (chiusura definitiva: chi chiama deve notificare <see cref="IJobLifecycle"/> con <see cref="JobFinish.Cancelled"/>).
    /// </summary>
    Superseded,

    /// <summary>Il lavoro non e' piu' del chiamante (lease scaduto e ripreso, oppure annullato): nulla e' cambiato.</summary>
    LeaseLost,
}

/// <summary>Esito di <see cref="SyncJobQueue.DeferAsync"/>.</summary>
public enum JobRequeueResult
{
    /// <summary>Tornato in coda.</summary>
    Requeued,

    /// <summary>Chiuso <c>cancelled/superseded</c> perche' ne esiste gia' uno <c>queued</c> con la stessa chiave (vedi <see cref="JobFailResult.Superseded"/>).</summary>
    Superseded,

    /// <summary>Il lavoro non e' piu' del chiamante: nulla e' cambiato.</summary>
    LeaseLost,
}

/// <summary>
/// Coda durevole dei lavori (tabella <c>sync_jobs</c>, DEC-006). Un'istanza usa il <see cref="IngestionDbContext"/> del suo ambito:
/// se il chiamante ha una transazione aperta sul contesto, le operazioni ne fanno parte (T10 accoda insieme allo stato).
/// </summary>
/// <remarks>
/// <para>Il tentativo in corso (<see cref="SyncJob.Attempts"/> letto alla prenotazione) funge da gettone del lease: ogni chiusura,
/// rinnovo o rinvio agisce solo se il lavoro e' ancora <c>running</c> con quello stesso numero di tentativo; altrimenti il lavoro e'
/// passato a un altro worker o e' stato annullato e l'operazione non cambia nulla (restituisce <c>false</c>/<c>LeaseLost</c>).</para>
/// <para>Il tempo viene dall'orologio iniettato, non da <c>now()</c> del database, cosi' i test controllano scadenze e backoff.</para>
/// <para>Se un lavoro <c>running</c> tornerebbe in coda quando ce n'e' gia' uno <c>queued</c> con la stessa chiave di deduplica, si chiude
/// come <c>cancelled</c> con codice <c>superseded</c> (il lavoro in coda svolge gia' lo stesso compito) e l'esito lo segnala
/// (<see cref="JobFailResult.Superseded"/>, <see cref="JobRequeueResult.Superseded"/>): e' una chiusura definitiva, quindi il worker
/// notifica l'hook di fine lavoro. Vale anche se la corsa con un accodamento concorrente fa scattare l'indice univoco (23505): si
/// ripiega sulla stessa chiusura, con un savepoint se il chiamante ha una transazione aperta.</para>
/// </remarks>
public sealed class SyncJobQueue(IngestionDbContext db, TimeProvider clock, IOptions<SyncOptions> options)
{
    private const string Columns =
        "id, user_id, sync_id, kind, payload, priority, state, attempts, next_attempt_at, locked_until, dedup_key, last_error_code, created_at";

    private const string Guard = "id = @id AND state = 'running' AND attempts = @attempts";

    private const string SavepointName = "requeue_job";

    private const string AliasedGuard = "j.id = @id AND j.state = 'running' AND j.attempts = @attempts";

    /// <summary>Accoda il lavoro; restituisce il suo id, o <c>null</c> se un lavoro <c>queued</c> ha la stessa chiave di deduplica.</summary>
    public async Task<Guid?> EnqueueAsync(NewSyncJob job, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        var now = clock.GetUtcNow();
        var id = Guid.NewGuid();

        var inserted = await ExecuteAsync(
            """
            INSERT INTO ingestion.sync_jobs
                (id, user_id, sync_id, kind, payload, priority, state, attempts, next_attempt_at, dedup_key, created_at)
            VALUES (@id, @user, @sync, @kind, @payload, @priority, 'queued', 0, @next, @dedup, @now)
            ON CONFLICT (dedup_key) WHERE state = 'queued' DO NOTHING
            """,
            cancellationToken,
            ("id", id), ("user", job.UserId), ("sync", job.SyncId), ("kind", job.Kind), ("payload", job.Payload),
            ("priority", job.Priority), ("next", job.NotBefore ?? now), ("dedup", job.DedupKey), ("now", now));

        return inserted == 1 ? id : null;
    }

    /// <summary>
    /// Prenota il prossimo lavoro: in coda e scaduto, oppure in corso con il lease scaduto; per priorita' e poi per istante.
    /// Una sola istruzione con <c>FOR UPDATE SKIP LOCKED</c>: due worker non prendono mai lo stesso lavoro. Incrementa i tentativi.
    /// </summary>
    public async Task<SyncJob?> LeaseAsync(CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        var jobs = await QueryAsync(
            $"""
            UPDATE ingestion.sync_jobs
            SET state = 'running', attempts = attempts + 1, locked_until = @until
            WHERE id = (
                SELECT id FROM ingestion.sync_jobs
                WHERE (state = 'queued' AND next_attempt_at <= @now) OR (state = 'running' AND locked_until <= @now)
                ORDER BY priority, next_attempt_at
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING {Columns}
            """,
            cancellationToken,
            ("until", now.AddSeconds(options.Value.LeaseSeconds)), ("now", now));
        return jobs.SingleOrDefault();
    }

    /// <summary>Estende il lease del lavoro in corso di un'altra <c>LeaseSeconds</c>.</summary>
    public async Task<bool> RenewAsync(SyncJob job, CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            $"UPDATE ingestion.sync_jobs SET locked_until = @until WHERE {Guard}",
            cancellationToken,
            ("until", clock.GetUtcNow().AddSeconds(options.Value.LeaseSeconds)), ("id", job.Id), ("attempts", job.Attempts)) == 1;

    /// <summary>Chiude il lavoro come riuscito.</summary>
    public Task<bool> CompleteAsync(SyncJob job, CancellationToken cancellationToken = default) =>
        CloseAsync(job, SyncJobStates.Succeeded, null, cancellationToken);

    /// <summary>Chiude il lavoro come annullato (l'handler ha dichiarato <see cref="JobOutcome.Cancelled"/>).</summary>
    public Task<bool> CancelClaimedAsync(SyncJob job, CancellationToken cancellationToken = default) =>
        CloseAsync(job, SyncJobStates.Cancelled, null, cancellationToken);

    /// <summary>
    /// Registra un tentativo fallito: con backoff esponenziale (<c>BackoffBaseSeconds</c> x 2^(tentativo-1), al massimo
    /// <c>BackoffMaxSeconds</c>) torna in coda; esauriti i <c>MaxAttempts</c> passa a <c>failed</c>.
    /// </summary>
    /// <param name="job">Il lavoro prenotato.</param>
    /// <param name="errorCode">Codice breve (tipo di eccezione o codice fisso): mai un messaggio.</param>
    /// <param name="cancellationToken">Annullamento.</param>
    public async Task<JobFailResult> FailAsync(SyncJob job, string errorCode, CancellationToken cancellationToken = default)
    {
        var code = errorCode.Length > 64 ? errorCode[..64] : errorCode;
        if (job.Attempts >= options.Value.MaxAttempts)
        {
            return await CloseAsync(job, SyncJobStates.Failed, code, cancellationToken)
                ? JobFailResult.FailedPermanently
                : JobFailResult.LeaseLost;
        }

        return await RequeueAsync(job, clock.GetUtcNow().Add(Backoff(job.Attempts)), restoreAttempt: false, code, cancellationToken) switch
        {
            JobRequeueResult.Requeued => JobFailResult.WillRetry,
            JobRequeueResult.Superseded => JobFailResult.Superseded,
            _ => JobFailResult.LeaseLost,
        };
    }

    /// <summary>Chiude subito il lavoro come <c>failed</c> senza altri tentativi (tipo sconosciuto, tentativi gia' esauriti).</summary>
    public Task<bool> FailPermanentlyAsync(SyncJob job, string errorCode, CancellationToken cancellationToken = default) =>
        CloseAsync(job, SyncJobStates.Failed, errorCode.Length > 64 ? errorCode[..64] : errorCode, cancellationToken);

    /// <summary>Rimette il lavoro in coda non prima di <paramref name="until"/> SENZA consumare il tentativo (pausa per i limiti, arresto).</summary>
    public Task<JobRequeueResult> DeferAsync(SyncJob job, DateTimeOffset until, CancellationToken cancellationToken = default) =>
        RequeueAsync(job, until, restoreAttempt: true, errorCode: null, cancellationToken);

    /// <summary>
    /// Annulla i lavori <c>queued</c> e <c>running</c> dell'utente (revoca del collegamento); i lavori senza utente non si toccano.
    /// Un lavoro in corso annullato non si potra' piu' chiudere come riuscito (vedi le note della classe). Restituisce quanti.
    /// </summary>
    public async Task<int> CancelForUserAsync(Guid userId, CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            "UPDATE ingestion.sync_jobs SET state = 'cancelled', locked_until = NULL WHERE user_id = @user AND state IN ('queued', 'running')",
            cancellationToken,
            ("user", userId));

    /// <summary>
    /// Annulla i lavori <c>queued</c> e <c>running</c> dell'utente che portano un <c>sync_id</c> (una sincronizzazione vecchia che riparte da zero);
    /// i lavori del webhook e quelli senza utente non si toccano. Restituisce quanti.
    /// </summary>
    public async Task<int> CancelSyncJobsForUserAsync(Guid userId, CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            "UPDATE ingestion.sync_jobs SET state = 'cancelled', locked_until = NULL WHERE user_id = @user AND sync_id IS NOT NULL AND state IN ('queued', 'running')",
            cancellationToken,
            ("user", userId));

    /// <summary>Legge il lavoro dal database (senza tracciarlo).</summary>
    public async Task<SyncJob?> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
        (await QueryAsync($"SELECT {Columns} FROM ingestion.sync_jobs WHERE id = @id", cancellationToken, ("id", id))).SingleOrDefault();

    /// <summary>Attesa prima del tentativo successivo a quello numero <paramref name="attempt"/>.</summary>
    internal TimeSpan Backoff(int attempt)
    {
        var o = options.Value;
        var exponent = Math.Clamp(attempt - 1, 0, 30);
        var seconds = Math.Min((double)o.BackoffMaxSeconds, o.BackoffBaseSeconds * Math.Pow(2, exponent));
        return TimeSpan.FromSeconds(seconds);
    }

    private async Task<bool> CloseAsync(SyncJob job, string state, string? errorCode, CancellationToken cancellationToken) =>
        await ExecuteAsync(
            $"UPDATE ingestion.sync_jobs SET state = @state, locked_until = NULL, last_error_code = COALESCE(@error, last_error_code) WHERE {Guard}",
            cancellationToken,
            ("state", state), ("error", errorCode), ("id", job.Id), ("attempts", job.Attempts)) == 1;

    private async Task<JobRequeueResult> RequeueAsync(
        SyncJob job, DateTimeOffset notBefore, bool restoreAttempt, string? errorCode, CancellationToken cancellationToken)
    {
        // Con una transazione del chiamante aperta, un errore dell'indice univoco la renderebbe inutilizzabile: si protegge con un savepoint.
        var transaction = db.Database.CurrentTransaction;
        if (transaction is not null)
        {
            await transaction.CreateSavepointAsync(SavepointName, cancellationToken);
        }

        try
        {
            var state = await ScalarStringAsync(
                $"""
                UPDATE ingestion.sync_jobs j
                SET state = CASE
                        WHEN j.dedup_key IS NOT NULL AND EXISTS (
                            SELECT 1 FROM ingestion.sync_jobs o WHERE o.dedup_key = j.dedup_key AND o.state = 'queued' AND o.id <> j.id)
                        THEN 'cancelled' ELSE 'queued' END,
                    last_error_code = CASE
                        WHEN j.dedup_key IS NOT NULL AND EXISTS (
                            SELECT 1 FROM ingestion.sync_jobs o WHERE o.dedup_key = j.dedup_key AND o.state = 'queued' AND o.id <> j.id)
                        THEN 'superseded' ELSE COALESCE(@error, j.last_error_code) END,
                    next_attempt_at = @next,
                    locked_until = NULL,
                    attempts = CASE WHEN @restore THEN j.attempts - 1 ELSE j.attempts END
                WHERE {AliasedGuard}
                RETURNING j.state
                """,
                cancellationToken,
                ("error", errorCode), ("next", notBefore), ("restore", restoreAttempt), ("id", job.Id), ("attempts", job.Attempts));

            return state switch
            {
                null => JobRequeueResult.LeaseLost,
                SyncJobStates.Queued => JobRequeueResult.Requeued,
                _ => JobRequeueResult.Superseded,
            };
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            // Corsa: un accodamento concorrente con la stessa chiave si e' confermato tra il controllo EXISTS e la UPDATE.
            if (transaction is not null)
            {
                await transaction.RollbackToSavepointAsync(SavepointName, cancellationToken);
            }

            return await CloseAsync(job, SyncJobStates.Cancelled, "superseded", cancellationToken)
                ? JobRequeueResult.Superseded
                : JobRequeueResult.LeaseLost;
        }
    }

    private async Task<string?> ScalarStringAsync(string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        await using var command = await OpenCommandAsync(sql, parameters, cancellationToken);
        try
        {
            return await command.ExecuteScalarAsync(cancellationToken) as string;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private async Task<int> ExecuteAsync(string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        await using var command = await OpenCommandAsync(sql, parameters, cancellationToken);
        try
        {
            return await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private async Task<List<SyncJob>> QueryAsync(string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        await using var command = await OpenCommandAsync(sql, parameters, cancellationToken);
        try
        {
            var jobs = new List<SyncJob>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                jobs.Add(Map(reader));
            }

            return jobs;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private async Task<NpgsqlCommand> OpenCommandAsync(string sql, (string Name, object? Value)[] parameters, CancellationToken cancellationToken)
    {
        await db.Database.OpenConnectionAsync(cancellationToken);
        var command = ((NpgsqlConnection)db.Database.GetDbConnection()).CreateCommand();
        command.CommandText = sql;
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction() as NpgsqlTransaction;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private static SyncJob Map(DbDataReader r) => new()
    {
        Id = r.GetGuid(0),
        UserId = r.IsDBNull(1) ? null : r.GetGuid(1),
        SyncId = r.IsDBNull(2) ? null : r.GetGuid(2),
        Kind = r.GetString(3),
        Payload = r.GetString(4),
        Priority = r.GetInt16(5),
        State = r.GetString(6),
        Attempts = r.GetInt32(7),
        NextAttemptAt = r.GetFieldValue<DateTimeOffset>(8),
        LockedUntil = r.IsDBNull(9) ? null : r.GetFieldValue<DateTimeOffset>(9),
        DedupKey = r.IsDBNull(10) ? null : r.GetString(10),
        LastErrorCode = r.IsDBNull(11) ? null : r.GetString(11),
        CreatedAt = r.GetFieldValue<DateTimeOffset>(12),
    };
}
