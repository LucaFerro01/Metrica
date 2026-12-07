import type { components } from '@/shared/api/ingestion';
import { ingestionClient } from '@/shared/api/client';

// Stato e risincronizzazione di Strava (`GET`/`POST /api/ingestion/strava/sync`, REQ-013, REQ-014, DEC-015). Come
// `accountApi`, ogni funzione restituisce un esito e non lancia: di un errore si tiene solo lo stato HTTP e il codice del
// `type` (`urn:metrica:problem:<codice>`), mai il `title` o il `detail` del server. Nessun token passa di qui.

type RawSync = components['schemas']['StravaSyncResponse'];

/** Stati di sincronizzazione noti (`StravaSyncStatus` di `ingestion`). */
export const SYNC_STATUSES = ['not_started', 'running', 'completed', 'error', 'revoked'] as const;
export type SyncStatus = (typeof SYNC_STATUSES)[number];

/** Codici di errore di uno stato `error` (`ErrorCode`). Un codice nuovo del server vale «errore generico». */
export const SYNC_ERROR_CODES = ['reauth-required', 'missing-scope', 'backfill-failed'] as const;
export type SyncErrorCode = (typeof SYNC_ERROR_CODES)[number];

/** Stato di sincronizzazione validato: lo `status` è sempre uno dei noti e `errorCode` è noto oppure assente. */
export interface StravaSync {
  status: SyncStatus;
  foundCount: number;
  importedCount: number;
  failedCount: number;
  errorCode: SyncErrorCode | undefined;
  lastSyncedAt: string | undefined;
  pausedUntil: string | undefined;
}

export const SYNC_PROBLEM_CODES = ['sync-in-progress', 'not-linked', 'service-unavailable'] as const;
export type SyncProblemCode = (typeof SYNC_PROBLEM_CODES)[number];

export type SyncFailure = { kind: 'network' } | { kind: 'problem'; status: number; code: SyncProblemCode | undefined };
export type SyncResult = { ok: true; data: StravaSync } | { ok: false; failure: SyncFailure };

/** Errore da usare dentro `useQuery` (che si aspetta un'eccezione). */
export class SyncRequestError extends Error {
  readonly failure: SyncFailure;
  constructor(failure: SyncFailure) {
    super('strava-sync-request-failed');
    this.name = 'SyncRequestError';
    this.failure = failure;
  }
}

const TYPE_PREFIX = 'urn:metrica:problem:';

/** Codice noto del `type` di un corpo di errore; `undefined` se il corpo non è un problema di Metrica o il codice è nuovo. */
export function syncProblemCode(body: unknown): SyncProblemCode | undefined {
  if (typeof body !== 'object' || body === null) return undefined;
  const type = (body as Record<string, unknown>).type;
  if (typeof type !== 'string' || !type.startsWith(TYPE_PREFIX)) return undefined;
  const code = type.slice(TYPE_PREFIX.length);
  return SYNC_PROBLEM_CODES.find((known) => known === code);
}

const count = (value: unknown): value is number => typeof value === 'number' && Number.isFinite(value) && value >= 0;
const instant = (value: unknown): string | undefined =>
  typeof value === 'string' && Number.isFinite(Date.parse(value)) ? value : undefined;

/** Valida il corpo: forma inattesa o `status` sconosciuto → `undefined` (non lo si interpreta). */
export function parseSync(data: unknown): StravaSync | undefined {
  if (typeof data !== 'object' || data === null) return undefined;
  const raw = data as Partial<Record<keyof RawSync, unknown>>;
  const status = SYNC_STATUSES.find((known) => known === raw.status);
  if (!status || !count(raw.foundCount) || !count(raw.importedCount) || !count(raw.failedCount)) return undefined;
  return {
    status,
    foundCount: raw.foundCount,
    importedCount: raw.importedCount,
    failedCount: raw.failedCount,
    errorCode: SYNC_ERROR_CODES.find((known) => known === raw.errorCode),
    lastSyncedAt: instant(raw.lastSyncedAt),
    pausedUntil: instant(raw.pausedUntil),
  };
}

interface Raw {
  data?: unknown;
  error?: unknown;
  response: Response;
}

async function call(request: () => Promise<Raw>): Promise<SyncResult> {
  let raw: Raw;
  try {
    raw = await request();
  } catch {
    return { ok: false, failure: { kind: 'network' } };
  }
  const { response } = raw;
  if (!response.ok) {
    return { ok: false, failure: { kind: 'problem', status: response.status, code: syncProblemCode(raw.error) } };
  }
  const data = parseSync(raw.data);
  if (data === undefined) return { ok: false, failure: { kind: 'problem', status: response.status, code: undefined } };
  return { ok: true, data };
}

/** `GET /strava/sync`: lo stato dell'utente della sessione. */
export function fetchSync(signal?: AbortSignal): Promise<SyncResult> {
  return call(() => ingestionClient.GET('/strava/sync', { signal }));
}

/** `POST /strava/sync` (202 con lo stato; 409 `sync-in-progress`; 404 `not-linked`; 503 `service-unavailable`). */
export function startSync(): Promise<SyncResult> {
  return call(() => ingestionClient.POST('/strava/sync'));
}
