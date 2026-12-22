using System.Text.Json;

namespace Metrica.TrainingPlan;

/// <summary>
/// Corpo di <c>POST /templates</c> e <c>PUT /templates/{id}</c> (sostituzione completa). <see cref="Sport"/> e' obbligatorio e deve essere uguale
/// allo sport del <see cref="Document"/>.
/// </summary>
/// <param name="Name">Nome, 1-120 caratteri dopo il trim.</param>
/// <param name="Sport"><c>run</c>, <c>ride</c>, <c>swim</c> o <c>multisport</c>.</param>
/// <param name="Description">Descrizione facoltativa, al massimo 2000 caratteri.</param>
/// <param name="Document">Il documento degli step, nella forma di <c>WorkoutDocumentJson</c> (<c>schemaVersion</c>, <c>sport</c>, <c>nodes</c> o <c>segments</c>).</param>
public sealed record TemplateRequest(string Name, string Sport, string? Description, JsonElement Document);

/// <summary>Il template salvato, con il documento re-serializzato dal Core.</summary>
public sealed record TemplateResponse(
    Guid Id,
    string Name,
    string Sport,
    string? Description,
    int SchemaVersion,
    int Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    JsonElement Document);

/// <summary>Riga dell'elenco: durata e distanza leggere (soglie vuote, senza chiamare analytics) e i flag di parzialita'.</summary>
public sealed record TemplateSummary(
    Guid Id,
    string Name,
    string Sport,
    string? Description,
    int SchemaVersion,
    int Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    double? DurationSeconds,
    bool DurationPartial,
    double? DistanceMeters,
    bool DistancePartial);

/// <summary>Elenco dei template dell'utente, dal piu' recentemente modificato; <see cref="Limit"/> e' il massimo per utente.</summary>
public sealed record TemplateListResponse(IReadOnlyList<TemplateSummary> Items, int Limit);

/// <summary>Disponibilita' di analytics per la lettura: se non risponde, i dati risolti usano soglie e zone vuote e <see cref="Reason"/> dice perche'.</summary>
public sealed record AnalyticsStatus(bool Available, string? Reason);

/// <summary>Target risolto in valori assoluti; <c>unit</c> e' <c>watt</c>, <c>bpm</c>, <c>s/km</c>, <c>s/100m</c> o <c>m/s</c>; un estremo <c>null</c> e' aperto.</summary>
public sealed record ResolvedTargetEntry(string Unit, double? Min, double? Max);

/// <summary>Carico pianificato di UNA esecuzione dello step; senza TSS <see cref="OmissionReason"/> dice perche'.</summary>
public sealed record StepLoadEntry(
    double? Tss,
    double? TotalTss,
    double? IntensityFactor,
    string? Method,
    string? OmissionReason,
    string? PrimaryOmittedReason);

/// <summary>Step risolto (percorso nel documento, ad esempio <c>nodes[1].children[0]</c>); i valori riguardano una esecuzione, <see cref="Repetitions"/> le moltiplica.</summary>
public sealed record ResolvedStepEntry(
    string Path,
    string Kind,
    string? DurationKind,
    double? DurationSeconds,
    double? DistanceMeters,
    string? DurationUnknownReason,
    string? DistanceUnknownReason,
    long Repetitions,
    string Status,
    string? UnresolvedReason,
    string Origin,
    string? Basis,
    string? RelativeUnresolvedReason,
    ResolvedTargetEntry? Target,
    StepLoadEntry? Load);

/// <summary>Segmento: uno sport con i suoi step, oppure (sport <c>null</c>) una transizione di <see cref="TransitionSeconds"/>.</summary>
public sealed record ResolvedSegmentEntry(string Path, string? Sport, double? TransitionSeconds, IReadOnlyList<ResolvedStepEntry> Steps);

/// <summary>Motivo per cui un totale e' parziale: lo step (percorso) e il codice stabile.</summary>
public sealed record PartialReasonEntry(string Path, string Reason);

/// <summary>Totali pianificati del template con le ripetizioni espanse; ogni totale dichiara se e' parziale e perche' (REQ-007).</summary>
public sealed record PlannedTotalsEntry(
    double? DurationSeconds,
    bool DurationPartial,
    IReadOnlyList<PartialReasonEntry> DurationPartialReasons,
    double? DistanceMeters,
    bool DistancePartial,
    IReadOnlyList<PartialReasonEntry> DistancePartialReasons,
    double? LoadTss,
    bool LoadPartial,
    IReadOnlyList<PartialReasonEntry> LoadPartialReasons,
    IReadOnlyList<string> LoadMethods,
    string LoadMethodNote);

/// <summary>Il template risolto con le soglie e le zone correnti dell'atleta.</summary>
public sealed record ResolvedTemplate(IReadOnlyList<ResolvedSegmentEntry> Segments, PlannedTotalsEntry Totals);

/// <summary>Lettura di un template: i campi del salvataggio piu' lo stato di analytics e i dati risolti.</summary>
public sealed record TemplateDetailResponse(
    Guid Id,
    string Name,
    string Sport,
    string? Description,
    int SchemaVersion,
    int Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    JsonElement Document,
    AnalyticsStatus Analytics,
    ResolvedTemplate Resolved);
