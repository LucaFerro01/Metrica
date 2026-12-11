import { screen } from '@testing-library/react';
import { vi } from 'vitest';
import { activityId, jsonResponse, makeDetail, type Detail } from './fakeActivitiesApi';
import { stubAnalyticsApi, type StubOptions } from './fakeAnalyticsApi';
import { renderApp } from './renderApp';

/** Identificativo e data fissi dell'attività dei test del dettaglio (nessuna dipendenza dalla data odierna). */
export const DETAIL_ID = activityId(7);
export const DETAIL_START = '2026-11-18T07:30:00+00:00';

export function bikeDetail(overrides: Partial<Detail> = {}): Detail {
  return makeDetail(7, { id: DETAIL_ID, sport: 'ride', startTime: DETAIL_START, ...overrides });
}

/**
 * Monta il dettaglio di un'attività con l'API `analytics` simulata (metriche per attività incluse) e `GET /api/activities/{id}`
 * simulata. Le altre rotte di `analytics` rispondono come in `stubAnalyticsApi`.
 */
export async function mountActivityDetail(options: StubOptions = {}, detail: Detail = bikeDetail(), path = `/activities/${detail.id}`) {
  const api = stubAnalyticsApi(options);
  const analyticsFetch = globalThis.fetch;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (request: Request) => {
      const url = new URL(request.url);
      if (url.pathname === `/api/activities/${detail.id}`) return jsonResponse(detail);
      return analyticsFetch(request);
    }),
  );
  const view = await renderApp(path);
  await screen.findByRole('heading', { level: 1, name: /^(Bici|Corsa|Nuoto|Altro)$/ });
  return { api, ...view };
}
