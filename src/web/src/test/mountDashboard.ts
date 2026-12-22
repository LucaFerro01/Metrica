import { screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { vi } from 'vitest';
import { stubAnalyticsApi, type StubOptions as AnalyticsOptions } from './fakeAnalyticsApi';
import { stubTrainingPlanApi, type StubOptions } from './fakeTrainingPlanApi';
import { renderApp } from './renderApp';

interface MountOptions {
  /** Trattiene la lettura della Dashboard finché la promessa non si risolve (per provare lo stato di caricamento). */
  holdDashboard?: Promise<void>;
  /** Opzioni dell'API `analytics` simulata (la curva CTL/ATL/TSB si legge da lì). */
  analytics?: AnalyticsOptions;
  path?: string;
}

/**
 * Monta la Dashboard (italiano) con `training-plan` e `analytics` simulate sullo stesso `fetch`: le richieste a `/api/analytics/*` vanno
 * al finto di analisi, tutte le altre a quello di `training-plan`. Il «oggi» della Dashboard è quello della risposta (`today`), non
 * l'orologio: nessun orologio finto. Attende il titolo della pagina.
 */
export async function mountDashboard(options: StubOptions = {}, { holdDashboard, analytics, path = '/dashboard' }: MountOptions = {}) {
  const api = stubTrainingPlanApi(options);
  const planFetch = globalThis.fetch;
  const analyticsApi = stubAnalyticsApi(analytics);
  const analyticsFetch = globalThis.fetch;
  vi.stubGlobal('fetch', async (request: Request) => {
    const url = new URL(request.url);
    if (url.pathname.startsWith('/api/analytics/')) return analyticsFetch(request);
    if (holdDashboard && url.pathname.endsWith('/dashboard')) await holdDashboard;
    return planFetch(request);
  });
  // Pagina e curva si caricano a richiesta (chunk): scaldare i moduli prima evita che il primo test paghi il costo di trasformazione dentro il timeout di `findBy`.
  await Promise.all([import('@/features/training-plan'), import('@/features/analytics')]);
  const view = await renderApp(path);
  await screen.findByRole('heading', { level: 1, name: 'Dashboard' });
  return { api, analyticsApi, ...view, user: userEvent.setup() };
}
