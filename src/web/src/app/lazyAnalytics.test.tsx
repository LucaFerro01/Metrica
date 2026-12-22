import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { activityId, jsonResponse, listBody, makeDetail, stubActivitiesApi } from '@/test/fakeActivitiesApi';
import { installFakeMatchMedia } from '@/test/matchMedia';
import { resetPersistedPreferences } from '@/test/resetPreferences';

// Il codice di `analytics` si carica a richiesta: qui si controlla il comportamento quando il chunk è lento o non arriva.
const loader = vi.hoisted(() => ({ mode: 'real' as 'real' | 'fail' | 'hold', release: undefined as undefined | (() => void) }));

vi.mock('./analyticsLoader', async (importOriginal) => {
  const original = await importOriginal<typeof import('./analyticsLoader')>();
  return {
    ...original,
    loadAnalytics: () => {
      if (loader.mode === 'fail') return Promise.reject(new Error('chunk non caricato'));
      if (loader.mode === 'hold') {
        return new Promise<unknown>((resolve) => {
          loader.release = () => resolve(original.loadAnalytics());
        }) as ReturnType<typeof original.loadAnalytics>;
      }
      return original.loadAnalytics();
    },
  };
});

// Il dettaglio compone anche «Allenamento abbinato» di `training-plan`: qui non interessa, e il suo chunk (pesante da trasformare ad ogni
// `vi.resetModules`) rallenterebbe questi test. Un finto loader lo rende vuoto.
vi.mock('./trainingPlanLoader', async (importOriginal) => {
  const original = await importOriginal<typeof import('./trainingPlanLoader')>();
  return { ...original, loadTrainingPlan: () => Promise.resolve({ ActivityMatchSection: () => null, DashboardPage: () => null }) };
});

import { SectionBoundary } from './lazyAnalytics';

const ID = activityId(7);
let disposeTheme: (() => void) | undefined;

/** `React.lazy` conserva l'esito del primo caricamento per tutta la vita del modulo: ogni test riparte da moduli nuovi. */
async function renderApp(path: string) {
  vi.resetModules();
  const { renderApp: render } = await import('@/test/renderApp');
  const view = await render(path);
  disposeTheme = view.disposeTheme;
  return view;
}

beforeEach(() => {
  loader.mode = 'real';
  loader.release = undefined;
  resetPersistedPreferences();
  document.documentElement.classList.remove('dark');
  installFakeMatchMedia(false);
  stubActivitiesApi((url) =>
    url.pathname === `/api/activities/${ID}` ? jsonResponse(makeDetail(7, { id: ID, sport: 'ride' })) : jsonResponse(listBody([])),
  );
});

afterEach(() => {
  disposeTheme?.();
  disposeTheme = undefined;
});

describe('caricamento a richiesta di analytics', () => {
  it('il dettaglio resta usabile mentre la sezione si carica, con un caricamento accessibile', async () => {
    loader.mode = 'hold';
    await renderApp(`/activities/${ID}`);
    expect(await screen.findByRole('heading', { level: 1, name: 'Bici' })).toBeInTheDocument();
    const status = await screen.findByText('Caricamento delle metriche…');
    expect(status.closest('[role="status"]')).toHaveAttribute('aria-live', 'polite');
    expect(screen.getByRole('link', { name: "Torna all'elenco" })).toBeInTheDocument();
    loader.release?.();
    expect(await screen.findByRole('region', { name: 'Zone e carico' })).toBeInTheDocument();
  });

  it('se il chunk non si carica, il dettaglio resta intero e la sezione mostra un avviso', async () => {
    loader.mode = 'fail';
    await renderApp(`/activities/${ID}`);
    expect(await screen.findByRole('heading', { level: 1, name: 'Bici' })).toBeInTheDocument();
    expect(await screen.findByRole('alert')).toHaveTextContent('Non è stato possibile completare l\'operazione');
    expect(screen.getByText('Distanza', { selector: 'dt' })).toBeInTheDocument();
    expect(screen.queryByRole('region', { name: 'Zone e carico' })).not.toBeInTheDocument();
    // React.lazy conserva il rifiuto: l'avviso offre di ricaricare la pagina.
    const reload = vi.fn();
    const original = window.location;
    Object.defineProperty(window, 'location', { configurable: true, value: { ...original, reload } });
    try {
      await userEvent.click(within(screen.getByRole('alert')).getByRole('button', { name: 'Ricarica la pagina' }));
      expect(reload).toHaveBeenCalledOnce();
    } finally {
      Object.defineProperty(window, 'location', { configurable: true, value: original });
    }
  });

  it('se il chunk della pagina Analisi non si carica, mostra l\'errore di rotta dentro il guscio, con la navigazione', async () => {
    loader.mode = 'fail';
    await renderApp('/analisi');
    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('Non è stato possibile completare l\'operazione');
    expect(screen.getByRole('heading', { level: 1, name: 'Qualcosa è andato storto' })).toBeInTheDocument();
    expect(within(screen.getByRole('navigation', { name: 'Barra laterale' })).getByRole('link', { name: 'Attività' })).toBeInTheDocument();
  });
});

describe('SectionBoundary', () => {
  function Boom(): never {
    throw new Error('rotto');
  }

  it('si azzera al cambio di attività: l\'errore di una non resta sulla successiva', () => {
    const quiet = vi.spyOn(console, 'error').mockImplementation(() => {});
    try {
      const { rerender } = render(
        <SectionBoundary resetKey="a" fallback={<p>avviso</p>}>
          <Boom />
        </SectionBoundary>,
      );
      expect(screen.getByText('avviso')).toBeInTheDocument();
      rerender(
        <SectionBoundary resetKey="a" fallback={<p>avviso</p>}>
          <p>sezione</p>
        </SectionBoundary>,
      );
      expect(screen.getByText('avviso')).toBeInTheDocument();
      rerender(
        <SectionBoundary resetKey="b" fallback={<p>avviso</p>}>
          <p>sezione</p>
        </SectionBoundary>,
      );
      expect(screen.getByText('sezione')).toBeInTheDocument();
    } finally {
      quiet.mockRestore();
    }
  });
});
