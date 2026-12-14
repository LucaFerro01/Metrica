namespace Metrica.Analytics;

// Entita' dello schema introdotte con la migrazione iniziale; gli endpoint e i calcoli che le usano arrivano con i task successivi.
// Contengono dati sulla salute (profilo, soglie, metriche): mai nei log.

/// <summary>Valore del profilo fisiologico con la data da cui vale (storico).</summary>
public sealed class ProfileValue
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public required string Kind { get; set; }

    public DateOnly ValidFrom { get; set; }

    public double? ValueNumber { get; set; }

    public string? ValueText { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Confini di zona scelti dall'atleta per una metrica.</summary>
public sealed class ZoneOverride
{
    public Guid UserId { get; set; }

    public required string Metric { get; set; }

    public required double[] Boundaries { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Costanti di carico dell'atleta (giorni di CTL e ATL).</summary>
public sealed class LoadSetting
{
    public Guid UserId { get; set; }

    public int CtlDays { get; set; } = 42;

    public int AtlDays { get; set; } = 7;
}

/// <summary>Proposta di soglia (FTP, FC massima osservata) in attesa, confermata, rifiutata o superata.</summary>
public sealed class ThresholdProposal
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public required string Kind { get; set; }

    public double ValueNumber { get; set; }

    /// <summary>Dati su cui si basa la stima (JSON, colonna <c>jsonb</c>).</summary>
    public required string Basis { get; set; }

    public required string BasisHash { get; set; }

    public required string Confidence { get; set; }

    /// <summary><c>pending|confirmed|rejected|superseded</c>.</summary>
    public required string Status { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? DecidedAt { get; set; }
}
