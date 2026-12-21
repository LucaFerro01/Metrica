import { readdirSync, readFileSync, statSync } from 'node:fs';
import path from 'node:path';
import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { installFakeMatchMedia } from '@/test/matchMedia';
import { resetPersistedPreferences } from '@/test/resetPreferences';
import { stubTrainingPlanApi } from '@/test/fakeTrainingPlanApi';

// Fondamenta web di `training-plan` (T20; REQ-038, DEC-018): quattro voci di navigazione, quattro rotte caricate a richiesta (il codice
// della feature non entra nel chunk iniziale) con pagine segnaposto, testi in italiano e inglese. Il caricamento a richiesta si
// prova qui con un finto `trainingPlanLoader` (lento o rotto); che il chunk iniziale non contenga la feature lo prova la build.

const loader = vi.hoisted(() => ({ mode: 'real' as 'real' | 'fail' | 'hold', release: undefined as undefined | (() => void) }));

vi.mock('./trainingPlanLoader', async (importOriginal) => {
  const original = await importOriginal<typeof import('./trainingPlanLoader')>();
  return {
    ...original,
    loadTrainingPlan: () => {
      if (loader.mode === 'fail') return Promise.reject(new Error('chunk non caricato'));
      if (loader.mode === 'hold') {
        return new Promise<unknown>((resolve) => {
          loader.release = () => resolve(original.loadTrainingPlan());
        }) as ReturnType<typeof original.loadTrainingPlan>;
      }
      return original.loadTrainingPlan();
    },
  };
});

let disposeTheme: (() => void) | undefined;
let unmount: (() => void) | undefined;
let i18n: typeof import('@/shared/i18n').i18n | undefined;

/**
 * Il barrel della feature si carica a richiesta e `React.lazy` conserva l'esito: ogni test riparte da moduli nuovi (anche i18n e
 * Testing Library, che quindi si smontano e si riportano in italiano qui, non dal file di setup).
 */
async function mount(path: string) {
  vi.resetModules();
  ({ i18n } = await import('@/shared/i18n'));
  const { renderApp } = await import('@/test/renderApp');
  const view = await renderApp(path);
  disposeTheme = view.disposeTheme;
  unmount = view.unmount;
  return view;
}

/** Nella barra in basso «Dashboard» e «Calendario» hanno un'etichetta corta (a 375 px otto voci non lasciano spazio): il nome accessibile la contiene e aggiunge quello intero. */
const SHORT_NAMES: Record<string, string> = { Dashboard: 'Home, Dashboard', Calendario: 'Agenda, Calendario' };
const linkName = (nav: string, link: string) => (nav === 'Navigazione in basso' ? (SHORT_NAMES[link] ?? link) : link);

const PAGES = [
  { to: '/dashboard', link: 'Dashboard', heading: 'Dashboard' },
  { to: '/libreria', link: 'Libreria', heading: 'Libreria allenamenti' },
  { to: '/calendario', link: 'Calendario', heading: 'Calendario' },
  { to: '/piani', link: 'Piani', heading: 'Piani di allenamento' },
] as const;

beforeEach(() => {
  loader.mode = 'real';
  loader.release = undefined;
  resetPersistedPreferences();
  document.documentElement.classList.remove('dark');
  installFakeMatchMedia(false);
});

afterEach(async () => {
  unmount?.();
  unmount = undefined;
  disposeTheme?.();
  disposeTheme = undefined;
  await i18n?.changeLanguage('it');
});

describe('navigazione', () => {
  it.each(['Navigazione in basso', 'Barra laterale'])('"%s" ha le voci Dashboard, Libreria, Calendario e Piani con i percorsi giusti', async (name) => {
    stubTrainingPlanApi();
    await mount('/activities');
    const nav = await screen.findByRole('navigation', { name });
    for (const { to, link } of PAGES) {
      expect(within(nav).getByRole('link', { name: linkName(name, link) })).toHaveAttribute('href', to);
    }
    // Le voci esistenti restano.
    expect(within(nav).getByRole('link', { name: 'Attività' })).toHaveAttribute('href', '/activities');
    expect(within(nav).getByRole('link', { name: 'Analisi' })).toHaveAttribute('href', '/analisi');
  });

  it('ogni voce raggiunge la sua pagina con un clic e si segna come corrente', async () => {
    stubTrainingPlanApi();
    const user = userEvent.setup();
    const { router } = await mount('/activities');
    for (const { to, link, heading } of PAGES) {
      const nav = await screen.findByRole('navigation', { name: 'Barra laterale' });
      await user.click(within(nav).getByRole('link', { name: link }));
      expect(await screen.findByRole('heading', { level: 1, name: heading })).toBeInTheDocument();
      expect(router.state.location.pathname).toBe(to);
      expect(within(screen.getByRole('navigation', { name: 'Barra laterale' })).getByRole('link', { name: link })).toHaveAttribute('aria-current', 'page');
    }
  });

  it('i bersagli di tocco restano di almeno 44 px (min-h-11) anche con più voci', async () => {
    stubTrainingPlanApi();
    await mount('/dashboard');
    const bottom = await screen.findByRole('navigation', { name: 'Navigazione in basso' });
    expect(within(bottom).getAllByRole('link')).toHaveLength(8);
    for (const link of within(bottom).getAllByRole('link')) expect(link).toHaveClass('min-h-11');
  });

  it('nella barra in basso le etichette lunghe sono corte per non essere troncate a 375 px; la barra laterale le tiene intere', async () => {
    stubTrainingPlanApi();
    await mount('/dashboard');
    const bottom = await screen.findByRole('navigation', { name: 'Navigazione in basso' });
    const side = screen.getByRole('navigation', { name: 'Barra laterale' });
    const dashboard = within(bottom).getByRole('link', { name: 'Home, Dashboard' });
    expect(dashboard).toHaveTextContent(/^Home$/);
    expect(dashboard).toHaveAttribute('title', 'Dashboard');
    expect(within(bottom).getByRole('link', { name: 'Agenda, Calendario' })).toHaveTextContent(/^Agenda$/);
    expect(within(side).getByRole('link', { name: 'Calendario' })).toHaveTextContent('Calendario');
    // Le altre voci non cambiano: nessun nome speciale.
    expect(within(bottom).getByRole('link', { name: 'Libreria' })).not.toHaveAttribute('title');
    // Nessuna etichetta della barra in basso supera i 8 caratteri (oltre, a 375 px, si tronca).
    for (const link of within(bottom).getAllByRole('link')) expect((link.textContent ?? '').length).toBeLessThanOrEqual(8);
  });

  it('in inglese le voci e i titoli cambiano lingua', async () => {
    stubTrainingPlanApi();
    await mount('/libreria');
    await i18n?.changeLanguage('en');
    const nav = await screen.findByRole('navigation', { name: 'Sidebar' });
    for (const label of ['Dashboard', 'Library', 'Calendar', 'Plans']) {
      expect(within(nav).getByRole('link', { name: label })).toBeInTheDocument();
    }
    expect(screen.getByRole('heading', { level: 1, name: 'Workout library' })).toBeInTheDocument();
  });
});

describe('rotte caricate a richiesta', () => {
  it('/dashboard è la Dashboard vera (T24): all\'apertura chiede solo GET /dashboard (la curva si legge da analytics, iniettata da `app`)', async () => {
    const api = stubTrainingPlanApi();
    await mount('/dashboard');
    expect(await screen.findByRole('heading', { level: 1, name: 'Dashboard' })).toBeInTheDocument();
    expect(await screen.findByRole('region', { name: 'Settimana corrente' })).toBeInTheDocument();
    expect(api.calls.filter((call) => !call.path.startsWith('/api/')).map((call) => `${call.method} ${call.path}`)).toEqual(['GET /dashboard']);
    // La curva è una sezione di `analytics`: la sua richiesta parte dal suo `fetch`, qui senza servizio (errore nella sola sezione).
    await waitFor(() => expect(api.calls.filter((call) => call.path.startsWith('/api/analytics/')).map((call) => call.path)).toEqual(['/api/analytics/load']));
  });

  it('/calendario è il Calendario vero (T22): all\'apertura legge solo le voci della settimana visibile', async () => {
    const api = stubTrainingPlanApi();
    await mount('/calendario');
    expect(await screen.findByRole('heading', { level: 1, name: 'Calendario' })).toBeInTheDocument();
    expect(await screen.findByText('Nessun allenamento pianificato in questo periodo.')).toBeInTheDocument();
    expect(api.calls.map((call) => `${call.method} ${call.path}`)).toEqual(['GET /calendar']);
  });

  it('/piani è la pagina Piani vera (T23): all\'apertura chiede solo l\'elenco dei piani', async () => {
    const api = stubTrainingPlanApi();
    await mount('/piani');
    expect(await screen.findByRole('heading', { level: 1, name: 'Piani di allenamento' })).toBeInTheDocument();
    expect(await screen.findByRole('button', { name: 'Nuovo piano' })).toBeInTheDocument();
    expect(api.calls.map((call) => `${call.method} ${call.path}`)).toEqual(['GET /plans']);
  });

  it('/libreria è la Libreria vera (T21): chiede solo l\'elenco dei template', async () => {
    const api = stubTrainingPlanApi();
    await mount('/libreria');
    expect(await screen.findByRole('heading', { level: 1, name: 'Libreria allenamenti' })).toBeInTheDocument();
    expect(await screen.findByRole('button', { name: 'Nuovo template' })).toBeInTheDocument();
    expect(api.calls.map((call) => `${call.method} ${call.path}`)).toEqual(['GET /templates']);
  });

  it('mentre il chunk si carica la pagina mostra uno stato accessibile dentro il guscio, con la navigazione', async () => {
    stubTrainingPlanApi();
    loader.mode = 'hold';
    const user = userEvent.setup();
    const { router } = await mount('/activities');
    await user.click(within(await screen.findByRole('navigation', { name: 'Barra laterale' })).getByRole('link', { name: 'Piani' }));
    // Il router mostra il segnaposto di attesa dopo una breve soglia (`pendingMs`).
    const status = await screen.findByText('Caricamento della pagina…', {}, { timeout: 4000 });
    expect(status.closest('[role="status"]')).toHaveAttribute('aria-live', 'polite');
    expect(within(screen.getByRole('navigation', { name: 'Barra laterale' })).getByRole('link', { name: 'Attività' })).toBeInTheDocument();
    loader.release?.();
    expect(await screen.findByRole('heading', { level: 1, name: 'Piani di allenamento' })).toBeInTheDocument();
    expect(router.state.location.pathname).toBe('/piani');
  });

  it('se il chunk non si carica mostra l\'errore di rotta con «Riprova», dentro il guscio', async () => {
    stubTrainingPlanApi();
    loader.mode = 'fail';
    await mount('/calendario');
    expect(await screen.findByRole('alert')).toHaveTextContent('Non è stato possibile completare l\'operazione');
    expect(screen.getByRole('heading', { level: 1, name: 'Qualcosa è andato storto' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Riprova' })).toBeInTheDocument();
    expect(within(screen.getByRole('navigation', { name: 'Barra laterale' })).getByRole('link', { name: 'Attività' })).toBeInTheDocument();
  });
});

describe('confini del chunk iniziale (DEC-018)', () => {
  function sources(dir: string): string[] {
    return readdirSync(dir).flatMap((name) => {
      const full = path.join(dir, name);
      if (statSync(full).isDirectory()) return sources(full);
      return /\.(ts|tsx)$/.test(name) && !/\.test\.tsx?$/.test(name) ? [full] : [];
    });
  }

  it('in `app` solo il loader importa (in modo dinamico) il barrel della feature: nessun import statico', () => {
    const appDir = path.resolve(import.meta.dirname);
    const offenders = sources(appDir).filter((file) => {
      const text = readFileSync(file, 'utf8');
      return /^\s*(import|export)\b[^;]*from\s+['"]@\/features\/training-plan['"]/m.test(text);
    });
    expect(offenders).toEqual([]);
    expect(readFileSync(path.join(appDir, 'trainingPlanLoader.ts'), 'utf8')).toMatch(/import\(\s*['"]@\/features\/training-plan['"]\s*\)/);
  });
});
