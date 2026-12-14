namespace Metrica.Analytics;

/// <summary>Risultati salvati per un'attivita' (stessa chiave di <see cref="StoredActivity.Id"/>); si tolgono con lei (ON DELETE CASCADE).</summary>
public sealed class ActivityMetric
{
    /// <summary>Identificatore in <c>analytics</c> dell'attivita' (<see cref="StoredActivity.Id"/>), non quello di <c>activities</c>.</summary>
    public Guid ActivityId { get; set; }

    public Guid UserId { get; set; }

    public int AlgorithmVersion { get; set; }

    public DateTimeOffset ComputedAt { get; set; }

    /// <summary>Giorno UTC dell'inizio dell'attivita'.</summary>
    public DateOnly Day { get; set; }

    public required string Sport { get; set; }

    public double? Tss { get; set; }

    public string? TssMethod { get; set; }

    public double? NormalizedPower { get; set; }

    public double? IntensityFactor { get; set; }

    public double? PacePer100m { get; set; }

    public double? Vo2maxSample { get; set; }

    public string? Vo2maxMethod { get; set; }

    public double? EnergyKj { get; set; }

    public string? EnergyMethod { get; set; }

    /// <summary>JSON (<c>jsonb</c>): tempo nelle zone.</summary>
    public required string ZoneSeconds { get; set; }

    /// <summary>JSON (<c>jsonb</c>): metriche omesse con il motivo.</summary>
    public required string Omitted { get; set; }

    /// <summary>JSON (<c>jsonb</c>): anomalie rilevate.</summary>
    public required string Anomalies { get; set; }
}

/// <summary>Miglior sforzo di un'attivita' per tipo e finestra; si toglie con lei (ON DELETE CASCADE).</summary>
public sealed class BestEffort
{
    /// <summary>Identificatore in <c>analytics</c> dell'attivita' (<see cref="StoredActivity.Id"/>).</summary>
    public Guid ActivityId { get; set; }

    public required string Kind { get; set; }

    public required string WindowKey { get; set; }

    public Guid UserId { get; set; }

    public required string Sport { get; set; }

    public double Value { get; set; }
}

/// <summary>Lavoro di ricalcolo in background per utente e intervallo, a lotti con cursore.</summary>
public sealed class RecomputeJob
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public required string Reason { get; set; }

    public DateOnly? FromDate { get; set; }

    public DateOnly? ToDate { get; set; }

    public int AlgorithmVersion { get; set; }

    /// <summary><c>queued|running|completed|failed</c>.</summary>
    public required string State { get; set; }

    public DateTimeOffset? CursorStartTime { get; set; }

    public Guid? CursorActivityId { get; set; }

    public int ProcessedCount { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
