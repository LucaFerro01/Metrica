/**
 * Esiti con cui `identity` riporta al Profilo dopo un collegamento con Strava non riuscito (`/profilo?error=`).
 * Elenco FISSO: un valore diverso si scarta e nessun testo del server arriva mai alla pagina.
 */
export const PROFILE_ERRORS = ['strava-already-linked', 'strava-session', 'strava-denied', 'strava-unavailable'] as const;
export type ProfileError = (typeof PROFILE_ERRORS)[number];

export interface ProfileSearch {
  error?: ProfileError;
}

/** `validateSearch` di `/profilo`: tiene solo un codice dell'elenco fisso. */
export function parseProfileSearch(search: Record<string, unknown>): ProfileSearch {
  return { error: PROFILE_ERRORS.find((value) => value === search.error) };
}
