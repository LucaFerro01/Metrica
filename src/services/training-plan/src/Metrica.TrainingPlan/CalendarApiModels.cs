using System.Text.Json;

namespace Metrica.TrainingPlan;

/// <summary>
/// Corpo di <c>POST /calendar/entries</c>: o <see cref="TemplateId"/> (il documento del template e' copiato come snapshot; <see cref="Title"/>
/// facoltativo, di default il nome del template) oppure <see cref="Title"/>, <see cref="Sport"/> e <see cref="Document"/> (nuovo allenamento).
/// Le due forme non si mescolano: con <see cref="TemplateId"/> <see cref="Sport"/> e <see cref="Document"/> non si indicano.
/// </summary>
/// <param name="Day">Giorno (UTC) <c>yyyy-MM-dd</c>, dal 2000-01-01 al 2100-12-31.</param>
/// <param name="TemplateId">Template dell'utente da copiare.</param>
/// <param name="Title">Titolo, 1-120 caratteri dopo il trim.</param>
/// <param name="Sport"><c>run</c>, <c>ride</c>, <c>swim</c> o <c>multisport</c>: deve essere uguale a <c>document.sport</c>.</param>
/// <param name="Document">Il documento degli step (come nei template).</param>
public sealed record CalendarEntryCreateRequest(DateOnly Day, Guid? TemplateId, string? Title, string? Sport, JsonElement? Document);

/// <summary>Corpo di <c>PUT /calendar/entries/{id}</c>: sostituzione di titolo, sport e documento. Il giorno cambia solo con <c>move</c>.</summary>
public sealed record CalendarEntryReplaceRequest(string Title, string Sport, JsonElement Document);

/// <summary>Corpo di <c>move</c> e <c>copy</c>: il giorno di destinazione (UTC).</summary>
public sealed record CalendarDayRequest(DateOnly Day);

/// <summary>
/// La voce salvata (risposta di creazione, sostituzione, spostamento e copia), con il documento riscritto dal Core. <see cref="Phase"/> si
/// mostra solo se la voce ha un piano (<see cref="PlanId"/>).
/// </summary>
public sealed record CalendarEntryResponse(
    Guid Id,
    DateOnly Day,
    string Sport,
    string Title,
    int SchemaVersion,
    int Version,
    Guid? PlanId,
    string? Phase,
    bool EditedByUser,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    JsonElement Document);

/// <summary>L'abbinamento in vigore della voce (<c>automatic</c> o <c>manual</c>), letto da <c>matches</c> e <c>activity_facts</c>; <see cref="ActivityId"/> e' l'id dell'attivita'.</summary>
public sealed record EntryMatchInfo(string State, double? Score, Guid ActivityId);

/// <summary>
/// Carico pianificato di una voce, di un giorno o di una settimana. Un totale <c>null</c> non ha nessun valore noto; il flag <c>partial</c> dice che
/// la somma riguarda solo la parte nota. Il TSS richiede le soglie di analytics.
/// </summary>
public sealed record PlannedLoad(
    double? DurationSeconds,
    bool DurationPartial,
    double? DistanceMeters,
    bool DistancePartial,
    double? LoadTss,
    bool LoadPartial);

/// <summary>Totali di un segmento di un allenamento multisport (<see cref="Sport"/> <c>null</c> per una transizione, che ha solo la durata).</summary>
public sealed record SegmentLoad(
    string Path,
    string? Sport,
    double? DurationSeconds,
    bool DurationPartial,
    double? DistanceMeters,
    bool DistancePartial,
    double? LoadTss,
    bool LoadPartial);

/// <summary>
/// Una voce nella lettura del calendario. <see cref="State"/>: <c>planned</c>, <c>matched</c>, <c>missed</c> (giorno passato senza abbinamento) o
/// <c>notMatchable</c> (multisport, con il motivo in <see cref="NotMatchableReason"/>). <see cref="Segments"/> e' vuoto fuori dal multisport.
/// <para>T28, solo campi AGGIUNTI: <see cref="MatchState"/> (<c>none</c>, <c>automatic</c>, <c>manual</c>, <c>dissolved</c>, <c>notMatchable</c>: il vocabolario di
/// <c>GET /calendar/entries/{id}/match</c>), <see cref="DissolvedReason"/> (solo con <c>dissolved</c>) e <see cref="Adherence"/> (solo con un abbinamento in vigore: il VOLUME;
/// il carico richiede analytics e si legge con l'endpoint della voce, quindi l'elenco non chiama mai il batch del TSS svolto).</para>
/// </summary>
public sealed record CalendarEntryItem(
    Guid Id,
    DateOnly Day,
    string Sport,
    string Title,
    int Version,
    Guid? PlanId,
    string? Phase,
    bool EditedByUser,
    string State,
    string? NotMatchableReason,
    EntryMatchInfo? Match,
    PlannedLoad Planned,
    IReadOnlyList<SegmentLoad> Segments,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string MatchState,
    string? DissolvedReason,
    AdherenceSummary? Adherence);

/// <summary>Carico pianificato di un giorno con almeno una voce.</summary>
public sealed record CalendarDayTotals(DateOnly Day, int EntryCount, PlannedLoad Planned);

/// <summary>
/// Carico pianificato di una settimana lunedi'-domenica UTC. <see cref="Start"/> e <see cref="End"/> sono i confini di calendario (possono uscire
/// dall'intervallo chiesto); i totali riguardano solo le voci dell'intervallo chiesto.
/// </summary>
public sealed record CalendarWeekTotals(DateOnly Start, DateOnly End, int EntryCount, PlannedLoad Planned);

/// <summary>Il calendario di un intervallo: voci (per giorno, poi creazione, poi id), totali per giorno e per settimana e stato di analytics.</summary>
public sealed record CalendarListResponse(
    DateOnly From,
    DateOnly To,
    DateOnly Today,
    AnalyticsStatus Analytics,
    IReadOnlyList<CalendarEntryItem> Entries,
    IReadOnlyList<CalendarDayTotals> Days,
    IReadOnlyList<CalendarWeekTotals> Weeks);

/// <summary>Lettura di una voce: i campi del salvataggio piu' stato, abbinamento, stato di analytics e dati risolti (come per un template).</summary>
public sealed record CalendarEntryDetailResponse(
    Guid Id,
    DateOnly Day,
    string Sport,
    string Title,
    int SchemaVersion,
    int Version,
    Guid? PlanId,
    string? Phase,
    bool EditedByUser,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    JsonElement Document,
    string State,
    string? NotMatchableReason,
    EntryMatchInfo? Match,
    AnalyticsStatus Analytics,
    ResolvedTemplate Resolved);
