import { screen } from '@testing-library/react';
import { vi } from 'vitest';
import { renderApp } from './renderApp';
import { stubTrainingPlanApi, type StubOptions } from './fakeTrainingPlanApi';

/** «Adesso» dei test del calendario: mercoledì 16 dicembre 2026 (settimana ISO 51), 10:00 UTC. */
export const CALENDAR_NOW = '2026-12-16T10:00:00Z';

interface MountOptions {
  /** Trattiene la lettura del calendario finché la promessa non si risolve (per provare lo stato di caricamento). */
  holdCalendar?: Promise<void>;
}

/**
 * Monta il Calendario (italiano) con l'API di `training-plan` simulata. Dell'orologio si finge solo `Date` (i timer restano veri, così
 * `waitFor` e le query funzionano): chi chiama deve ripristinarlo con `vi.useRealTimers()` a fine test. Attende il titolo della pagina.
 */
export async function mountCalendar(options: StubOptions = {}, { holdCalendar }: MountOptions = {}) {
  vi.useFakeTimers({ toFake: ['Date'], now: new Date(CALENDAR_NOW) });
  const api = stubTrainingPlanApi(options);
  if (holdCalendar) {
    const inner = globalThis.fetch;
    vi.stubGlobal('fetch', async (request: Request) => {
      if (new URL(request.url).pathname.endsWith('/calendar')) await holdCalendar;
      return inner(request);
    });
  }
  const view = await renderApp('/calendario');
  await screen.findByRole('heading', { level: 1, name: 'Calendario' });
  return { api, ...view };
}
