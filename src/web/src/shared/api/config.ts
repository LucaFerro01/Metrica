// Configurazione della base URL dell'API (DEC-007, DEC-015, REQ-038).
//
// `VITE_API_BASE_URL` (in `.env.example`) è la base vista dal browser; predefinita `/api`, che il dev
// server di Vite inoltra al gateway. In un guscio nativo o con un gateway su un'altra origine si usa
// un URL assoluto. Da questa base derivano le basi dei client:
//   activities: <base>            percorsi OpenAPI /activities e /activities/{id}   (gateway: /api/activities → /activities)
//   ingestion:  <base>/ingestion  percorso OpenAPI /uploads                          (gateway: /api/ingestion/uploads → /uploads)
//   analytics:  <base>/analytics  percorsi OpenAPI /profile, /zones, /load, /status…  (gateway: /api/analytics/profile → /profile)
//   training-plan: <base>/training-plan  percorsi OpenAPI /templates, /calendar, /plans, /dashboard…  (gateway: /api/training-plan/calendar → /calendar)
//   identity:   <base>/identity   percorsi OpenAPI /account/*, /external/*           (gateway: /api/identity/account/login → /account/login)
//   bff:        <base>/bff        endpoint del gateway (session, logout, login), senza OpenAPI

export const DEFAULT_API_BASE = '/api';

/** Toglie spazi e barre finali; vuoto/assente → `/api`. `/` (API servita dalla radice) diventa la base vuota. */
export function normalizeApiBase(raw: string | undefined): string {
  const trimmed = (raw ?? '').trim();
  if (trimmed === '') return DEFAULT_API_BASE;
  return trimmed.replace(/\/+$/, '');
}

export function activitiesBaseUrl(apiBase: string): string {
  return apiBase;
}

export function ingestionBaseUrl(apiBase: string): string {
  return `${apiBase}/ingestion`;
}

export function analyticsBaseUrl(apiBase: string): string {
  return `${apiBase}/analytics`;
}

export function trainingPlanBaseUrl(apiBase: string): string {
  return `${apiBase}/training-plan`;
}

export function identityBaseUrl(apiBase: string): string {
  return `${apiBase}/identity`;
}

export function bffBaseUrl(apiBase: string): string {
  return `${apiBase}/bff`;
}

export const API_BASE = normalizeApiBase(import.meta.env.VITE_API_BASE_URL);
export const ACTIVITIES_BASE_URL = activitiesBaseUrl(API_BASE);
export const INGESTION_BASE_URL = ingestionBaseUrl(API_BASE);
export const ANALYTICS_BASE_URL = analyticsBaseUrl(API_BASE);
export const TRAINING_PLAN_BASE_URL = trainingPlanBaseUrl(API_BASE);
export const IDENTITY_BASE_URL = identityBaseUrl(API_BASE);
export const BFF_BASE_URL = bffBaseUrl(API_BASE);
/** File della mappa (sfondo, font, icone): `VITE_MAPS_BASE_URL`, predefinita `<base>/maps` sul gateway (stessa origine). */
export const MAPS_BASE_URL = (import.meta.env.VITE_MAPS_BASE_URL ?? '').trim().replace(/\/+$/, '') || `${API_BASE}/maps`;
