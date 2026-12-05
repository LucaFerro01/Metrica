import type { components } from '@/shared/api/identity';
import { identityClient } from '@/shared/api/client';
import { problemCode, type IdentityResult } from './problem';

// Chiamate agli endpoint di `identity` (dietro il gateway, senza sessione del gateway: `/api/identity/*`). Ogni funzione
// restituisce un esito, non lancia: di un errore si tiene solo lo stato HTTP e il codice del `type` (`problem.ts`),
// mai il testo del server. Le password passano solo nel corpo della richiesta: nessun log, nessuna copia.

export type Account = components['schemas']['AccountResponse'];

interface Raw {
  data?: unknown;
  error?: unknown;
  response: Response;
}

async function call<T>(request: () => Promise<Raw>, parse: (data: unknown) => T | undefined): Promise<IdentityResult<T>> {
  let raw: Raw;
  try {
    raw = await request();
  } catch {
    return { ok: false, failure: { kind: 'network' } };
  }
  const { response } = raw;
  if (!response.ok) {
    return { ok: false, failure: { kind: 'problem', status: response.status, code: problemCode(raw.error) } };
  }
  const data = parse(raw.data);
  // 2xx con un corpo di forma inattesa: non lo si interpreta (stato come errore senza codice).
  if (data === undefined) return { ok: false, failure: { kind: 'problem', status: response.status, code: undefined } };
  return { ok: true, data };
}

const nothing = (): true => true;

function parseAccount(data: unknown): Account | undefined {
  if (typeof data !== 'object' || data === null) return undefined;
  const { id, displayName, email, hasPassword, stravaLinked, stravaStatus } = data as Record<string, unknown>;
  if (
    typeof id !== 'string' ||
    typeof displayName !== 'string' ||
    !(typeof email === 'string' || email === null) ||
    typeof hasPassword !== 'boolean' ||
    typeof stravaLinked !== 'boolean' ||
    typeof stravaStatus !== 'string'
  ) {
    return undefined;
  }
  return { id, displayName, email, hasPassword, stravaLinked, stravaStatus };
}

/** `GET /account/me`: il profilo (401 `unauthenticated` se il cookie di identity manca o è scaduto). */
export function fetchAccount(): Promise<IdentityResult<Account>> {
  return call(() => identityClient.GET('/account/me'), parseAccount);
}

export function loginWithPassword(email: string, password: string): Promise<IdentityResult<true>> {
  return call(() => identityClient.POST('/account/login', { body: { email, password } }), nothing);
}

export function registerAccount(email: string, displayName: string, password: string): Promise<IdentityResult<Account>> {
  return call(() => identityClient.POST('/account/register', { body: { email, displayName, password } }), parseAccount);
}

export function updateDisplayName(displayName: string): Promise<IdentityResult<Account>> {
  return call(() => identityClient.PUT('/account/profile', { body: { displayName } }), parseAccount);
}

export function changePassword(currentPassword: string, newPassword: string): Promise<IdentityResult<true>> {
  return call(() => identityClient.POST('/account/password', { body: { currentPassword, newPassword } }), nothing);
}

export function addCredentials(email: string, password: string): Promise<IdentityResult<Account>> {
  return call(() => identityClient.POST('/account/credentials', { body: { email, password } }), parseAccount);
}

export function unlinkStrava(): Promise<IdentityResult<true>> {
  return call(() => identityClient.DELETE('/external/strava'), nothing);
}

/** `GET /external/providers`: `true` solo se la risposta dice esplicitamente `strava: true`; ogni altro esito è `false`. */
export async function fetchStravaAvailable(): Promise<boolean> {
  const result = await call(
    () => identityClient.GET('/external/providers'),
    (data) => (typeof data === 'object' && data !== null && typeof (data as { strava?: unknown }).strava === 'boolean'
      ? (data as { strava: boolean })
      : undefined),
  );
  return result.ok && result.data.strava;
}
