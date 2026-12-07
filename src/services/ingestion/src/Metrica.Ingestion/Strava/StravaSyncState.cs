namespace Metrica.Ingestion.Strava;

/// <summary>
/// Stato di sincronizzazione Strava di un utente (tabella <c>strava_sync_state</c>, DEC-018). La logica che lo aggiorna e' dei
/// task successivi (T10, T11): qui c'e' solo la forma dei dati.
/// </summary>
public sealed class StravaSyncState
{
    public Guid UserId { get; set; }

    /// <summary>Sincronizzazione corrente: i lavori di recupero la portano, quelli del webhook no.</summary>
    public Guid? SyncId { get; set; }

    /// <summary>Uno dei valori di <see cref="StravaSyncStatus"/>.</summary>
    public required string Status { get; set; }

    public string? ErrorCode { get; set; }

    public DateTimeOffset WindowStart { get; set; }

    /// <summary>Estremo fisso del recupero (parametro <c>before</c>): la paginazione non salta attivita' con lo stesso secondo.</summary>
    public DateTimeOffset WindowEnd { get; set; }

    public int NextPage { get; set; } = 1;

    public int FoundCount { get; set; }

    public int ImportedCount { get; set; }

    public int FailedCount { get; set; }

    /// <summary>Istante (<c>OccurredAt</c>) dell'ultimo evento di collegamento applicato: gli eventi piu' vecchi si ignorano.</summary>
    public DateTimeOffset LastConnectionEventAt { get; set; }

    public DateTimeOffset? LastSyncedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Valori di <see cref="StravaSyncState.Status"/> (DEC-018).</summary>
public static class StravaSyncStatus
{
    public const string NotStarted = "not_started";

    public const string Running = "running";

    public const string Completed = "completed";

    public const string Error = "error";

    public const string Revoked = "revoked";
}
