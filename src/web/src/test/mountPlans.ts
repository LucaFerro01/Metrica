import { screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { vi } from 'vitest';
import { renderApp } from './renderApp';
import { stubTrainingPlanApi, type StubOptions } from './fakeTrainingPlanApi';

/** «Adesso» dei test dei piani: mercoledì 16 dicembre 2026, 10:00 UTC (il lunedì successivo è il 21 dicembre). */
export const PLANS_NOW = '2026-12-16T10:00:00Z';

interface MountOptions {
  /** Trattiene l'elenco dei piani finché la promessa non si risolve (per provare lo stato di caricamento). */
  holdPlans?: Promise<void>;
}

/**
 * Monta la pagina Piani (italiano) con l'API di `training-plan` simulata. Dell'orologio si finge solo `Date` (i timer restano veri):
 * chi chiama deve ripristinarlo con `vi.useRealTimers()` a fine test. Attende il titolo della pagina.
 */
export async function mountPlans(options: StubOptions = {}, { holdPlans }: MountOptions = {}) {
  vi.useFakeTimers({ toFake: ['Date'], now: new Date(PLANS_NOW) });
  const api = stubTrainingPlanApi(options);
  if (holdPlans) {
    const inner = globalThis.fetch;
    vi.stubGlobal('fetch', async (request: Request) => {
      if (new URL(request.url).pathname.endsWith('/plans')) await holdPlans;
      return inner(request);
    });
  }
  const view = await renderApp('/piani');
  await screen.findByRole('heading', { level: 1, name: 'Piani di allenamento' });
  return { api, ...view, user: userEvent.setup() };
}

/** Apre un piano dall'elenco e attende il titolo dell'editor. */
export async function openPlan(user: ReturnType<typeof userEvent.setup>, name: string) {
  await user.click(await screen.findByRole('button', { name: `Apri il piano: ${name}` }));
  return screen.findByRole('heading', { level: 2, name: 'Modifica il piano' });
}
