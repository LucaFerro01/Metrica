import { act, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { i18n } from '@/shared/i18n';
import { formatDateTime } from '@/shared/lib/format';
import { account, json, noContent, problem, SERVER_DETAIL, SERVER_TITLE, stubIdentityApi, type Account, type Call } from '@/test/fakeIdentityApi';
import { installFakeMatchMedia } from '@/test/matchMedia';
import { renderApp } from '@/test/renderApp';
import { resetPersistedPreferences } from '@/test/resetPreferences';
import { POLL_PAUSED_MS, POLL_RUNNING_MS } from './useStravaSync';

// Profilo → Strava: stato della sincronizzazione e «Sincronizza ora» (T16; REQ-013, REQ-014, REQ-023; AC-013).
// Il server vero è sostituito da `fetch` finto: `GET`/`POST /api/ingestion/strava/sync` e `GET /api/identity/account/me`.

const SYNC_PATH = '/api/ingestion/strava/sync';
const LAST = '2026-12-04T10:15:00+00:00';

/** Corpo di `StravaSyncResponse` (camelCase, come l'API); gli override sono per stato. */
function body(overrides: Record<string, unknown> = {}) {
  return {
    status: 'not_started',
    foundCount: 0,
    importedCount: 0,
    failedCount: 0,
    errorCode: null,
    lastSyncedAt: null,
    pausedUntil: null,
    ...overrides,
  };
}

interface Handlers {
  me?: (call: Call) => Response;
  get?: (call: Call) => Response | Promise<Response>;
  post?: (call: Call) => Response | Promise<Response>;
  unlink?: (call: Call) => Response;
}

let disposeTheme: (() => void) | undefined;

function api(initial: Account, handlers: Handlers = {}) {
  return stubIdentityApi((call) => {
    switch (`${call.method} ${call.path}`) {
      case 'GET /api/identity/account/me':
        return (handlers.me ?? (() => json(initial)))(call);
      case 'GET /api/identity/external/providers':
        return json({ strava: true });
      case 'DELETE /api/identity/external/strava':
        return (handlers.unlink ?? noContent)(call);
      case `GET ${SYNC_PATH}`:
        return (handlers.get ?? (() => json(body())))(call);
      case `POST ${SYNC_PATH}`:
        return (handlers.post ?? (() => json(body({ status: 'running' }), 202)))(call);
      default:
        return new Response(null, { status: 404 });
    }
  });
}

const linked = () => account({ stravaLinked: true, stravaStatus: 'active' });

async function mount() {
  const result = await renderApp('/profilo');
  disposeTheme = result.disposeTheme;
  await screen.findByRole('heading', { level: 1, name: 'Profilo' });
  await screen.findByLabelText('Nome visualizzato');
  return result;
}

/** Il blocco di sincronizzazione, dopo che `ready` (un testo del suo stato definitivo) è comparso. */
const syncBlock = async (ready: string | RegExp) => {
  await screen.findByText(ready);
  return within(screen.getByTestId('strava-sync'));
};
const syncNow = () => screen.getByRole('button', { name: 'Sincronizza ora' });

beforeEach(() => {
  resetPersistedPreferences();
  document.documentElement.classList.remove('dark');
  installFakeMatchMedia(false);
});

afterEach(async () => {
  vi.useRealTimers();
  disposeTheme?.();
  disposeTheme = undefined;
  await i18n.changeLanguage('it');
});

describe('stato non avviata, collegamento assente o da rifare', () => {
  it('non collegato: nessuna sezione di sincronizzazione e nessuna chiamata a ingestion', async () => {
    const fake = api(account({ stravaLinked: false }));
    await mount();
    await screen.findByText('Strava non è collegato.');
    expect(screen.queryByTestId('strava-sync')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Sincronizza ora' })).not.toBeInTheDocument();
    expect(fake.calls.filter((call) => call.path === SYNC_PATH)).toHaveLength(0);
  });

  it('non avviata: lo dice e «Sincronizza ora» è attivo, con il perimetro dei 12 mesi', async () => {
    api(linked(), { get: () => json(body({ status: 'not_started' })) });
    await mount();
    const block = await syncBlock('La sincronizzazione non è ancora iniziata.');
    expect(syncNow()).toBeEnabled();
    expect(block.getByText(/ultimi 12 mesi.*non vengono duplicate/)).toBeInTheDocument();
    expect(block.getByRole('heading', { level: 3, name: 'Sincronizzazione delle attività' })).toBeInTheDocument();
  });

  it('mentre legge lo stato mostra un messaggio di caricamento', async () => {
    let release!: () => void;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    api(linked(), {
      get: async () => {
        await gate;
        return json(body());
      },
    });
    await mount();
    expect(await screen.findByRole('status')).toHaveTextContent('Controllo dello stato della sincronizzazione…');
    expect(screen.queryByRole('button', { name: 'Sincronizza ora' })).not.toBeInTheDocument();
    release();
    expect(await screen.findByText('La sincronizzazione non è ancora iniziata.')).toBeInTheDocument();
  });

  it('stravaStatus reauth_required (identity): «Ricollega Strava», nessuna chiamata a ingestion né «Sincronizza ora»', async () => {
    const fake = api(account({ stravaLinked: true, stravaStatus: 'reauth_required' }));
    await mount();
    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('Strava non accetta più il collegamento');
    const link = screen.getByRole('link', { name: 'Ricollega Strava' });
    expect(link).toHaveAttribute('href', '/api/identity/external/strava/link?returnUrl=%2Fprofilo');
    expect(screen.queryByRole('button', { name: 'Sincronizza ora' })).not.toBeInTheDocument();
    // Si può comunque scollegare.
    expect(screen.getByRole('button', { name: 'Scollega Strava' })).toBeInTheDocument();
    expect(fake.calls.filter((call) => call.path === SYNC_PATH)).toHaveLength(0);
  });

  it.each([
    ['revoked', body({ status: 'revoked' })],
    ['error con reauth-required', body({ status: 'error', errorCode: 'reauth-required' })],
  ])('stato di sincronizzazione %s: «Ricollega Strava» al posto di «Sincronizza ora»', async (_name, state) => {
    api(linked(), { get: () => json(state) });
    await mount();
    expect(await screen.findByRole('link', { name: 'Ricollega Strava' })).toBeInTheDocument();
    expect(screen.getByRole('alert')).toHaveTextContent('Ricollegalo per riprendere la sincronizzazione.');
    expect(screen.queryByRole('button', { name: 'Sincronizza ora' })).not.toBeInTheDocument();
  });
});

describe('in corso, in pausa, completata', () => {
  it('in corso: avanzamento senza promettere found == imported, pulsante disabilitato', async () => {
    api(linked(), { get: () => json(body({ status: 'running', foundCount: 12, importedCount: 5 })) });
    await mount();
    const block = await syncBlock('Sincronizzazione in corso…');
    expect(block.getByText('Attività trovate: 12. Importate o aggiornate: 5.')).toBeInTheDocument();
    expect(block.getByText(/già presenti e invariate non sono contate tra quelle importate/)).toBeInTheDocument();
    expect(syncNow()).toBeDisabled();
    expect(screen.queryByText(/in pausa/i)).not.toBeInTheDocument();
  });

  it('in pausa per i limiti: mostra la data di ripresa', async () => {
    const until = '2026-12-05T16:30:00+00:00';
    api(linked(), { get: () => json(body({ status: 'running', foundCount: 3, importedCount: 1, pausedUntil: until })) });
    await mount();
    const expected = formatDateTime(until, 'it') ?? 'x';
    expect(
      await screen.findByText(`In pausa per i limiti di richieste di Strava. Riprende intorno a ${expected}.`),
    ).toBeInTheDocument();
    expect(syncNow()).toBeDisabled();
  });

  it('completata: data dell\'ultimo completamento e numero di errori, pulsante attivo', async () => {
    api(linked(), {
      get: () => json(body({ status: 'completed', foundCount: 40, importedCount: 31, failedCount: 2, lastSyncedAt: LAST })),
    });
    await mount();
    const date = formatDateTime(LAST, 'it') ?? 'x';
    expect(await screen.findByText(`Sincronizzazione completata il ${date}.`)).toBeInTheDocument();
    expect(screen.getByText('Attività non importate a causa di errori: 2.')).toBeInTheDocument();
    expect(screen.getByText('Attività trovate: 40. Importate o aggiornate: 31.')).toBeInTheDocument();
    expect(syncNow()).toBeEnabled();
  });

  it('completata senza errori: nessuna riga sugli errori', async () => {
    api(linked(), { get: () => json(body({ status: 'completed', lastSyncedAt: LAST })) });
    await mount();
    await screen.findByText(/Sincronizzazione completata il/);
    expect(screen.queryByText(/non importate a causa di errori/)).not.toBeInTheDocument();
  });

  it('completata senza data (risposta incompleta): testo senza data, mai «Invalid Date»', async () => {
    api(linked(), { get: () => json(body({ status: 'completed', lastSyncedAt: 'non-una-data' })) });
    await mount();
    expect(await screen.findByText('Sincronizzazione completata.')).toBeInTheDocument();
    expect(document.body).not.toHaveTextContent(/Invalid|NaN/);
  });
});

describe('errori della sincronizzazione', () => {
  it('missing-scope: istruzioni per ricollegare con il permesso, e si può ancora scollegare', async () => {
    api(linked(), { get: () => json(body({ status: 'error', errorCode: 'missing-scope' })) });
    await mount();
    const text = await screen.findByText(/Manca il permesso di leggere tutte le attività \(activity:read_all\)/);
    expect(text).toHaveTextContent('Scollega Strava, poi ricollegalo');
    expect(screen.getByRole('button', { name: 'Scollega Strava' })).toBeEnabled();
  });

  it('backfill-failed: dice di riprovare e il pulsante è attivo', async () => {
    api(linked(), { get: () => json(body({ status: 'error', errorCode: 'backfill-failed', lastSyncedAt: LAST })) });
    await mount();
    expect(
      await screen.findByText('Non è stato possibile scaricare le attività da Strava. Riprova con «Sincronizza ora».'),
    ).toBeInTheDocument();
    expect(screen.getByText(`Ultima sincronizzazione completata il ${formatDateTime(LAST, 'it') ?? 'x'}.`)).toBeInTheDocument();
    expect(syncNow()).toBeEnabled();
  });

  it('un codice di errore nuovo del server dà il testo generico, mai il codice', async () => {
    api(linked(), { get: () => json(body({ status: 'error', errorCode: 'qualcosa-di-nuovo' })) });
    await mount();
    expect(await screen.findByText(/La sincronizzazione si è interrotta per un errore/)).toBeInTheDocument();
    expect(document.body).not.toHaveTextContent('qualcosa-di-nuovo');
  });

  it('una risposta con stato sconosciuto o forma inattesa non si interpreta: errore di lettura con «Riprova»', async () => {
    let ok = false;
    api(linked(), { get: () => (ok ? json(body()) : json(body({ status: 'sconosciuto' }))) });
    await mount();
    expect(await screen.findByText('Non è stato possibile leggere lo stato della sincronizzazione.')).toBeInTheDocument();
    ok = true;
    await userEvent.setup().click(screen.getByRole('button', { name: 'Riprova' }));
    expect(await screen.findByText('La sincronizzazione non è ancora iniziata.')).toBeInTheDocument();
  });

  it.each([
    ['500 con testo del server', () => problem('boom', 500)],
    ['rete', () => Promise.reject(new TypeError('Failed to fetch')) as unknown as Response],
    ['404', () => new Response(null, { status: 404 })],
  ])('lettura dello stato: %s → messaggio tradotto, nessun testo del server', async (_name, respond) => {
    api(linked(), { get: respond });
    await mount();
    const block = await syncBlock('Non è stato possibile leggere lo stato della sincronizzazione.');
    expect(block.getByRole('alert')).toHaveTextContent('Non è stato possibile leggere lo stato della sincronizzazione.');
    expect(document.body).not.toHaveTextContent(SERVER_TITLE);
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
    // Il resto del Profilo resta usabile.
    expect(screen.getByRole('button', { name: 'Scollega Strava' })).toBeInTheDocument();
  });
});

describe('«Sincronizza ora»', () => {
  it('POST con intestazione anti-CSRF e senza corpo; a 202 mostra «in corso» e disabilita il pulsante', async () => {
    const fake = api(linked(), { post: () => json(body({ status: 'running', foundCount: 0 }), 202) });
    await mount();
    await screen.findByText('La sincronizzazione non è ancora iniziata.');
    await userEvent.setup().click(syncNow());
    expect(await screen.findByText('Sincronizzazione in corso…')).toBeInTheDocument();
    expect(syncNow()).toBeDisabled();
    const posts = fake.to('POST', SYNC_PATH);
    expect(posts).toHaveLength(1);
    expect(posts[0]?.csrf).toBe('1');
    expect(posts[0]?.body).toBeUndefined();
  });

  it('un doppio clic veloce invia una sola richiesta', async () => {
    let release!: () => void;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    const fake = api(linked(), {
      post: async () => {
        await gate;
        return json(body({ status: 'running' }), 202);
      },
    });
    await mount();
    await screen.findByText('La sincronizzazione non è ancora iniziata.');
    const user = userEvent.setup();
    await user.click(syncNow());
    expect(await screen.findByRole('button', { name: 'Avvio…' })).toBeDisabled();
    await user.click(screen.getByRole('button', { name: 'Avvio…' }));
    release();
    await screen.findByText('Sincronizzazione in corso…');
    expect(fake.to('POST', SYNC_PATH)).toHaveLength(1);
  });

  it('409 sync-in-progress: avvisa che è già in corso e rilegge lo stato (che diventa «in corso»)', async () => {
    let running = false;
    const fake = api(linked(), {
      get: () => json(running ? body({ status: 'running', foundCount: 4, importedCount: 1 }) : body({ status: 'completed', lastSyncedAt: LAST })),
      post: () => {
        running = true;
        return problem('sync-in-progress', 409);
      },
    });
    await mount();
    await screen.findByText(/Sincronizzazione completata il/);
    await userEvent.setup().click(syncNow());
    expect(await screen.findByText('Una sincronizzazione è già in corso.')).toBeInTheDocument();
    expect(await screen.findByText('Sincronizzazione in corso…')).toBeInTheDocument();
    expect(syncNow()).toBeDisabled();
    expect(fake.to('GET', SYNC_PATH).length).toBeGreaterThanOrEqual(2);
    expect(document.body).not.toHaveTextContent(SERVER_TITLE);
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
  });

  it('404 not-linked: avvisa e rilegge il profilo, che può dire che non è più collegato', async () => {
    let meCalls = 0;
    api(linked(), {
      me: () => json(++meCalls === 1 ? linked() : account({ stravaLinked: false })),
      post: () => problem('not-linked', 404),
    });
    await mount();
    await screen.findByText('La sincronizzazione non è ancora iniziata.');
    await userEvent.setup().click(syncNow());
    await waitFor(() => expect(screen.getByText('Strava non è collegato.')).toBeInTheDocument());
    expect(screen.queryByRole('button', { name: 'Sincronizza ora' })).not.toBeInTheDocument();
    expect(meCalls).toBeGreaterThanOrEqual(2);
  });

  it('404 not-linked mentre il profilo dice ancora collegato: messaggio e pulsante di nuovo attivo', async () => {
    api(linked(), { post: () => problem('not-linked', 404) });
    await mount();
    await screen.findByText('La sincronizzazione non è ancora iniziata.');
    await userEvent.setup().click(syncNow());
    expect(await screen.findByText('Strava non risulta collegato. Collegalo di nuovo dal Profilo.')).toBeInTheDocument();
    expect(syncNow()).toBeEnabled();
  });

  it.each([
    ['503', () => problem('service-unavailable', 503), 'Il collegamento con Strava non è verificabile al momento. Riprova più tardi.'],
    ['500', () => new Response(null, { status: 500 }), 'Non è stato possibile avviare la sincronizzazione. Riprova.'],
    ['rete', () => Promise.reject(new TypeError('Failed to fetch')) as unknown as Response, 'Non è stato possibile avviare la sincronizzazione. Riprova.'],
  ])('%s: messaggio tradotto, pulsante di nuovo attivo e nessun testo del server', async (_name, respond, message) => {
    api(linked(), { post: respond });
    await mount();
    await screen.findByText('La sincronizzazione non è ancora iniziata.');
    await userEvent.setup().click(syncNow());
    expect(await screen.findByRole('alert')).toHaveTextContent(message);
    expect(syncNow()).toBeEnabled();
    expect(document.body).not.toHaveTextContent(SERVER_TITLE);
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
  });
});

describe('polling', () => {
  async function mountWithFakeTimers(initial: Account, handlers: Handlers) {
    // Il tempo scorre anche da solo (`shouldAdvanceTime`), così le attese di Testing Library funzionano.
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const fake = api(initial, handlers);
    const result = await mount();
    return { fake, ...result };
  }

  it('mentre è in corso rilegge lo stato ogni 5 s; a «completata» si ferma', async () => {
    let reads = 0;
    const { fake } = await mountWithFakeTimers(linked(), {
      get: () => {
        reads += 1;
        return json(
          reads < 3
            ? body({ status: 'running', foundCount: reads * 10, importedCount: reads })
            : body({ status: 'completed', foundCount: 30, importedCount: 25, lastSyncedAt: LAST }),
        );
      },
    });
    expect(await screen.findByText('Attività trovate: 10. Importate o aggiornate: 1.')).toBeInTheDocument();
    expect(fake.to('GET', SYNC_PATH)).toHaveLength(1);

    await act(() => vi.advanceTimersByTimeAsync(POLL_RUNNING_MS));
    expect(await screen.findByText('Attività trovate: 20. Importate o aggiornate: 2.')).toBeInTheDocument();
    await act(() => vi.advanceTimersByTimeAsync(POLL_RUNNING_MS));
    expect(await screen.findByText(/Sincronizzazione completata il/)).toBeInTheDocument();
    expect(syncNow()).toBeEnabled();
    const settled = fake.to('GET', SYNC_PATH).length;
    expect(settled).toBe(3);

    // Concluso: nessun'altra richiesta, per quanto si aspetti.
    await act(() => vi.advanceTimersByTimeAsync(10 * 60_000));
    expect(fake.to('GET', SYNC_PATH)).toHaveLength(settled);
  });

  it('in pausa per i limiti rilegge più di rado (30 s)', async () => {
    const { fake } = await mountWithFakeTimers(linked(), {
      get: () => json(body({ status: 'running', pausedUntil: '2026-12-05T16:30:00+00:00' })),
    });
    await screen.findByText(/In pausa per i limiti di richieste di Strava/);
    expect(POLL_PAUSED_MS).toBeGreaterThan(POLL_RUNNING_MS);
    await act(() => vi.advanceTimersByTimeAsync(POLL_RUNNING_MS * 2));
    expect(fake.to('GET', SYNC_PATH)).toHaveLength(1);
    await act(() => vi.advanceTimersByTimeAsync(POLL_PAUSED_MS));
    await waitFor(() => expect(fake.to('GET', SYNC_PATH)).toHaveLength(2));
  });

  it('non fa polling se la sincronizzazione non è in corso', async () => {
    const { fake } = await mountWithFakeTimers(linked(), { get: () => json(body({ status: 'error', errorCode: 'backfill-failed' })) });
    await screen.findByText(/Non è stato possibile scaricare le attività/);
    await act(() => vi.advanceTimersByTimeAsync(5 * 60_000));
    expect(fake.to('GET', SYNC_PATH)).toHaveLength(1);
  });

  it('dopo «Sincronizza ora» parte il polling sullo stato in corso', async () => {
    let reads = 0;
    const { fake } = await mountWithFakeTimers(linked(), {
      get: () => {
        reads += 1;
        return json(reads === 1 ? body() : body({ status: 'completed', lastSyncedAt: LAST }));
      },
      post: () => json(body({ status: 'running' }), 202),
    });
    await screen.findByText('La sincronizzazione non è ancora iniziata.');
    await userEvent.setup({ advanceTimers: vi.advanceTimersByTime }).click(syncNow());
    await screen.findByText('Sincronizzazione in corso…');
    await act(() => vi.advanceTimersByTimeAsync(POLL_RUNNING_MS));
    expect(await screen.findByText(/Sincronizzazione completata il/)).toBeInTheDocument();
    expect(fake.to('GET', SYNC_PATH)).toHaveLength(2);
  });

  it('allo smontaggio il polling si ferma (nessuna richiesta dopo la chiusura della pagina)', async () => {
    const { fake, unmount } = await mountWithFakeTimers(linked(), {
      get: () => json(body({ status: 'running', foundCount: 1 })),
    });
    await screen.findByText('Sincronizzazione in corso…');
    await act(() => vi.advanceTimersByTimeAsync(POLL_RUNNING_MS));
    await waitFor(() => expect(fake.to('GET', SYNC_PATH)).toHaveLength(2));
    unmount();
    const before = fake.to('GET', SYNC_PATH).length;
    await act(() => vi.advanceTimersByTimeAsync(5 * 60_000));
    expect(fake.to('GET', SYNC_PATH)).toHaveLength(before);
  });

  it('se una rilettura fallisce l\'ultimo stato resta visibile con un avviso, e il polling continua', async () => {
    let reads = 0;
    await mountWithFakeTimers(linked(), {
      get: () => {
        reads += 1;
        if (reads === 2) return new Response(null, { status: 502 });
        return json(reads === 1 ? body({ status: 'running', foundCount: 7 }) : body({ status: 'completed', lastSyncedAt: LAST }));
      },
    });
    await screen.findByText('Attività trovate: 7. Importate o aggiornate: 0.');
    await act(() => vi.advanceTimersByTimeAsync(POLL_RUNNING_MS));
    expect(await screen.findByRole('alert')).toHaveTextContent('Non è stato possibile leggere lo stato della sincronizzazione.');
    expect(screen.getByText('Attività trovate: 7. Importate o aggiornate: 0.')).toBeInTheDocument();
    await act(() => vi.advanceTimersByTimeAsync(POLL_RUNNING_MS));
    expect(await screen.findByText(/Sincronizzazione completata il/)).toBeInTheDocument();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });
});

describe('scollegamento, lingua, accessibilità e riservatezza', () => {
  it('dopo «Scollega Strava» la sezione di sincronizzazione sparisce', async () => {
    api(linked(), { get: () => json(body({ status: 'completed', lastSyncedAt: LAST })) });
    await mount();
    await screen.findByText(/Sincronizzazione completata il/);
    await userEvent.setup().click(screen.getByRole('button', { name: 'Scollega Strava' }));
    expect(await screen.findByText('Strava non è collegato.')).toBeInTheDocument();
    expect(screen.queryByTestId('strava-sync')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Sincronizza ora' })).not.toBeInTheDocument();
  });

  it('in inglese tutti i testi dello stato e degli errori seguono la lingua', async () => {
    api(linked(), { get: () => json(body({ status: 'running', foundCount: 2, importedCount: 1, pausedUntil: LAST })) });
    await mount();
    await screen.findByText('Sincronizzazione in corso…');
    await i18n.changeLanguage('en');
    expect(await screen.findByText('Sync in progress…')).toBeInTheDocument();
    expect(screen.getByText('Activities found: 2. Imported or updated: 1.')).toBeInTheDocument();
    expect(screen.getByText(/Paused because of Strava request limits\. Resumes around/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Sync now' })).toBeDisabled();
    expect(screen.getByRole('heading', { level: 3, name: 'Activity sync' })).toBeInTheDocument();
  });

  it('in inglese «Relink Strava» per il collegamento da rifare', async () => {
    api(account({ stravaLinked: true, stravaStatus: 'reauth_required' }));
    await mount();
    await screen.findByRole('link', { name: 'Ricollega Strava' });
    await i18n.changeLanguage('en');
    expect(await screen.findByRole('link', { name: 'Relink Strava' })).toBeInTheDocument();
  });

  it('accessibilità di base: lo stato è in una regione `status`, i controlli hanno un nome e bersagli da 44 px', async () => {
    api(linked(), { get: () => json(body({ status: 'completed', lastSyncedAt: LAST })) });
    await mount();
    const block = await syncBlock(/Sincronizzazione completata il/);
    const status = block.getByRole('status');
    expect(status).toHaveTextContent('Sincronizzazione completata');
    expect(block.getByRole('button', { name: 'Sincronizza ora' })).toHaveClass('min-h-11');
    // Il blocco sta nella sezione «Strava» del profilo, che ha un titolo come nome.
    const region = screen.getByRole('region', { name: 'Strava' });
    expect(region).toContainElement(screen.getByTestId('strava-sync'));
  });

  it('non mostra campi che il server non dichiara (token, scope, id) e nessun testo del server', async () => {
    api(linked(), {
      get: () =>
        json({
          ...body({ status: 'completed', lastSyncedAt: LAST }),
          accessToken: 'TOKEN-SEGRETO',
          scope: 'activity:read_all',
          athleteId: 987654321,
          title: SERVER_TITLE,
          detail: SERVER_DETAIL,
        }),
    });
    await mount();
    await screen.findByText(/Sincronizzazione completata il/);
    const text = document.body.textContent ?? '';
    for (const secret of ['TOKEN-SEGRETO', '987654321', SERVER_TITLE, SERVER_DETAIL]) expect(text).not.toContain(secret);
    expect(text).not.toContain('activity:read_all');
  });

  it('lo stato si legge solo da ingestion con GET senza parametri né intestazioni sensibili', async () => {
    const fake = api(linked());
    await mount();
    await screen.findByText('La sincronizzazione non è ancora iniziata.');
    const [get] = fake.to('GET', SYNC_PATH);
    expect(get?.search).toBe('');
    expect(get?.body).toBeUndefined();
  });
});
