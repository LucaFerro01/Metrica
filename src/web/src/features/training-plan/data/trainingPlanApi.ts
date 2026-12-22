import type { QueryClient } from '@tanstack/react-query';
import { trainingPlanClient } from '@/shared/api/client';
import type { components } from '@/shared/api/training-plan';
import { fieldProblems, problemCode, problemReason, type FieldProblem, type NotCandidateReason, type ProblemCode } from './problems';

// Accesso ai dati di `training-plan` e chiavi di TanStack Query.
//
// Le letture restituiscono i dati validati oppure lanciano `TrainingPlanRequestError` con un `kind` che la UI sa tradurre; le
// scritture NON lanciano: restituiscono un `Result` con l'esito (rete o problema con stato HTTP, codice e errori per campo). Ogni
// modifica o cancellazione di una risorsa esistente porta `If-Match` con la versione letta (DEC-020): un 409 `version-conflict`
// vuol dire che la risorsa è cambiata, e la pagina ricarica. Mai un testo del server, mai un dato del piano negli URL o nei messaggi.

export type TemplateListResponse = components['schemas']['TemplateListResponse'];
export type TemplateSummary = components['schemas']['TemplateSummary'];
export type TemplateDetail = components['schemas']['TemplateDetailResponse'];
export type TemplateResponse = components['schemas']['TemplateResponse'];
export type TemplateRequest = components['schemas']['TemplateRequest'];
export type CalendarList = components['schemas']['CalendarListResponse'];
export type CalendarEntryItem = components['schemas']['CalendarEntryItem'];
export type CalendarEntryDetail = components['schemas']['CalendarEntryDetailResponse'];
export type CalendarEntryResponse = components['schemas']['CalendarEntryResponse'];
export type CalendarEntryCreateRequest = components['schemas']['CalendarEntryCreateRequest'];
export type CalendarEntryReplaceRequest = components['schemas']['CalendarEntryReplaceRequest'];
export type Dashboard = components['schemas']['DashboardResponse'];
export type PlanList = components['schemas']['PlanListResponse'];
export type PlanSummary = components['schemas']['PlanSummary'];
export type PlanDetail = components['schemas']['PlanResponse'];
export type PlanComparison = components['schemas']['PlanComparisonResponse'];
export type PlanWeekComparison = components['schemas']['PlanWeekComparison'];
export type PlanRequest = components['schemas']['PlanRequest'];
export type PlanDraftRequest = components['schemas']['PlanDraftRequest'];
export type PlanDraft = components['schemas']['PlanDraftResponse'];
export type PlanApplyResult = components['schemas']['PlanApplyResponse'];
export type PlanWarning = components['schemas']['PlanWarning'];
export type DraftAssumption = components['schemas']['DraftAssumption'];
export type EntryMatch = components['schemas']['EntryMatchResponse'];
export type ActivityMatch = components['schemas']['ActivityMatchResponse'];

export type TemplateSport = 'run' | 'ride' | 'swim' | 'multisport';

export type RequestErrorKind = 'network' | 'bad-request' | 'not-found' | 'server' | 'unexpected';

export class TrainingPlanRequestError extends Error {
  readonly kind: RequestErrorKind;
  readonly status: number | undefined;
  /** Codice noto del `type` del problema (es. `range-too-large`), se il server ne ha mandato uno; mai il testo del server. */
  readonly code: ProblemCode | undefined;

  constructor(kind: RequestErrorKind, status?: number, code?: ProblemCode) {
    super(kind);
    this.name = 'TrainingPlanRequestError';
    this.kind = kind;
    this.status = status;
    this.code = code;
  }
}

function kindForStatus(status: number): RequestErrorKind {
  if (status === 404) return 'not-found';
  if (status === 400) return 'bad-request';
  if (status >= 500) return 'server';
  return 'unexpected';
}

/** Esito negativo di una scrittura: rete, oppure una risposta con stato HTTP, codice noto del `type` ed errori per campo. */
export type Failure =
  | { kind: 'network' }
  | {
      kind: 'problem';
      status: number;
      code: ProblemCode | undefined;
      fields: FieldProblem[];
      /** Solo per `activity-not-candidate` (422): perché l'attività non si abbina a quell'allenamento. */
      reason?: NotCandidateReason;
    };

export type Result<T> = { ok: true; data: T } | { ok: false; failure: Failure };

/** `If-Match` di una versione letta: un solo ETag forte tra virgolette (`"3"`); il servizio rifiuta `*` e gli elenchi. */
export function ifMatch(version: number): string {
  return `"${version}"`;
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

const isArrayOf = (value: unknown, itemKey: string): boolean =>
  Array.isArray(value) && value.every((item) => isRecord(item) && typeof item[itemKey] === 'string');

const isTemplateList = (value: unknown): value is TemplateListResponse => isRecord(value) && isArrayOf(value.items, 'id');
const isTemplateDetail = (value: unknown): value is TemplateDetail =>
  isRecord(value) && typeof value.id === 'string' && typeof value.version === 'number' && isRecord(value.resolved);
const isCalendarList = (value: unknown): value is CalendarList =>
  isRecord(value) && isArrayOf(value.entries, 'id') && Array.isArray(value.days) && Array.isArray(value.weeks);
const isCalendarEntryDetail = (value: unknown): value is CalendarEntryDetail =>
  isRecord(value) && typeof value.id === 'string' && typeof value.version === 'number' && isRecord(value.resolved);
const isDashboard = (value: unknown): value is Dashboard =>
  isRecord(value) && typeof value.today === 'string' && isRecord(value.week) && Array.isArray(value.entries) && Array.isArray(value.upcoming);
const isPlanList = (value: unknown): value is PlanList => isRecord(value) && isArrayOf(value.items, 'id');
const isPlanDetail = (value: unknown): value is PlanDetail =>
  isRecord(value) && typeof value.id === 'string' && typeof value.version === 'number' && isRecord(value.document) && Array.isArray(value.warnings);
// Confronto: la guardia controlla ogni campo che la pagina legge (testata e ogni settimana), così un campo mancante o di un altro tipo è una
// «risposta inattesa» e non un `undefined` che finisce in una cifra o in un grafico.
const isNullableNumber = (value: unknown): value is number | null => value === null || (typeof value === 'number' && Number.isFinite(value));
const isNullableString = (value: unknown): value is string | null => value === null || typeof value === 'string';
const WEEK_STRINGS = ['start', 'end', 'state', 'phase'] as const;
const WEEK_BOOLEANS = ['isPartial', 'isRecovery', 'plannedEntriesTssPartial', 'plannedEntriesHoursPartial'] as const;
const WEEK_NULLABLE_NUMBERS = [
  'plannedTargetTss',
  'plannedTargetHours',
  'plannedEntriesTss',
  'plannedEntriesHours',
  'plannedTss',
  'plannedHours',
  'performedTss',
  'performedHours',
  'tssDeviation',
  'tssDeviationPercent',
  'hoursDeviation',
  'hoursDeviationPercent',
  'tssAdherence',
  'hoursAdherence',
] as const;
const isPlanWeek = (week: unknown): week is PlanWeekComparison =>
  isRecord(week) &&
  typeof week.weekIndex === 'number' &&
  typeof week.plannedEntryCount === 'number' &&
  WEEK_STRINGS.every((key) => typeof week[key] === 'string') &&
  WEEK_BOOLEANS.every((key) => typeof week[key] === 'boolean') &&
  WEEK_NULLABLE_NUMBERS.every((key) => isNullableNumber(week[key])) &&
  isNullableString(week.plannedTssSource) &&
  isNullableString(week.plannedHoursSource);
const isPlanComparison = (value: unknown): value is PlanComparison =>
  isRecord(value) &&
  typeof value.planId === 'string' &&
  typeof value.startDate === 'string' &&
  typeof value.endDate === 'string' &&
  typeof value.today === 'string' &&
  isRecord(value.analytics) &&
  typeof value.analytics.available === 'boolean' &&
  Array.isArray(value.weeks) &&
  value.weeks.every(isPlanWeek);
const isPlanDraft = (value: unknown): value is PlanDraft =>
  isRecord(value) && isRecord(value.plan) && Array.isArray(value.assumptions) && Array.isArray(value.warnings);
const isPlanApplyResult = (value: unknown): value is PlanApplyResult =>
  isRecord(value) &&
  typeof value.replaced === 'number' &&
  typeof value.preserved === 'number' &&
  typeof value.added === 'number' &&
  typeof value.unchanged === 'number' &&
  typeof value.startDate === 'string' &&
  typeof value.version === 'number' &&
  Array.isArray(value.preservedEntries);
const isEntryMatch = (value: unknown): value is EntryMatch => isRecord(value) && typeof value.entryId === 'string';
const isActivityMatch = (value: unknown): value is ActivityMatch => isRecord(value) && Array.isArray(value.candidates);
const isVersioned = <T extends { id: string; version: number }>(value: unknown): value is T =>
  isRecord(value) && typeof value.id === 'string' && typeof value.version === 'number';
const isNothing = (value: unknown): value is undefined => value === undefined || value === null || value === '';

interface RawResult {
  data?: unknown;
  error?: unknown;
  response: Response;
}

async function read<T>(send: () => Promise<RawResult>, isValid: (data: unknown) => data is T): Promise<T> {
  let result: RawResult;
  try {
    result = await send();
  } catch {
    // Rete assente, richiesta annullata, corpo 200 non JSON: per l'utente è lo stesso problema.
    throw new TrainingPlanRequestError('network');
  }
  const { data, error, response } = result;
  if (!response.ok) throw new TrainingPlanRequestError(kindForStatus(response.status), response.status, problemCode(error));
  if (!isValid(data)) throw new TrainingPlanRequestError('unexpected', response.status);
  return data;
}

async function write<T>(send: () => Promise<RawResult>, isValid: (data: unknown) => data is T): Promise<Result<T>> {
  let result: RawResult;
  try {
    result = await send();
  } catch {
    return { ok: false, failure: { kind: 'network' } };
  }
  const { data, error, response } = result;
  if (!response.ok) {
    const reason = problemReason(error);
    return {
      ok: false,
      failure: { kind: 'problem', status: response.status, code: problemCode(error), fields: fieldProblems(error), ...(reason ? { reason } : {}) },
    };
  }
  if (!isValid(data)) return { ok: false, failure: { kind: 'problem', status: response.status, code: undefined, fields: [] } };
  return { ok: true, data };
}

/** Parametri di un intervallo di date (`yyyy-MM-dd`, giorni UTC): sono date di calendario, non dati sulla salute. */
export interface DateRange {
  from: string;
  to: string;
}

// ------------------------------------------------------------------ Letture

export function fetchTemplates(sport?: TemplateSport, signal?: AbortSignal): Promise<TemplateListResponse> {
  return read(() => trainingPlanClient.GET('/templates', { params: { query: sport ? { sport } : {} }, signal }), isTemplateList);
}

/** Un template con i target risolti e i totali. 404 (`template-not-found`): inesistente o di un altro utente. */
export function fetchTemplate(id: string, signal?: AbortSignal): Promise<TemplateDetail> {
  return read(() => trainingPlanClient.GET('/templates/{id}', { params: { path: { id } }, signal }), isTemplateDetail);
}

export function fetchCalendar({ from, to }: DateRange, signal?: AbortSignal): Promise<CalendarList> {
  return read(() => trainingPlanClient.GET('/calendar', { params: { query: { from, to } }, signal }), isCalendarList);
}

export function fetchCalendarEntry(id: string, signal?: AbortSignal): Promise<CalendarEntryDetail> {
  return read(() => trainingPlanClient.GET('/calendar/entries/{id}', { params: { path: { id } }, signal }), isCalendarEntryDetail);
}

export function fetchDashboard(signal?: AbortSignal): Promise<Dashboard> {
  return read(() => trainingPlanClient.GET('/dashboard', { signal }), isDashboard);
}

export function fetchPlans(signal?: AbortSignal): Promise<PlanList> {
  return read(() => trainingPlanClient.GET('/plans', { signal }), isPlanList);
}

export function fetchPlan(id: string, signal?: AbortSignal): Promise<PlanDetail> {
  return read(() => trainingPlanClient.GET('/plans/{id}', { params: { path: { id } }, signal }), isPlanDetail);
}

export function fetchPlanComparison(id: string, signal?: AbortSignal): Promise<PlanComparison> {
  return read(() => trainingPlanClient.GET('/plans/{id}/comparison', { params: { path: { id } }, signal }), isPlanComparison);
}

export function fetchEntryMatch(entryId: string, signal?: AbortSignal): Promise<EntryMatch> {
  return read(() => trainingPlanClient.GET('/calendar/entries/{id}/match', { params: { path: { id: entryId } }, signal }), isEntryMatch);
}

export function fetchActivityMatch(activityId: string, signal?: AbortSignal): Promise<ActivityMatch> {
  return read(() => trainingPlanClient.GET('/activities/{activityId}/match', { params: { path: { activityId } }, signal }), isActivityMatch);
}

// ------------------------------------------------------------------ Scritture (mai lanciano; le modifiche portano If-Match)

export function createTemplate(body: TemplateRequest): Promise<Result<TemplateResponse>> {
  return write(() => trainingPlanClient.POST('/templates', { body }), isVersioned<TemplateResponse>);
}

/** Sostituisce un template: `version` è quella letta (409 `version-conflict` se è cambiato, 428 se mancasse). */
export function replaceTemplate(id: string, version: number, body: TemplateRequest): Promise<Result<TemplateResponse>> {
  return write(
    () => trainingPlanClient.PUT('/templates/{id}', { params: { path: { id }, header: { 'If-Match': ifMatch(version) } }, body }),
    isVersioned<TemplateResponse>,
  );
}

export function deleteTemplate(id: string, version: number): Promise<Result<undefined>> {
  return write(
    () => trainingPlanClient.DELETE('/templates/{id}', { params: { path: { id }, header: { 'If-Match': ifMatch(version) } } }),
    isNothing,
  );
}

/** Pianifica un allenamento in un giorno UTC, da un template (`templateId`) oppure con titolo, sport e documento propri. */
export function createCalendarEntry(body: CalendarEntryCreateRequest): Promise<Result<CalendarEntryResponse>> {
  return write(() => trainingPlanClient.POST('/calendar/entries', { body }), isVersioned<CalendarEntryResponse>);
}

export function replaceCalendarEntry(id: string, version: number, body: CalendarEntryReplaceRequest): Promise<Result<CalendarEntryResponse>> {
  return write(
    () => trainingPlanClient.PUT('/calendar/entries/{id}', { params: { path: { id }, header: { 'If-Match': ifMatch(version) } }, body }),
    isVersioned<CalendarEntryResponse>,
  );
}

export function deleteCalendarEntry(id: string, version: number): Promise<Result<undefined>> {
  return write(
    () => trainingPlanClient.DELETE('/calendar/entries/{id}', { params: { path: { id }, header: { 'If-Match': ifMatch(version) } } }),
    isNothing,
  );
}

/** Sposta una voce a un altro giorno UTC (`yyyy-MM-dd`). */
export function moveCalendarEntry(id: string, version: number, day: string): Promise<Result<CalendarEntryResponse>> {
  return write(
    () =>
      trainingPlanClient.POST('/calendar/entries/{id}/move', {
        params: { path: { id }, header: { 'If-Match': ifMatch(version) } },
        body: { day },
      }),
    isVersioned<CalendarEntryResponse>,
  );
}

/** Copia una voce in un altro giorno UTC (la copia è una voce nuova, versione 1). */
export function copyCalendarEntry(id: string, version: number, day: string): Promise<Result<CalendarEntryResponse>> {
  return write(
    () =>
      trainingPlanClient.POST('/calendar/entries/{id}/copy', {
        params: { path: { id }, header: { 'If-Match': ifMatch(version) } },
        body: { day },
      }),
    isVersioned<CalendarEntryResponse>,
  );
}

/** Crea un piano (201): il corpo ha nome, sport (uguale a `document.sport`) e documento; la risposta ha gli avvisi, che sono convenzioni e non errori. */
export function createPlan(body: PlanRequest): Promise<Result<PlanDetail>> {
  return write(() => trainingPlanClient.POST('/plans', { body }), isPlanDetail);
}

/** Sostituisce un piano (nome, sport e documento): `version` è quella letta (409 `version-conflict` se è cambiato). */
export function replacePlan(id: string, version: number, body: PlanRequest): Promise<Result<PlanDetail>> {
  return write(() => trainingPlanClient.PUT('/plans/{id}', { params: { path: { id }, header: { 'If-Match': ifMatch(version) } }, body }), isPlanDetail);
}

/** Cancella un piano; le voci di calendario già generate restano, senza piano né fase. */
export function deletePlan(id: string, version: number): Promise<Result<undefined>> {
  return write(() => trainingPlanClient.DELETE('/plans/{id}', { params: { path: { id }, header: { 'If-Match': ifMatch(version) } } }), isNothing);
}

/** Bozza di un piano: anteprima senza stato (non salva nulla), con le ipotesi usate e gli avvisi. */
export function draftPlan(body: PlanDraftRequest): Promise<Result<PlanDraft>> {
  return write(() => trainingPlanClient.POST('/plans/draft', { body }), isPlanDraft);
}

/** Applica il piano al calendario da `startDate` (giorno UTC) o lo riapplica; la versione del piano sale (`version` della risposta). */
export function applyPlan(id: string, version: number, startDate: string): Promise<Result<PlanApplyResult>> {
  return write(
    () => trainingPlanClient.POST('/plans/{id}/apply', { params: { path: { id }, header: { 'If-Match': ifMatch(version) } }, body: { startDate } }),
    isPlanApplyResult,
  );
}

/**
 * Abbina a mano l'attività alla voce (`PUT /calendar/entries/{id}/match`, DEC-020). `version` è quella della voce letta con l'abbinamento
 * dell'attività (`If-Match`). Se la coppia è automatica la conferma; altrimenti sostituisce e scioglie le coppie toccate. 422
 * `activity-not-candidate` porta `reason` (sport-mismatch, outside-window, multisport).
 */
export function putEntryMatch(entryId: string, version: number, activityId: string): Promise<Result<EntryMatch>> {
  return write(
    () => trainingPlanClient.PUT('/calendar/entries/{id}/match', { params: { path: { id: entryId }, header: { 'If-Match': ifMatch(version) } }, body: { activityId } }),
    isEntryMatch,
  );
}

/** Scioglie l'abbinamento in vigore della voce (`DELETE .../match`): 200 con lo stato `dissolved`; 409 `no-active-match` se non ce n'è uno. */
export function deleteEntryMatch(entryId: string, version: number): Promise<Result<EntryMatch>> {
  return write(
    () => trainingPlanClient.DELETE('/calendar/entries/{id}/match', { params: { path: { id: entryId }, header: { 'If-Match': ifMatch(version) } } }),
    isEntryMatch,
  );
}

export const trainingPlanKeys = {
  all: ['training-plan'] as const,
  templates: (sport?: TemplateSport) => (sport ? ([...trainingPlanKeys.all, 'templates', sport] as const) : ([...trainingPlanKeys.all, 'templates'] as const)),
  template: (id: string) => [...trainingPlanKeys.all, 'template', id] as const,
  // Le date fanno parte della chiave (sono parametri di calendario, non dati sulla salute).
  calendar: (range: DateRange) => [...trainingPlanKeys.all, 'calendar', range.from, range.to] as const,
  calendarEntry: (id: string) => [...trainingPlanKeys.all, 'entry', id] as const,
  dashboard: () => [...trainingPlanKeys.all, 'dashboard'] as const,
  plans: () => [...trainingPlanKeys.all, 'plans'] as const,
  plan: (id: string) => [...trainingPlanKeys.all, 'plan', id] as const,
  planComparison: (id: string) => [...trainingPlanKeys.all, 'plan-comparison', id] as const,
  entryMatch: (entryId: string) => [...trainingPlanKeys.all, 'entry-match', entryId] as const,
  activityMatch: (activityId: string) => [...trainingPlanKeys.all, 'activity-match', activityId] as const,
};

/** Radici delle chiavi toccate da un cambio di abbinamento (voci, stato di una voce, confronto del piano, Dashboard, abbinamenti). */
const MATCH_DEPENDENT_ROOTS = ['calendar', 'entry', 'dashboard', 'plan-comparison', 'entry-match', 'activity-match'] as const;

/**
 * Dopo un cambio di abbinamento (conferma, cambio, scioglimento) segna da rileggere ciò che ne dipende: calendario e voci (stato e
 * aderenza), Dashboard, confronto dei piani e gli abbinamenti di ogni attività (una correzione può toglierlo a un'altra). Template e
 * elenco dei piani non cambiano.
 */
export function invalidateMatchQueries(queryClient: QueryClient): Promise<void> {
  return queryClient.invalidateQueries({
    predicate: (query) => query.queryKey[0] === trainingPlanKeys.all[0] && MATCH_DEPENDENT_ROOTS.some((root) => root === query.queryKey[1]),
  });
}
