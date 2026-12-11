import { analyticsClient } from '@/shared/api/client';
import type { components } from '@/shared/api/analytics';
import { fieldProblems, problemCode, type FieldProblem, type ProblemCode } from './problems';
import type { ZoneMetric } from './zoneRules';

// Accesso ai dati di `analytics` e chiavi di TanStack Query.
//
// Le letture restituiscono i dati validati oppure lanciano `AnalyticsRequestError` con un `kind` che la UI sa tradurre; le
// scritture NON lanciano: restituiscono un `Result` con l'esito (rete o problema con stato HTTP, codice e errori per campo).
// Mai un testo del server, mai un valore del profilo negli URL (le richieste portano i valori solo nel corpo) né nei messaggi.

export type ProfileResponse = components['schemas']['ProfileResponse'];
export type ProfileKindState = components['schemas']['ProfileKindState'];
export type ProfileValueEntry = components['schemas']['ProfileValueEntry'];
/**
 * Il generatore tipa `explanation` (un oggetto libero chiave-valore) come `Record<string, never>`: qui lo si riporta a `unknown`,
 * che obbliga a controllare ogni valore prima di mostrarlo.
 */
export type ProposalEntry = Omit<components['schemas']['ProposalEntry'], 'explanation'> & { explanation: Record<string, unknown> };
export type ZonesResponse = components['schemas']['ZonesResponse'];
export type ZoneSet = components['schemas']['ZoneSet'];
export type ZoneBandEntry = components['schemas']['ZoneBandEntry'];
export type LoadSettings = components['schemas']['LoadSettingsResponse'];
export type StatusResponse = components['schemas']['StatusResponse'];
export type LoadResponse = components['schemas']['LoadResponse'];
export type LoadDayEntry = components['schemas']['LoadDayEntry'];
export type SummariesResponse = components['schemas']['SummariesResponse'];
export type PeriodSummaryEntry = components['schemas']['PeriodSummaryEntry'];
export type SummaryTotalsEntry = components['schemas']['SummaryTotalsEntry'];
export type SportSummaryEntry = components['schemas']['SportSummaryEntry'];
export type SummaryPeriod = components['schemas']['SummaryPeriod'];
export type RecordsResponse = components['schemas']['RecordsResponse'];
export type RecordEntry = components['schemas']['RecordEntry'];
export type EstimatesResponse = components['schemas']['EstimatesResponse'];
export type Vo2maxEstimate = components['schemas']['Vo2maxEstimateEntry'];
export type FtpEstimate = components['schemas']['FtpEstimateEntry'];
export type TdeeEstimate = components['schemas']['TdeeEstimateEntry'];
export type CompareResponse = components['schemas']['CompareResponse'];
export type TotalsComparison = components['schemas']['TotalsComparisonEntry'];
export type MetricComparison = components['schemas']['MetricComparisonEntry'];
export type FormulaSport = components['schemas']['FormulaSport'];
export type ActivityMetrics = components['schemas']['ActivityMetricsResponse'];
export type ActivityZone = components['schemas']['ActivityZoneEntry'];
export type ActivityAnomaly = components['schemas']['AnomalyReportEntry'];
export type ActivityOmission = components['schemas']['OmissionEntry'];

export type RequestErrorKind = 'network' | 'bad-request' | 'not-found' | 'server' | 'unexpected';

export class AnalyticsRequestError extends Error {
  readonly kind: RequestErrorKind;
  readonly status: number | undefined;
  /** Codice noto del `type` del problema (es. `range-too-large`), se il server ne ha mandato uno; mai il testo del server. */
  readonly code: ProblemCode | undefined;

  constructor(kind: RequestErrorKind, status?: number, code?: ProblemCode) {
    super(kind);
    this.name = 'AnalyticsRequestError';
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
export type Failure = { kind: 'network' } | { kind: 'problem'; status: number; code: ProblemCode | undefined; fields: FieldProblem[] };

export type Result<T> = { ok: true; data: T } | { ok: false; failure: Failure };

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

export function isProfile(value: unknown): value is ProfileResponse {
  return (
    isRecord(value) &&
    Array.isArray(value.kinds) &&
    value.kinds.every((kind) => isRecord(kind) && typeof kind.kind === 'string' && Array.isArray(kind.history)) &&
    Array.isArray(value.pendingProposals) &&
    value.pendingProposals.every((p) => isRecord(p) && typeof p.id === 'string' && typeof p.kind === 'string')
  );
}

export function isZones(value: unknown): value is ZonesResponse {
  return (
    isRecord(value) &&
    Array.isArray(value.metrics) &&
    value.metrics.every((m) => isRecord(m) && typeof m.metric === 'string' && Array.isArray(m.sports))
  );
}

export function isLoadSettings(value: unknown): value is LoadSettings {
  return isRecord(value) && typeof value.ctlDays === 'number' && typeof value.atlDays === 'number';
}

export function isStatus(value: unknown): value is StatusResponse {
  return isRecord(value) && (value.state === 'idle' || value.state === 'recomputing') && typeof value.openJobs === 'number';
}

function isArrayOf<T>(value: unknown, check: (item: unknown) => item is T): value is T[] {
  return Array.isArray(value) && value.every(check);
}

const isNumber = (value: unknown): value is number => typeof value === 'number' && Number.isFinite(value);
const isString = (value: unknown): value is string => typeof value === 'string';

function isTotals(value: unknown): value is SummaryTotalsEntry {
  return (
    isRecord(value) &&
    isNumber(value.distanceMeters) &&
    isNumber(value.movingSeconds) &&
    isNumber(value.elevationGainMeters) &&
    isNumber(value.tss) &&
    isNumber(value.activityCount)
  );
}

const isSportTotals = (value: unknown): value is SportSummaryEntry => isRecord(value) && isString(value.sport) && isTotals(value.totals);

function isLoadDay(value: unknown): value is LoadDayEntry {
  return isRecord(value) && isString(value.day) && isNumber(value.load) && isNumber(value.ctl) && isNumber(value.atl) && isNumber(value.tsb);
}

export function isLoad(value: unknown): value is LoadResponse {
  return (
    isRecord(value) &&
    isNumber(value.ctlDays) &&
    isNumber(value.atlDays) &&
    isString(value.method) &&
    isArrayOf(value.days, isLoadDay) &&
    typeof value.recomputing === 'boolean'
  );
}

function isPeriod(value: unknown): value is PeriodSummaryEntry {
  return (
    isRecord(value) && isString(value.start) && isString(value.end) && isTotals(value.total) && isArrayOf(value.bySport, isSportTotals)
  );
}

export function isSummaries(value: unknown): value is SummariesResponse {
  return (
    isRecord(value) &&
    (value.period === 'week' || value.period === 'month') &&
    isString(value.method) &&
    isArrayOf(value.periods, isPeriod) &&
    isTotals(value.total) &&
    isArrayOf(value.bySport, isSportTotals) &&
    typeof value.recomputing === 'boolean'
  );
}

function isRecordEntry(value: unknown): value is RecordEntry {
  return isRecord(value) && isString(value.sport) && isString(value.kind) && isString(value.windowKey) && isString(value.unit);
}

export function isRecords(value: unknown): value is RecordsResponse {
  return isRecord(value) && isArrayOf(value.items, isRecordEntry) && typeof value.recomputing === 'boolean';
}

const isStringArray = (value: unknown): value is string[] => isArrayOf(value, isString);

export function isEstimates(value: unknown): value is EstimatesResponse {
  if (!isRecord(value) || typeof value.recomputing !== 'boolean') return false;
  const { vo2max, ftp, tdee } = value;
  return (
    isRecord(vo2max) &&
    isArray(vo2max.points) &&
    isStringArray(vo2max.dataUsed) &&
    isStringArray(vo2max.limits) &&
    isRecord(ftp) &&
    isStringArray(ftp.dataUsed) &&
    isStringArray(ftp.limits) &&
    isRecord(tdee) &&
    isArray(tdee.days) &&
    isNumber(tdee.omittedDays)
  );
}

function isArray(value: unknown): value is unknown[] {
  return Array.isArray(value);
}

function isComparison(value: unknown): value is MetricComparison {
  return isRecord(value) && isNumber(value.a) && isNumber(value.b) && isNumber(value.difference);
}

function isTotalsComparison(value: unknown): value is TotalsComparison {
  return (
    isRecord(value) && isComparison(value.distance) && isComparison(value.movingTime) && isComparison(value.elevation) && isComparison(value.tss)
  );
}

export function isCompare(value: unknown): value is CompareResponse {
  return (
    isRecord(value) &&
    isRecord(value.a) &&
    isRecord(value.b) &&
    isString(value.method) &&
    isTotalsComparison(value.total) &&
    isArrayOf(value.bySport, (item): item is CompareResponse['bySport'][number] => isRecord(item) && isString(item.sport) && isTotalsComparison(item.comparison)) &&
    typeof value.recomputing === 'boolean'
  );
}

function isActivityZone(value: unknown): value is ActivityZone {
  return (
    isRecord(value) &&
    isString(value.metric) &&
    isArrayOf(value.limits, isNumber) &&
    isArrayOf(value.seconds, isNumber) &&
    isNumber(value.totalSeconds)
  );
}

const isOmission = (value: unknown): value is ActivityOmission => isRecord(value) && isString(value.key) && isString(value.reason);

function isAnomaly(value: unknown): value is ActivityAnomaly {
  return isRecord(value) && isString(value.stream) && isString(value.kind) && isNumber(value.count) && isNumber(value.affectedSeconds);
}

/** Metriche di un'attività: solo la forma che la sezione del dettaglio usa; i valori mancanti (`null`) sono ammessi dove il servizio li prevede. */
export function isActivityMetrics(value: unknown): value is ActivityMetrics {
  return (
    isRecord(value) &&
    isString(value.sport) &&
    (value.load === null || (isRecord(value.load) && isNumber(value.load.tss) && isString(value.load.method))) &&
    (value.normalizedPower === null || isNumber(value.normalizedPower)) &&
    (value.intensityFactor === null || isNumber(value.intensityFactor)) &&
    (value.pacePer100m === null || isNumber(value.pacePer100m)) &&
    isArrayOf(value.zones, isActivityZone) &&
    isArrayOf(value.omitted, isOmission) &&
    isArrayOf(value.anomalies, isAnomaly) &&
    isNumber(value.algorithmVersion) &&
    typeof value.recomputing === 'boolean'
  );
}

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
    throw new AnalyticsRequestError('network');
  }
  const { data, error, response } = result;
  if (!response.ok) throw new AnalyticsRequestError(kindForStatus(response.status), response.status, problemCode(error));
  if (!isValid(data)) throw new AnalyticsRequestError('unexpected', response.status);
  return data;
}

async function write<T>(send: () => Promise<RawResult>, isValid?: (data: unknown) => data is T): Promise<Result<T>> {
  let result: RawResult;
  try {
    result = await send();
  } catch {
    return { ok: false, failure: { kind: 'network' } };
  }
  const { data, error, response } = result;
  if (!response.ok) {
    return {
      ok: false,
      failure: { kind: 'problem', status: response.status, code: problemCode(error), fields: fieldProblems(error) },
    };
  }
  if (isValid && !isValid(data)) {
    return { ok: false, failure: { kind: 'problem', status: response.status, code: undefined, fields: [] } };
  }
  return { ok: true, data: data as T };
}

const isEntry = (value: unknown): value is ProfileValueEntry => isRecord(value) && typeof value.id === 'string';
const isConfirmation = (value: unknown): value is { proposal: ProposalEntry; value: ProfileValueEntry } =>
  isRecord(value) && isRecord(value.proposal) && isEntry(value.value);
const isZoneSet = (value: unknown): value is ZoneSet => isRecord(value) && typeof value.metric === 'string';
const isNothing = (value: unknown): value is undefined => value === undefined || value === null || value === '';

/** Metriche di un'attività (zone, carico, omissioni, anomalie). 404 (`not-found`): sconosciuta, altrui o non ancora calcolata. */
export function fetchActivityMetrics(activityId: string, signal?: AbortSignal): Promise<ActivityMetrics> {
  return read(() => analyticsClient.GET('/activities/{activityId}/metrics', { params: { path: { activityId } }, signal }), isActivityMetrics);
}

export function fetchProfile(signal?: AbortSignal): Promise<ProfileResponse> {
  return read(() => analyticsClient.GET('/profile', { signal }), isProfile);
}

export function fetchZones(signal?: AbortSignal): Promise<ZonesResponse> {
  return read(() => analyticsClient.GET('/zones', { signal }), isZones);
}

export function fetchLoadSettings(signal?: AbortSignal): Promise<LoadSettings> {
  return read(() => analyticsClient.GET('/load/settings', { signal }), isLoadSettings);
}

export function fetchStatus(signal?: AbortSignal): Promise<StatusResponse> {
  return read(() => analyticsClient.GET('/status', { signal }), isStatus);
}

/** Parametri di un intervallo di date (`yyyy-MM-dd`, giorni UTC): sono date di calendario, non dati sulla salute. */
export interface DateRange {
  from: string;
  to: string;
}

export function fetchLoad({ from, to }: DateRange, signal?: AbortSignal): Promise<LoadResponse> {
  return read(() => analyticsClient.GET('/load', { params: { query: { from, to } }, signal }), isLoad);
}

export function fetchSummaries(period: SummaryPeriod, { from, to }: DateRange, signal?: AbortSignal): Promise<SummariesResponse> {
  return read(() => analyticsClient.GET('/summaries', { params: { query: { period, from, to } }, signal }), isSummaries);
}

export function fetchRecords(signal?: AbortSignal): Promise<RecordsResponse> {
  return read(() => analyticsClient.GET('/records', { signal }), isRecords);
}

export function fetchEstimates(range: DateRange | undefined, signal?: AbortSignal): Promise<EstimatesResponse> {
  return read(() => analyticsClient.GET('/estimates', { params: { query: range ?? {} }, signal }), isEstimates);
}

export function fetchCompare(a: DateRange, b: DateRange, signal?: AbortSignal): Promise<CompareResponse> {
  return read(
    () => analyticsClient.GET('/compare', { params: { query: { aFrom: a.from, aTo: a.to, bFrom: b.from, bTo: b.to } }, signal }),
    isCompare,
  );
}

export interface ProfileValueInput {
  kind: string;
  validFrom: string;
  value: number | string;
}

/** Crea o corregge il valore di un tipo a una data (idempotente per tipo e data). */
export function putProfileValue(input: ProfileValueInput): Promise<Result<ProfileValueEntry>> {
  return write(() => analyticsClient.PUT('/profile/values', { body: input }), isEntry);
}

export function deleteProfileValue(id: string): Promise<Result<undefined>> {
  return write(() => analyticsClient.DELETE('/profile/values/{id}', { params: { path: { id } } }), isNothing);
}

export function confirmProposal(id: string) {
  return write(() => analyticsClient.POST('/profile/proposals/{id}/confirm', { params: { path: { id } } }), isConfirmation);
}

export function rejectProposal(id: string): Promise<Result<ProposalEntry>> {
  const isProposal = (value: unknown): value is ProposalEntry => isRecord(value) && typeof value.id === 'string';
  return write(() => analyticsClient.POST('/profile/proposals/{id}/reject', { params: { path: { id } } }), isProposal);
}

export function putZoneLimits(metric: ZoneMetric, limits: number[]): Promise<Result<ZoneSet>> {
  return write(() => analyticsClient.PUT('/zones/{metric}', { params: { path: { metric } }, body: { limits } }), isZoneSet);
}

export function resetZones(metric: ZoneMetric): Promise<Result<undefined>> {
  return write(() => analyticsClient.DELETE('/zones/{metric}', { params: { path: { metric } } }), isNothing);
}

export function putLoadSettings(settings: LoadSettings): Promise<Result<LoadSettings>> {
  return write(() => analyticsClient.PUT('/load/settings', { body: settings }), isLoadSettings);
}

export const analyticsKeys = {
  all: ['analytics'] as const,
  profile: () => [...analyticsKeys.all, 'profile'] as const,
  zones: () => [...analyticsKeys.all, 'zones'] as const,
  loadSettings: () => [...analyticsKeys.all, 'load-settings'] as const,
  status: () => [...analyticsKeys.all, 'status'] as const,
  // Letture di analisi: le date e il periodo fanno parte della chiave (sono parametri di calendario, non dati sulla salute).
  load: (range: DateRange) => [...analyticsKeys.all, 'load', range.from, range.to] as const,
  summaries: (period: SummaryPeriod, range: DateRange) => [...analyticsKeys.all, 'summaries', period, range.from, range.to] as const,
  records: () => [...analyticsKeys.all, 'records'] as const,
  estimates: (range: DateRange | undefined) => [...analyticsKeys.all, 'estimates', range?.from ?? 'default', range?.to ?? 'default'] as const,
  // L'id dell'attività non è un dato sulla salute (compare già nell'indirizzo del dettaglio).
  activityMetrics: (activityId: string) => [...analyticsKeys.all, 'activity-metrics', activityId] as const,
  compare: (a: DateRange, b: DateRange) => [...analyticsKeys.all, 'compare', a.from, a.to, b.from, b.to] as const,
};
