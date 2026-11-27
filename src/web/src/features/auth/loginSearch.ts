import { sanitizeNext } from './next';

/** Avvisi che la pagina di accesso può mostrare (valori fissi: mai testo arbitrario dall'indirizzo). */
export const LOGIN_NOTICES = ['identity-logout-failed'] as const;
export type LoginNotice = (typeof LOGIN_NOTICES)[number];

export interface LoginSearch {
  /** Percorso locale a cui tornare dopo l'accesso (già validato). */
  next?: string;
  notice?: LoginNotice;
}

/** `validateSearch` di `/accedi`: scarta ogni valore non valido (un `next` ostile non arriva mai alla pagina). */
export function parseLoginSearch(search: Record<string, unknown>): LoginSearch {
  const notice = LOGIN_NOTICES.find((value) => value === search.notice);
  return { next: sanitizeNext(search.next), notice };
}
