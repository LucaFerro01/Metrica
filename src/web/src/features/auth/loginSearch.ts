import { sanitizeNext } from './next';
import { safeIdentityReturnUrl } from './returnUrl';

/** Avvisi che la pagina di accesso può mostrare (valori fissi: mai testo arbitrario dall'indirizzo). */
export const LOGIN_NOTICES = ['identity-logout-failed', 'password-changed'] as const;
export type LoginNotice = (typeof LOGIN_NOTICES)[number];

/** Errori con cui `identity` riporta all'accesso dopo un tentativo con Strava (`/accedi?error=`). */
export const LOGIN_ERRORS = ['strava-denied', 'strava-unavailable'] as const;
export type LoginError = (typeof LOGIN_ERRORS)[number];

export interface LoginSearch {
  /** Percorso locale a cui tornare dopo l'accesso (già validato). */
  next?: string;
  notice?: LoginNotice;
  error?: LoginError;
  /** Punto di autorizzazione di identity a cui tornare dopo l'accesso (già validato: `safeIdentityReturnUrl`). */
  returnUrl?: string;
}

/**
 * `validateSearch` di `/accedi` e `/registrati`: scarta ogni valore non valido (un `next` o un `returnUrl` ostile non
 * arriva mai alla pagina).
 */
export function parseLoginSearch(search: Record<string, unknown>): LoginSearch {
  return {
    next: sanitizeNext(search.next),
    notice: LOGIN_NOTICES.find((value) => value === search.notice),
    error: LOGIN_ERRORS.find((value) => value === search.error),
    returnUrl: safeIdentityReturnUrl(search.returnUrl),
  };
}
