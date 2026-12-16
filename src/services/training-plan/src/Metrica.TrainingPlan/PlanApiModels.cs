using System.Text.Json;
using System.Text.Json.Serialization;
using Metrica.TrainingPlan.Core;

namespace Metrica.TrainingPlan;

/// <summary>
/// Il documento del piano come oggetto JSON (forma di <c>PlanDocumentJson</c>: <c>schemaVersion</c>, <c>sport</c>, <c>goal</c>, <c>startDate</c>,
/// <c>mesocycles</c>). Tipo dedicato, distinto dal documento degli step, perche' lo schema OpenAPI abbia un nome stabile (<c>PlanDocument</c>).
/// </summary>
[JsonConverter(typeof(PlanDocumentPayloadConverter))]
public readonly record struct PlanDocumentPayload(JsonElement Value);

/// <summary>Converte il documento del piano da e verso un oggetto JSON qualsiasi (la validazione e' del Core, non del serializzatore).</summary>
internal sealed class PlanDocumentPayloadConverter : JsonConverter<PlanDocumentPayload>
{
    public override PlanDocumentPayload Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        new(JsonElement.ParseValue(ref reader));

    public override void Write(Utf8JsonWriter writer, PlanDocumentPayload value, JsonSerializerOptions options) =>
        value.Value.WriteTo(writer);
}

/// <summary>Un giorno della settimana disponibile nella richiesta della bozza: il nome inglese (<c>monday</c>..<c>sunday</c>) o il numero <c>0..6</c> di <see cref="DayOfWeek"/> (0 = domenica).</summary>
[JsonConverter(typeof(DraftDayConverter))]
public readonly record struct DraftDay(JsonElement Value);

/// <summary>Come <see cref="PlanDocumentPayloadConverter"/>, per un giorno disponibile.</summary>
internal sealed class DraftDayConverter : JsonConverter<DraftDay>
{
    public override DraftDay Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        new(JsonElement.ParseValue(ref reader));

    public override void Write(Utf8JsonWriter writer, DraftDay value, JsonSerializerOptions options) =>
        value.Value.WriteTo(writer);
}

/// <summary>
/// Corpo di <c>POST /plans</c> e <c>PUT /plans/{id}</c> (sostituzione completa). <see cref="Sport"/> e' obbligatorio e deve essere uguale a
/// <c>document.sport</c>. Le colonne <c>goalName</c>, <c>goalDate</c> e <c>startDate</c> del piano non si inviano: derivano dal documento.
/// </summary>
/// <param name="Name">Nome, 1-120 caratteri dopo il trim.</param>
/// <param name="Sport"><c>run</c>, <c>ride</c>, <c>swim</c> o <c>multisport</c>.</param>
/// <param name="Document">Il piano (macrociclo, mesocicli e microcicli), nella forma di <c>PlanDocumentJson</c>.</param>
public sealed record PlanRequest(string Name, string Sport, PlanDocumentPayload Document);

/// <summary>Corpo di <c>POST /plans/{id}/apply</c>: la data di inizio (UTC, dal 2000 al 2100) del primo giorno della prima settimana.</summary>
public sealed record PlanApplyRequest(DateOnly StartDate);

/// <summary>Corpo di <c>POST /plans/draft</c>: i soli dati su cui si basa la bozza (REQ-020). Nessun dato letto da analytics o dallo storico.</summary>
/// <param name="RaceName">Nome della gara, facoltativo (al massimo 120 caratteri).</param>
/// <param name="RaceType">Tipo di gara, facoltativo (al massimo 60 caratteri).</param>
/// <param name="RaceDate">Giorno della gara (UTC): l'ultimo giorno del piano.</param>
/// <param name="Sport"><c>run</c>, <c>ride</c>, <c>swim</c> o <c>multisport</c>.</param>
/// <param name="WeeklyHours">Ore settimanali disponibili (da 1 a 100).</param>
/// <param name="AvailableDays">Giorni disponibili (almeno uno): nome inglese del giorno o numero 0..6 (0 = domenica, come <c>DayOfWeek</c>).</param>
/// <param name="StartDate">Data di inizio facoltativa.</param>
public sealed record PlanDraftRequest(
    string? RaceName, string? RaceType, DateOnly RaceDate, string Sport, double WeeklyHours, IReadOnlyList<DraftDay> AvailableDays, DateOnly? StartDate);

/// <summary>
/// Il piano salvato: le colonne <see cref="GoalName"/>, <see cref="GoalDate"/> e <see cref="StartDate"/> sono SEMPRE uguali ai campi del documento
/// (<c>goal.name</c>, <c>goal.date</c>, <c>startDate</c>). Gli <see cref="Warnings"/> sono convenzioni di allenamento, mai errori.
/// </summary>
public sealed record PlanResponse(
    Guid Id,
    string Name,
    string Sport,
    string? GoalName,
    DateOnly? GoalDate,
    DateOnly? StartDate,
    int SchemaVersion,
    int Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    PlanDocumentPayload Document,
    IReadOnlyList<PlanWarning> Warnings);

/// <summary>Riga dell'elenco dei piani; <see cref="Weeks"/> e' il numero di settimane (microcicli) del piano.</summary>
public sealed record PlanSummary(
    Guid Id,
    string Name,
    string Sport,
    string? GoalName,
    DateOnly? GoalDate,
    DateOnly? StartDate,
    int Weeks,
    int Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>Elenco dei piani dell'utente, dal piu' recentemente modificato; <see cref="Limit"/> e' il massimo per utente.</summary>
public sealed record PlanListResponse(IReadOnlyList<PlanSummary> Items, int Limit);

/// <summary>Risposta della bozza: il piano (non salvato), l'elenco delle ipotesi usate e gli avvisi.</summary>
public sealed record PlanDraftResponse(PlanDocumentPayload Plan, IReadOnlyList<DraftAssumption> Assumptions, IReadOnlyList<PlanWarning> Warnings);

/// <summary>Voce del piano lasciata dov'era dalla riapplicazione, con il motivo (<c>past</c>, <c>matched</c> o <c>modified</c>). L'id e' quello di una voce dell'utente.</summary>
public sealed record PlanPreservedEntry(Guid EntryId, string Reason);

/// <summary>
/// Esito di <c>apply</c>: voci sostituite (rimosse e rigenerate), preservate (passate, abbinate o modificate a mano), aggiunte e rimaste uguali. <see cref="StartDate"/>
/// e <see cref="Version"/> sono quelli del piano dopo l'operazione (la versione e' anche l'ETag).
/// </summary>
public sealed record PlanApplyResponse(
    int Replaced,
    int Preserved,
    IReadOnlyList<PlanPreservedEntry> PreservedEntries,
    int Added,
    int Unchanged,
    DateOnly StartDate,
    int Version);

/// <summary>Una settimana del confronto: finestra di 7 giorni dalla data di inizio del piano, pianificato (obiettivo del piano e voci generate), svolto, scostamento e aderenza.</summary>
/// <remarks>
/// <see cref="State"/>: <c>past</c>, <c>current</c> (<see cref="IsPartial"/> vero: il svolto arriva solo fino a oggi) o <c>future</c> (solo pianificato, DEC-015).
/// <see cref="PlannedTss"/> e <see cref="PlannedHours"/> sono i valori usati per scostamento e aderenza: l'obiettivo del microciclo se c'e'
/// (<c>target</c>), altrimenti la somma delle voci generate (<c>entries</c>).
/// </remarks>
public sealed record PlanWeekComparison(
    int WeekIndex,
    DateOnly Start,
    DateOnly End,
    string State,
    bool IsPartial,
    string Phase,
    bool IsRecovery,
    double? PlannedTargetTss,
    double? PlannedTargetHours,
    int PlannedEntryCount,
    double? PlannedEntriesTss,
    bool PlannedEntriesTssPartial,
    double? PlannedEntriesHours,
    bool PlannedEntriesHoursPartial,
    double? PlannedTss,
    string? PlannedTssSource,
    double? PlannedHours,
    string? PlannedHoursSource,
    double? PerformedTss,
    double? PerformedHours,
    double? TssDeviation,
    double? TssDeviationPercent,
    double? HoursDeviation,
    double? HoursDeviationPercent,
    double? TssAdherence,
    double? HoursAdherence);

/// <summary>Il confronto tra pianificato e svolto di un piano applicato, una riga per settimana.</summary>
public sealed record PlanComparisonResponse(
    Guid PlanId,
    DateOnly StartDate,
    DateOnly EndDate,
    DateOnly Today,
    AnalyticsStatus Analytics,
    IReadOnlyList<PlanWeekComparison> Weeks);
