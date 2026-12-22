import createClient, { type Middleware } from 'openapi-fetch';
import type { paths as ActivitiesPaths } from './activities';
import { activitiesBaseUrl, analyticsBaseUrl, API_BASE, identityBaseUrl, ingestionBaseUrl, trainingPlanBaseUrl } from './config';
import type { paths as AnalyticsPaths } from './analytics';
import { csrfMiddleware } from './csrf';
import type { paths as IdentityPaths } from './identity';
import type { paths as IngestionPaths } from './ingestion';
import type { paths as TrainingPlanPaths } from './training-plan';
import { notifyUnauthorized } from './sessionEvents';

// Cinque istanze di openapi-fetch, una per servizio, con i tipi generati da `pnpm gen:api`
// (REQ-029). Il web dialoga solo con il gateway (REQ-025). Le factory accettano la base dell'API
// (non quella del singolo servizio) per poter essere provate con un URL assoluto.
//
// Tutte aggiungono l'intestazione anti-CSRF ai metodi non sicuri (DEC-011). Un 401 di `activities`, di
// `ingestion`, di `analytics` e di `training-plan` vuol dire sessione non più valida e si segnala (REQ-023); quello di `identity` NO: lì il 401
// `unauthenticated` (cookie di identity scaduto) lo gestisce ogni pagina, e `invalid-credentials` non è un 401.

/**
 * Chiama sempre il `fetch` globale CORRENTE, non quello catturato alla creazione del client: così un test può
 * sostituirlo (`vi.stubGlobal('fetch', ...)`) anche dopo che il client di modulo è stato costruito.
 */
const globalFetch: typeof fetch = (input, init) => globalThis.fetch(input, init);

/**
 * Base relativa (`/api`) → assoluta rispetto all'origine della pagina. Nel browser è equivalente; serve dove
 * `new Request('/api/...')` non può risolvere un URL relativo (jsdom, Node). Una base già assoluta non cambia.
 */
export function resolveApiBase(base: string, origin: string | undefined = globalThis.location?.origin): string {
  if (!origin || origin === 'null' || /^[a-z][a-z\d+.-]*:/i.test(base)) return base;
  return new URL(base === '' ? '/' : base, origin).href.replace(/\/+$/, '');
}

/** Segnala la sessione non più valida quando il servizio protetto risponde 401. */
const unauthorizedMiddleware: Middleware = {
  onResponse({ response }) {
    if (response.status === 401) notifyUnauthorized();
    return response;
  },
};

export function createActivitiesClient(apiBase: string = API_BASE, fetchImpl: typeof fetch = globalFetch) {
  const client = createClient<ActivitiesPaths>({
    baseUrl: resolveApiBase(activitiesBaseUrl(apiBase)),
    fetch: fetchImpl,
  });
  client.use(csrfMiddleware, unauthorizedMiddleware);
  return client;
}

export function createIngestionClient(apiBase: string = API_BASE, fetchImpl: typeof fetch = globalFetch) {
  const client = createClient<IngestionPaths>({ baseUrl: resolveApiBase(ingestionBaseUrl(apiBase)), fetch: fetchImpl });
  client.use(csrfMiddleware, unauthorizedMiddleware);
  return client;
}

export function createAnalyticsClient(apiBase: string = API_BASE, fetchImpl: typeof fetch = globalFetch) {
  const client = createClient<AnalyticsPaths>({ baseUrl: resolveApiBase(analyticsBaseUrl(apiBase)), fetch: fetchImpl });
  client.use(csrfMiddleware, unauthorizedMiddleware);
  return client;
}

export function createTrainingPlanClient(apiBase: string = API_BASE, fetchImpl: typeof fetch = globalFetch) {
  const client = createClient<TrainingPlanPaths>({ baseUrl: resolveApiBase(trainingPlanBaseUrl(apiBase)), fetch: fetchImpl });
  client.use(csrfMiddleware, unauthorizedMiddleware);
  return client;
}

export function createIdentityClient(apiBase: string = API_BASE, fetchImpl: typeof fetch = globalFetch) {
  const client = createClient<IdentityPaths>({ baseUrl: resolveApiBase(identityBaseUrl(apiBase)), fetch: fetchImpl });
  client.use(csrfMiddleware);
  return client;
}

export const activitiesClient = createActivitiesClient();
export const ingestionClient = createIngestionClient();
export const analyticsClient = createAnalyticsClient();
export const trainingPlanClient = createTrainingPlanClient();
export const identityClient = createIdentityClient();
