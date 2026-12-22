namespace Metrica.TrainingPlan;

/// <summary>Entita' con proprietario: ogni riga appartiene a un utente (<c>user_id</c>); l'isolamento si fa esplicitamente nelle query (<see cref="UserScope.ForUser"/>).</summary>
public interface IUserOwned
{
    Guid UserId { get; }
}

/// <summary>Entita' con token di concorrenza <c>version</c>, incrementato da <see cref="TrainingPlanDbContext"/> a ogni modifica.</summary>
public interface IVersioned
{
    int Version { get; set; }
}

/// <summary>Template di allenamento (<c>workout_templates</c>). <see cref="Document"/> e' il JSON del documento, scritto e letto dal Core.</summary>
public sealed class WorkoutTemplate : IUserOwned, IVersioned
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary><c>run</c>, <c>ride</c>, <c>swim</c> o <c>multisport</c> (vincolo CHECK).</summary>
    public string Sport { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>Documento JSON (colonna <c>jsonb</c>).</summary>
    public string Document { get; set; } = string.Empty;

    public int SchemaVersion { get; set; }

    public int Version { get; set; } = 1;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Piano periodizzato (<c>plans</c>).</summary>
public sealed class Plan : IUserOwned, IVersioned
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary><c>run</c>, <c>ride</c>, <c>swim</c> o <c>multisport</c> (vincolo CHECK).</summary>
    public string Sport { get; set; } = string.Empty;

    public string? GoalName { get; set; }

    public DateOnly? GoalDate { get; set; }

    public DateOnly? StartDate { get; set; }

    /// <summary>Documento JSON (colonna <c>jsonb</c>).</summary>
    public string Document { get; set; } = string.Empty;

    public int SchemaVersion { get; set; }

    public int Version { get; set; } = 1;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Voce del calendario (<c>calendar_entries</c>): snapshot del documento di un allenamento in un giorno.</summary>
public sealed class CalendarEntry : IUserOwned, IVersioned
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public DateOnly Day { get; set; }

    /// <summary><c>run</c>, <c>ride</c>, <c>swim</c> o <c>multisport</c> (vincolo CHECK).</summary>
    public string Sport { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    /// <summary>Documento JSON (colonna <c>jsonb</c>).</summary>
    public string Document { get; set; } = string.Empty;

    public int SchemaVersion { get; set; }

    /// <summary>Piano di origine; cancellando il piano diventa <c>null</c> (ON DELETE SET NULL).</summary>
    public Guid? PlanId { get; set; }

    public string? Phase { get; set; }

    public bool EditedByUser { get; set; }

    public int Version { get; set; } = 1;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Fatto di un'attivita' (<c>activity_facts</c>) ricavato dagli eventi di <c>activities</c>; <see cref="DeletedAt"/> valorizzato = lapide.</summary>
public sealed class ActivityFact : IUserOwned
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public string Source { get; set; } = string.Empty;

    public string ExternalId { get; set; } = string.Empty;

    public Guid ActivityId { get; set; }

    /// <summary><c>run</c>, <c>ride</c>, <c>swim</c> o <c>other</c> (vincolo CHECK).</summary>
    public string Sport { get; set; } = string.Empty;

    public DateTimeOffset StartTime { get; set; }

    public DateOnly Day { get; set; }

    public double? MovingSeconds { get; set; }

    public double? ElapsedSeconds { get; set; }

    public double? DistanceMeters { get; set; }

    public DateTimeOffset LastEventAt { get; set; }

    public DateTimeOffset? DeletedAt { get; set; }
}

/// <summary>Abbinamento tra una voce del calendario e un'attivita' (<c>matches</c>).</summary>
public sealed class Match : IUserOwned
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public Guid CalendarEntryId { get; set; }

    public Guid ActivityFactId { get; set; }

    /// <summary><c>automatic</c>, <c>manual</c> o <c>dissolved</c> (vincolo CHECK).</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>Codice stabile del motivo dello scioglimento (testo libero, nessun vincolo: i codici sono in <c>Core.MatchReasons</c>).</summary>
    public string? DissolvedReason { get; set; }

    public double? Score { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
