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

export type RequestErrorKind = 'network' | 'bad-request' | 'not-found' | 'server' | 'unexpected';

export class AnalyticsRequestError extends Error {
  readonly kind: RequestErrorKind;
  readonly status: number | undefined;

  constructor(kind: RequestErrorKind, status?: number) {
    super(kind);
    this.name = 'AnalyticsRequestError';
    this.kind = kind;
    this.status = status;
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
  const { data, response } = result;
  if (!response.ok) throw new AnalyticsRequestError(kindForStatus(response.status), response.status);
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
};
