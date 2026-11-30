import { identityBaseUrl, bffBaseUrl, API_BASE } from '@/shared/api/config';

// Indirizzi verso cui l'accesso porta con una navigazione a pagina intera (`window.location.assign`): vanno validati
// PRIMA, perché un `returnUrl` ostile sarebbe un reindirizzamento aperto (REQ-023, DEC-003).

/** Percorso (senza base) del `returnUrl` che `identity` manda a `/accedi?returnUrl=` (T06): il punto di autorizzazione OIDC. */
const AUTHORIZE_PATH = '/api/identity/connect/authorize';
const MAX_LENGTH = 2048;

// eslint-disable-next-line no-control-regex -- i caratteri di controllo sono proprio ciò che si vuole escludere
const CONTROL_CHARACTERS = /[\u0000-\u001f\u007f-\u009f]/;

/**
 * Valida il `returnUrl` ricevuto da `identity`: restituisce il valore solo se è un percorso LOCALE (inizia con `/`,
 * non con `//` né `/\`) che punta al punto di autorizzazione di identity (`/api/identity/connect/authorize`, con o
 * senza query). È più stretto del requisito minimo («inizia con `/api/identity/`»): un percorso diverso, `..`, barre
 * rovesciate, caratteri di controllo, frammenti o la lunghezza oltre 2048 lo scartano, e il chiamante ripiega sul login
 * del gateway. Il percorso deve coincidere ESATTAMENTE, quindi nessuna forma codificata (`%2e%2e`, `%2f`) può passare.
 */
export function safeIdentityReturnUrl(value: unknown): string | undefined {
  if (typeof value !== 'string' || value === '' || value.length > MAX_LENGTH) return undefined;
  if (!value.startsWith('/') || value.startsWith('//') || value.startsWith('/\\')) return undefined;
  if (CONTROL_CHARACTERS.test(value) || value.includes('\\') || value.includes('#')) return undefined;
  const queryAt = value.indexOf('?');
  const path = queryAt === -1 ? value : value.slice(0, queryAt);
  return path === AUTHORIZE_PATH ? value : undefined;
}

/**
 * Percorso locale (senza origine) del login del gateway: `GET <base>/bff/login?next=`. Serve come `returnUrl` di Strava,
 * che accetta solo percorsi locali; per navigare si usa `bffLoginUrl` di `authApi`.
 */
export function bffLoginPath(next: string | undefined, apiBase: string = API_BASE): string {
  const base = `${bffBaseUrl(apiBase)}/login`;
  return next === undefined ? base : `${base}?next=${encodeURIComponent(next)}`;
}

/** Avvio dell'accesso con Strava (navigazione a pagina intera): al ritorno identity porta al login del gateway. */
export function stravaStartUrl(next: string | undefined, apiBase: string = API_BASE): string {
  return `${identityBaseUrl(apiBase)}/external/strava/start?returnUrl=${encodeURIComponent(bffLoginPath(next, apiBase))}`;
}

/** Collegamento di Strava a un account già in sessione (navigazione a pagina intera): al ritorno si torna al profilo. */
export function stravaLinkUrl(apiBase: string = API_BASE): string {
  return `${identityBaseUrl(apiBase)}/external/strava/link?returnUrl=${encodeURIComponent('/profilo')}`;
}
