using Microsoft.EntityFrameworkCore;
using Metrica.Contracts;
using Metrica.Messaging;

namespace Metrica.Ingestion.Strava;

/// <summary>
/// Validazione comune delle buste <c>ConnectionLinked</c> e <c>ConnectionRevoked</c> PRIMA di toccare il database: una busta non valida
/// lancia <see cref="EventValidationException"/> e il consumatore la manda in DLQ al primo tentativo. I messaggi riportano solo nomi di campo (REQ-034).
/// </summary>
internal static class ConnectionEventValidation
{
    private const int SupportedVersion = 1;

    public static void Validate<T>(EventEnvelope<T>? envelope, string expectedType, Func<T, string?> provider)
    {
        if (envelope is null)
        {
            throw new EventValidationException("La busta dell'evento e' nulla.");
        }

        if (envelope.Id == Guid.Empty)
        {
            throw new EventValidationException("L'Id della busta e' vuoto.");
        }

        if (envelope.UserId == Guid.Empty)
        {
            throw new EventValidationException("Lo UserId della busta e' vuoto.");
        }

        if (envelope.Version != SupportedVersion)
        {
            throw new EventValidationException($"La versione della busta non e' supportata (attesa {SupportedVersion}).");
        }

        if (!string.Equals(envelope.Type, expectedType, StringComparison.Ordinal))
        {
            throw new EventValidationException($"Il tipo della busta non e' {expectedType}.");
        }

        if (envelope.Data is null)
        {
            throw new EventValidationException("Data e' nulla.");
        }

        // L'istante ordina gli eventi (DEC-018): uno al di la' degli estremi del calendario bloccherebbe per sempre i successivi.
        if (envelope.OccurredAt <= DateTimeOffset.UnixEpoch || envelope.OccurredAt.Year >= 9000)
        {
            throw new EventValidationException("OccurredAt e' mancante o fuori intervallo.");
        }

        if (string.IsNullOrWhiteSpace(provider(envelope.Data)))
        {
            throw new EventValidationException("Provider e' nullo o vuoto.");
        }
    }

    public static bool IsStrava(string? provider) => string.Equals(provider, ConnectionProviders.Strava, StringComparison.Ordinal);

    public static void RequireTransaction(IngestionDbContext db, string handler)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                $"{handler} richiede la transazione del consumatore (nessuna transazione attiva sul contesto): "
                + "senza, le scritture sarebbero confermate una per una e un guasto a meta' lascerebbe dati a meta'.");
        }
    }
}

/// <summary>
/// Gestore di <c>ConnectionLinked</c> (T11, REQ-011; DEC-018): per il provider <c>strava</c>, se l'evento e' PIU' RECENTE di
/// <c>last_connection_event_at</c> (stessa precisione di <c>timestamptz</c>) avvia la sincronizzazione con <see cref="StravaSyncStarter"/>
/// (ammettendo lo stato <c>revoked</c>: un ricollegamento dopo la revoca riparte da zero, DEC-014) e porta avanti l'istante; evento ripetuto, uguale
/// o piu' vecchio: nessun effetto. Se una sincronizzazione e' gia' in corso, un evento piu' recente aggiorna solo l'istante (nessun secondo recupero).
/// Gli altri provider sono ignorati.
/// </summary>
/// <remarks>Gira nella transazione del consumatore (con la riga di inbox): senza una transazione attiva lancia <see cref="InvalidOperationException"/> prima di scrivere. Nessun log.</remarks>
public sealed class ConnectionLinkedHandler(IngestionDbContext db, StravaSyncStarter starter, TimeProvider clock) : IEventHandler<ConnectionLinked>
{
    /// <inheritdoc />
    public async Task HandleAsync(EventEnvelope<ConnectionLinked> envelope, CancellationToken ct)
    {
        ConnectionEventValidation.Validate(envelope, EventNames.ConnectionLinked, d => d.Provider);
        if (!ConnectionEventValidation.IsStrava(envelope.Data.Provider))
        {
            return;
        }

        ConnectionEventValidation.RequireTransaction(db, nameof(ConnectionLinkedHandler));

        var userId = envelope.UserId;
        var at = StoredInstants.Truncate(envelope.OccurredAt);
        var state = await ActivityJobSupport.LockSyncStateAsync(db, userId, clock.GetUtcNow(), ct);
        if (at <= state.LastConnectionEventAt)
        {
            return;
        }

        var started = await starter.StartAsync(userId, allowRevoked: true, connectionEventAt: at, ct);
        if (started.Outcome != SyncStartOutcome.Started)
        {
            // Sincronizzazione gia' in corso: nessun secondo recupero, ma l'evento e' applicato (un ConnectionRevoked piu' vecchio non deve vincere).
            await db.StravaSyncStates.Where(s => s.UserId == userId).ExecuteUpdateAsync(
                s => s.SetProperty(x => x.LastConnectionEventAt, at), ct);
        }
    }
}

/// <summary>
/// Gestore di <c>ConnectionRevoked</c> (T11, REQ-020; DEC-014, DEC-017, DEC-018): per il provider <c>strava</c> chiama <see cref="StravaSyncRevoker"/>
/// con l'<c>OccurredAt</c> dell'evento (vale solo se piu' recente dell'ultimo evento di collegamento) e l'<c>Id</c> della busta come identificativo
/// del trigger. Gli altri provider sono ignorati.
/// </summary>
/// <remarks>Gira nella transazione del consumatore; senza lancia <see cref="InvalidOperationException"/>. Nessun log.</remarks>
public sealed class ConnectionRevokedHandler(IngestionDbContext db, StravaSyncRevoker revoker) : IEventHandler<ConnectionRevoked>
{
    /// <inheritdoc />
    public async Task HandleAsync(EventEnvelope<ConnectionRevoked> envelope, CancellationToken ct)
    {
        ConnectionEventValidation.Validate(envelope, EventNames.ConnectionRevoked, d => d.Provider);
        if (!ConnectionEventValidation.IsStrava(envelope.Data.Provider))
        {
            return;
        }

        ConnectionEventValidation.RequireTransaction(db, nameof(ConnectionRevokedHandler));

        await revoker.RevokeAsync(envelope.UserId, envelope.Id.ToString("D"), envelope.OccurredAt, envelope.CorrelationId, ct);
    }
}
