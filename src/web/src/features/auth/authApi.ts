import { bffBaseUrl, API_BASE } from '@/shared/api/config';
import { createIdentityClient, resolveApiBase } from '@/shared/api/client';
import { CSRF_HEADER, CSRF_VALUE } from '@/shared/api/csrf';

// Chiamate di sessione e di uscita (T12; DEC-003, DEC-012, DEC-018). Del server non si usa mai un testo: solo lo
// stato HTTP e, per la sessione, due campi dopo averne controllato il tipo.

export interface Session {
  userId: string;
  displayName: string;
}

/** Errore dell'uscita del gateway: la sessione potrebbe essere ancora viva, quindi l'uscita non è riuscita. */
export class SignOutError extends Error {
  constructor() {
    super('sign-out-failed');
    this.name = 'SignOutError';
  }
}

function bffUrl(apiBase: string, path: string): string {
  return `${resolveApiBase(bffBaseUrl(apiBase))}${path}`;
}

/**
 * `GET <base>/bff/session`: la sessione se c'è, `null` con 401 (non autenticato: non è un errore). Qualunque altro
 * esito (rete, 5xx, corpo di forma inattesa) lancia: non si sa se l'utente è dentro o fuori.
 */
export async function fetchSession(apiBase: string = API_BASE): Promise<Session | null> {
  const response = await globalThis.fetch(
    new Request(bffUrl(apiBase, '/session'), { headers: { Accept: 'application/json' }, credentials: 'same-origin' }),
  );
  if (response.status === 401) return null;
  if (!response.ok) throw new Error(`session-${response.status}`);
  const body: unknown = await response.json().catch(() => undefined);
  if (typeof body !== 'object' || body === null) throw new Error('session-unexpected');
  const { userId, displayName } = body as Record<string, unknown>;
  if (typeof userId !== 'string' || userId === '' || typeof displayName !== 'string') {
    throw new Error('session-unexpected');
  }
  return { userId, displayName };
}

/**
 * Uscita (DEC-018): prima `POST <base>/bff/logout` (revoca e rimuove la sessione del gateway), poi
 * `POST <base>/identity/account/logout` (cancella il cookie di identity). Se la seconda fallisce NON blocca:
 * l'esito dice `identityLogoutFailed` e la schermata mostra un avviso. Se fallisce la prima (rete o stato diverso
 * da 2xx/401) lancia `SignOutError`: la sessione potrebbe essere ancora valida, quindi non si finge l'uscita.
 * Un 401 dal gateway vuol dire sessione già chiusa: si procede.
 */
export async function signOut(apiBase: string = API_BASE): Promise<{ identityLogoutFailed: boolean }> {
  try {
    const response = await globalThis.fetch(
      new Request(bffUrl(apiBase, '/logout'), {
        method: 'POST',
        headers: { [CSRF_HEADER]: CSRF_VALUE },
        credentials: 'same-origin',
      }),
    );
    if (!response.ok && response.status !== 401) throw new SignOutError();
  } catch {
    throw new SignOutError();
  }

  try {
    const { response } = await createIdentityClient(apiBase).POST('/account/logout');
    return { identityLogoutFailed: !response.ok };
  } catch {
    return { identityLogoutFailed: true };
  }
}

/** Indirizzo che avvia l'accesso OIDC del gateway e poi porta a `next` (navigazione a pagina intera, T13). */
export function bffLoginUrl(next: string | undefined, apiBase: string = API_BASE): string {
  const base = bffUrl(apiBase, '/login');
  return next === undefined ? base : `${base}?next=${encodeURIComponent(next)}`;
}
