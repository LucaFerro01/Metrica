namespace Metrica.TrainingPlan;

/// <summary>Corpo di <c>PUT /calendar/entries/{id}/match</c>: l'attivita' da abbinare, come identificativo che il client conosce (testo di 36 caratteri, forma canonica con i trattini).</summary>
/// <param name="ActivityId">Identificativo dell'attivita' (lo stesso di <c>activities</c> e <c>analytics</c>), mai un id interno del servizio.</param>
public sealed record ActivityMatchRequest(Guid ActivityId);

/// <summary>
/// Quale regola ha dato l'esito (REQ-029). <see cref="Rule"/>: <c>auto-same-day-tolerance</c> (automatico), <c>athlete-choice</c> (manuale), il motivo dello
/// scioglimento (<c>athlete-dissolved</c>, <c>manual-replaced</c>, <c>activity-reassigned</c>, <c>entry-moved</c>, <c>sport-changed</c>), <c>multisport</c> o
/// <c>no-match</c>. Le tolleranze (relative, 0,30 = 30%) sono quelle dell'abbinamento automatico; <see cref="WindowDays"/> e' 0 per l'automatico (stesso giorno UTC) e
/// 3 altrimenti (finestra dell'abbinamento manuale). <see cref="Score"/> e <see cref="Criterion"/> (<c>duration</c> o <c>distance</c>) solo per l'automatico.
/// </summary>
public sealed record MatchExplanationInfo(string Rule, double? Score, double DurationTolerance, double DistanceTolerance, int WindowDays, string? Criterion);

/// <summary>Volume: durata e distanza svolte su pianificate (1,0 = 100%, senza tetto); <c>null</c> se la parte pianificata o svolta non e' nota, e' zero o e' parziale.</summary>
public sealed record VolumeAdherence(double? DurationRatio, double? DistanceRatio);

/// <summary>Carico: TSS svolto (da <c>analytics</c>) e TSS pianificato (con le soglie dell'atleta); <see cref="Ratio"/> e' <c>null</c> se il pianificato e' zero.</summary>
public sealed record LoadAdherence(double PerformedTss, double PlannedTss, double? Ratio);

/// <summary>
/// Aderenza di un abbinamento in vigore: sempre il volume; il carico solo se calcolabile, altrimenti <see cref="LoadUnavailableReason"/> con un codice stabile
/// (<c>thresholds-missing</c>, <c>planned-load-unavailable</c>, <c>not-computed</c> o un motivo di analytics: <c>timeout</c>, <c>unauthorized</c>, <c>server-error</c>, ...).
/// </summary>
public sealed record MatchAdherence(VolumeAdherence Volume, LoadAdherence? Load, string? LoadUnavailableReason);

/// <summary>Riepilogo dell'aderenza nell'elenco del calendario: solo il volume (il carico richiede analytics e si legge con l'endpoint della voce).</summary>
public sealed record AdherenceSummary(VolumeAdherence Volume);

/// <summary>
/// L'abbinamento di una voce. <see cref="State"/>: <c>none</c>, <c>automatic</c>, <c>manual</c>, <c>dissolved</c> (con <see cref="DissolvedReason"/>) o
/// <c>notMatchable</c> (multisport, con <see cref="NotMatchableReason"/>). <see cref="ActivityId"/> e' l'attivita' dell'abbinamento in vigore o, se sciolto,
/// quella dell'ultimo scioglimento. <see cref="Version"/> e' la versione della voce (uguale all'ETag).
/// </summary>
public sealed record EntryMatchResponse(
    Guid EntryId,
    int Version,
    string State,
    string? NotMatchableReason,
    string? DissolvedReason,
    Guid? ActivityId,
    MatchExplanationInfo Explanation,
    MatchAdherence? Adherence);

/// <summary>L'abbinamento in vigore di un'attivita': voce, stato (<c>automatic</c> o <c>manual</c>), punteggio e versione della voce (per l'<c>If-Match</c>).</summary>
public sealed record ActivityMatchCurrent(Guid EntryId, string State, double? Score, int Version);

/// <summary>
/// Una voce candidata per un'attivita': stesso sport, entro +-3 giorni, non multisport. <see cref="Score"/> solo per le voci dello stesso giorno entro la tolleranza;
/// <see cref="MatchState"/> e' l'abbinamento in vigore della voce (<c>none</c>, <c>automatic</c>, <c>manual</c>) con QUALUNQUE attivita'; <see cref="IsCurrent"/> se e' con questa.
/// </summary>
public sealed record ActivityMatchCandidate(Guid EntryId, DateOnly Day, string Title, string Sport, int Version, double? Score, string MatchState, bool IsCurrent);

/// <summary>Abbinamento corrente di un'attivita' e candidati (al massimo 50, per punteggio decrescente, poi giorno, poi id).</summary>
public sealed record ActivityMatchResponse(Guid ActivityId, DateOnly Day, string Sport, ActivityMatchCurrent? Match, IReadOnlyList<ActivityMatchCandidate> Candidates);
