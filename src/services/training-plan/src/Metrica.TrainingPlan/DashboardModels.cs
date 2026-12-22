namespace Metrica.TrainingPlan;

/// <summary>La settimana corrente UTC: lunedi' (<see cref="From"/>) e domenica (<see cref="To"/>), estremi inclusi.</summary>
public sealed record DashboardWeek(DateOnly From, DateOnly To);

/// <summary>
/// Carico pianificato della settimana: numero di voci, totali (stessi tipi e stesse regole del calendario: un totale <c>null</c> non ha nessun valore noto, il flag
/// <c>partial</c> dice che la somma e' solo la parte nota) e totali per giorno (solo i giorni con voci).
/// </summary>
public sealed record DashboardPlannedLoad(int EntryCount, PlannedLoad Week, IReadOnlyList<CalendarDayTotals> Days);

/// <summary>Svolto della settimana fino a oggi (UTC) letto da analytics: TSS, secondi in movimento, distanza e numero di attivita' (tutte, abbinate o no).</summary>
public sealed record DashboardPerformedLoad(double Tss, double MovingSeconds, double DistanceMeters, int ActivityCount);

/// <summary>
/// Aderenza della settimana. <see cref="Volume"/>: durata e distanza svolte su pianificate sommando le voci abbinate (<see cref="MatchedEntryCount"/>), <c>null</c> se una parte
/// e' ignota o zero. <see cref="Load"/>: TSS svolto fino a oggi su TSS pianificato dell'intera settimana (come il confronto dei piani); assente con il motivo
/// <see cref="LoadUnavailableReason"/> se non calcolabile.
/// </summary>
public sealed record DashboardAdherence(int MatchedEntryCount, VolumeAdherence Volume, LoadAdherence? Load, string? LoadUnavailableReason);

/// <summary>Un prossimo allenamento non svolto. <see cref="State"/>: <c>planned</c> o <c>notMatchable</c> (multisport, che non si abbina mai).</summary>
public sealed record DashboardUpcomingItem(Guid EntryId, DateOnly Day, string Title, string Sport, string State, PlannedLoad Planned);

/// <summary>
/// Il piano attivo. <see cref="WeekNumber"/> e' a base 1; <see cref="EndDate"/> e' l'ultimo giorno incluso (<c>startDate + 7 x totalWeeks - 1</c>);
/// <see cref="CurrentPhase"/> e' la fase del mesociclo che contiene la settimana corrente.
/// </summary>
public sealed record DashboardActivePlan(
    Guid Id,
    string Name,
    string? GoalName,
    DateOnly? GoalDate,
    DateOnly StartDate,
    DateOnly EndDate,
    int WeekNumber,
    int TotalWeeks,
    string CurrentPhase,
    int Version);

/// <summary>La risposta di <c>GET /dashboard</c> (DEC-021).</summary>
public sealed record DashboardResponse(
    DateOnly Today,
    DashboardWeek Week,
    AnalyticsStatus Analytics,
    IReadOnlyList<CalendarEntryItem> Entries,
    DashboardPlannedLoad PlannedLoad,
    DashboardPerformedLoad? PerformedLoad,
    string? PerformedLoadUnavailableReason,
    DashboardAdherence Adherence,
    IReadOnlyList<DashboardUpcomingItem> Upcoming,
    DashboardActivePlan? ActivePlan);
