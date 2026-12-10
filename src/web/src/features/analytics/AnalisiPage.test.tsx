import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { i18n } from '@/shared/i18n';
import { json, noContent, problem, SERVER_DETAIL, SERVER_TITLE, stubAnalyticsApi } from '@/test/fakeAnalyticsApi';
import { mountAnalysis } from '@/test/mountAnalysis';
import { renderApp } from '@/test/renderApp';
import { resetPersistedPreferences } from '@/test/resetPreferences';

// Pagina Analisi (T17; REQ-027, REQ-029; AC-023, AC-025): voce di navigazione, layout, stati di caricamento, vuoto, errore e
// «dati in aggiornamento», in italiano e in inglese, con testi dai codici e mai dal server.

let disposeTheme: (() => void) | undefined;

afterEach(() => {
  disposeTheme?.();
  disposeTheme = undefined;
  resetPersistedPreferences();
});

beforeEach(() => {
  resetPersistedPreferences();
});

async function mount(...args: Parameters<typeof mountAnalysis>) {
  const result = await mountAnalysis(...args);
  disposeTheme = result.disposeTheme;
  return result;
}

describe('navigazione e layout', () => {
  it.each(['Navigazione in basso', 'Barra laterale'])('la voce Analisi è nella navigazione "%s" e porta a /analisi', async (name) => {
    await mount();
    const nav = screen.getByRole('navigation', { name });
    expect(within(nav).getByRole('link', { name: 'Analisi' })).toHaveAttribute('href', '/analisi');
  });

  it('la voce attiva ha aria-current', async () => {
    await mount();
    const nav = screen.getByRole('navigation', { name: 'Navigazione in basso' });
    expect(within(nav).getByRole('link', { name: 'Analisi' })).toHaveAttribute('aria-current', 'page');
  });

  it('ha un solo h1 e le sezioni con il loro h2 (punti di estensione per le sezioni successive)', async () => {
    await mount();
    expect(screen.getAllByRole('heading', { level: 1 })).toHaveLength(1);
    for (const name of ['Profilo fisiologico', 'Zone', 'Costanti di carico']) {
      const heading = screen.getByRole('heading', { level: 2, name });
      const region = screen.getByRole('region', { name });
      expect(region).toContainElement(heading);
    }
  });

  it('i bersagli di tocco dei pulsanti sono di almeno 44 px', async () => {
    await mount();
    for (const button of screen.getAllByRole('button')) {
      if (button.closest('[role="group"][aria-label]')) continue; // interruttori di tema e lingua del guscio
      expect(button.className, button.textContent ?? '').toContain('min-h-11');
    }
  });
});

describe('stati di caricamento, errore e vuoto', () => {
  it('mostra il caricamento di ogni sezione con role="status" finché i dati non arrivano', async () => {
    let release: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    const api = stubAnalyticsApi();
    const original = globalThis.fetch;
    vi.stubGlobal('fetch', async (request: Request) => {
      if (new URL(request.url).pathname.startsWith('/api/analytics/') && request.method === 'GET' && !request.url.endsWith('/status')) {
        await gate;
      }
      return original(request);
    });
    const view = await renderApp('/analisi');
    disposeTheme = view.disposeTheme;
    await screen.findByRole('heading', { level: 1, name: 'Analisi' });
    expect(await screen.findByText('Caricamento del profilo…')).toBeInTheDocument();
    expect(screen.getByText('Caricamento delle zone…')).toBeInTheDocument();
    expect(screen.getByText('Caricamento delle costanti…')).toBeInTheDocument();
    release();
    await screen.findByRole('article', { name: 'FTP (soglia di potenza)' });
    expect(screen.queryByText('Caricamento del profilo…')).not.toBeInTheDocument();
    expect(api.calls.length).toBeGreaterThan(0);
  });

  it('un errore del profilo si mostra nella sua sezione, con testo da codice e «Riprova»; le altre sezioni restano', async () => {
    const user = userEvent.setup();
    let fail = true;
    stubAnalyticsApi({
      handlers: {
        'GET /profile': () => {
          if (fail) return problem('internal-error', 500);
          return json({ asOf: '2026-12-10', kinds: [], pendingProposals: [] });
        },
      },
    });
    const view = await renderApp('/analisi');
    disposeTheme = view.disposeTheme;
    const profile = await screen.findByRole('region', { name: 'Profilo fisiologico' });
    expect(await within(profile).findByRole('alert')).toHaveTextContent('Il servizio non risponde in questo momento. Riprova tra poco.');
    expect(document.body).not.toHaveTextContent(SERVER_TITLE);
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
    // Le zone e le costanti funzionano comunque.
    expect(await screen.findByRole('article', { name: 'Frequenza cardiaca' })).toBeInTheDocument();
    expect(screen.getByLabelText('Costante CTL (giorni)')).toHaveValue('42');

    fail = false;
    await user.click(within(profile).getByRole('button', { name: 'Riprova' }));
    await waitFor(() => expect(within(profile).queryByRole('alert')).not.toBeInTheDocument());
  });

  it.each([
    ['rete assente', () => Promise.reject(new TypeError('Failed to fetch')), 'Impossibile raggiungere il server. Controlla la connessione e riprova.'],
    ['500', () => Promise.resolve(problem('internal-error', 500)), 'Il servizio non risponde in questo momento. Riprova tra poco.'],
    ['400', () => Promise.resolve(problem('invalid-query', 400)), 'La richiesta non è valida. Riprova.'],
    ['corpo inatteso', () => Promise.resolve(json({ qualcosa: 1 })), 'Risposta inattesa dal server. Riprova.'],
  ])('zone: %s → testo da codice', async (_name, respond, text) => {
    stubAnalyticsApi({ handlers: { 'GET /zones': () => respond() as Promise<Response> } });
    const view = await renderApp('/analisi');
    disposeTheme = view.disposeTheme;
    const zones = await screen.findByRole('region', { name: 'Zone' });
    expect(await within(zones).findByRole('alert')).toHaveTextContent(text);
  });

  it('profilo vuoto: spiega cosa fare e offre comunque di aggiungere i valori', async () => {
    stubAnalyticsApi({ values: [] });
    const mounted = await renderApp('/analisi');
    disposeTheme = mounted.disposeTheme;
    expect(await screen.findByText('Il profilo è vuoto: aggiungi almeno le soglie per ottenere zone, carico e stime.')).toBeInTheDocument();
    expect(screen.getAllByText('Non impostato')).toHaveLength(9);
    expect(screen.getByRole('button', { name: 'Aggiungi valore: FTP (soglia di potenza)' })).toBeInTheDocument();
  });
});

describe('dati in aggiornamento', () => {
  it('con lo stato recomputing di GET /status mostra l\'avviso in una regione live, uno solo', async () => {
    await mount({ recomputing: true });
    const notice = await screen.findByText('Dati in aggiornamento: i risultati si stanno ricalcolando e possono cambiare tra poco.');
    expect(notice.closest('[role="status"]')).not.toBeNull();
    expect(screen.getAllByText(/Dati in aggiornamento/)).toHaveLength(1);
  });

  it('con lo stato idle non c\'è nessun avviso, ma la regione live esiste già', async () => {
    await mount();
    expect(screen.queryByText(/Dati in aggiornamento/)).not.toBeInTheDocument();
    expect(document.querySelector('[role="status"][aria-live="polite"]')).not.toBeNull();
  });

  it('dopo una modifica che richiede il ricalcolo l\'avviso compare, poi sparisce e i dati si rileggono', async () => {
    const user = userEvent.setup();
    const { api } = await mount({
      handlers: {
        'PUT /profile/values': (call, state) => {
          const body = call.body as { kind: string; validFrom: string; value: number };
          state.status = { state: 'recomputing', openJobs: 1, algorithmVersion: 1 };
          return json({ id: '00000000-0000-4000-8000-000000000999', kind: body.kind, validFrom: body.validFrom, valueNumber: body.value, valueText: null }, 201);
        },
      },
    });
    await user.click(screen.getByRole('button', { name: 'Aggiungi valore: FTP (soglia di potenza)' }));
    await user.clear(screen.getByLabelText('Valore (W)'));
    await user.type(screen.getByLabelText('Valore (W)'), '255');
    await user.click(within(screen.getByRole('group', { name: /^Valore: / })).getByRole('button', { name: 'Salva' }));
    expect(await screen.findByText(/Dati in aggiornamento/)).toBeInTheDocument();

    const profileCalls = api.to('GET /profile').length;
    api.state.status = { state: 'idle', openJobs: 0, algorithmVersion: 1 };
    await waitFor(() => expect(screen.queryByText(/Dati in aggiornamento/)).not.toBeInTheDocument(), { timeout: 8000 });
    await waitFor(() => expect(api.to('GET /profile').length).toBeGreaterThan(profileCalls));
  }, 15_000);

  it('un errore di GET /status non è un errore della pagina: nessun avviso, nessun allarme', async () => {
    stubAnalyticsApi({ handlers: { 'GET /status': () => problem('internal-error', 500) } });
    const view = await renderApp('/analisi');
    disposeTheme = view.disposeTheme;
    await screen.findByRole('article', { name: 'FTP (soglia di potenza)' });
    expect(screen.queryByText(/Dati in aggiornamento/)).not.toBeInTheDocument();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });
});

describe('inglese e accessibilità di base', () => {
  it('in inglese tutti i testi vengono dalle traduzioni', async () => {
    stubAnalyticsApi({ recomputing: true });
    const view = await renderApp('/analisi');
    disposeTheme = view.disposeTheme;
    await screen.findByRole('article', { name: 'FTP (soglia di potenza)' });
    await i18n.changeLanguage('en');
    expect(await screen.findByRole('heading', { level: 1, name: 'Analysis' })).toBeInTheDocument();
    for (const name of ['Physiological profile', 'Zones', 'Load constants']) {
      expect(screen.getByRole('heading', { level: 2, name })).toBeInTheDocument();
    }
    expect(screen.getByText(/Data updating/)).toBeInTheDocument();
    expect(screen.getByRole('article', { name: 'FTP (power threshold)' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Add value: FTP (power threshold)' })).toBeInTheDocument();
    for (const link of screen.getAllByRole('link', { name: 'Analysis' })) expect(link).toHaveAttribute('href', '/analisi');
    expect(screen.getByLabelText('CTL constant (days)')).toBeInTheDocument();
  });

  it('ogni campo ha un nome accessibile e le descrizioni puntano a elementi esistenti', async () => {
    const user = userEvent.setup();
    await mount();
    await user.click(screen.getByRole('button', { name: 'Aggiungi valore: Peso' }));
    await user.click(screen.getByRole('button', { name: 'Modifica i limiti: Frequenza cardiaca' }));
    const fields = document.querySelectorAll('input, select');
    expect(fields.length).toBeGreaterThan(4);
    for (const field of fields) {
      const element = field as HTMLInputElement;
      expect(element.labels?.length, element.outerHTML).toBeGreaterThan(0);
      for (const id of (element.getAttribute('aria-describedby') ?? '').split(' ').filter(Boolean)) {
        expect(document.getElementById(id), `${element.outerHTML} → #${id}`).not.toBeNull();
      }
    }
  });

  it('i controlli si raggiungono da tastiera nell\'ordine del documento e si attivano con Invio', async () => {
    const user = userEvent.setup();
    await mount();
    const add = screen.getByRole('button', { name: 'Aggiungi valore: Peso' });
    add.focus();
    await user.keyboard('{Enter}');
    expect(screen.getByLabelText('Valore (kg)')).toHaveFocus();
  });

  it('un 204 senza corpo (cancellazione) non rompe la pagina', async () => {
    stubAnalyticsApi({ handlers: { 'DELETE /zones/{metric}': () => noContent() } });
    const view = await renderApp('/analisi');
    disposeTheme = view.disposeTheme;
    expect(await screen.findByRole('article', { name: 'Potenza' })).toBeInTheDocument();
  });
});
