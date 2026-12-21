import { screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { vi } from 'vitest';
import { activityId, jsonResponse, makeDetail, type Detail } from './fakeActivitiesApi';
import { stubAnalyticsApi } from './fakeAnalyticsApi';
import { stubTrainingPlanApi, type StubOptions } from './fakeTrainingPlanApi';
import { renderApp } from './renderApp';

/** Identificativo e data fissi dell'attività dei test dell'abbinamento (corsa del 14 dicembre 2026, giorno UTC). */
export const MATCH_ACTIVITY_ID = activityId(7);
export const MATCH_ACTIVITY_START = '2026-12-14T07:30:00+00:00';

export function runDetail(overrides: Partial<Detail> = {}): Detail {
  return makeDetail(7, { id: MATCH_ACTIVITY_ID, sport: 'run', startTime: MATCH_ACTIVITY_START, ...overrides });
}

interface MountOptions {
  /** Trattiene la lettura dell'abbinamento dell'attività finché la promessa non si risolve. */
  holdMatch?: Promise<void>;
  detail?: Detail;
}

/**
 * Monta il dettaglio di un'attività (italiano) con `activities`, `analytics` e `training-plan` simulate sullo stesso `fetch`. Il dettaglio
 * è quello di una corsa (`runDetail`); l'abbinamento si prova con le attività e le voci passate a `training-plan`.
 */
export async function mountActivityMatch(options: StubOptions = {}, { holdMatch, detail = runDetail() }: MountOptions = {}) {
  const api = stubTrainingPlanApi(options);
  const planFetch = globalThis.fetch;
  stubAnalyticsApi();
  const analyticsFetch = globalThis.fetch;
  vi.stubGlobal('fetch', async (request: Request) => {
    const url = new URL(request.url);
    if (url.pathname === `/api/activities/${detail.id}`) return jsonResponse(detail);
    if (url.pathname.startsWith('/api/analytics/')) return analyticsFetch(request);
    if (holdMatch && url.pathname.endsWith('/match') && url.pathname.includes('/activities/')) await holdMatch;
    return planFetch(request);
  });
  // Le sezioni si caricano a richiesta (chunk): scaldare i moduli prima evita che il primo test paghi il costo di trasformazione dentro il timeout di `findBy`.
  await Promise.all([import('@/features/training-plan'), import('@/features/analytics')]);
  const view = await renderApp(`/activities/${detail.id}`);
  await screen.findByRole('heading', { level: 1, name: 'Corsa' });
  return { api, ...view, user: userEvent.setup() };
}
