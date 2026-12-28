import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRootRoute, createRoute, createRouter, RouterProvider } from '@tanstack/react-router';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { i18n, initI18n } from '@/shared/i18n';
import { formatDateTime } from '@/shared/lib/format';
import {
  activityId,
  deferred,
  jsonResponse,
  makeDetail,
  stubActivitiesApi,
  type Detail,
  type Segment,
} from '@/test/fakeActivitiesApi';
import { installFakeMatchMedia } from '@/test/matchMedia';
import { renderApp } from '@/test/renderApp';
import { resetPersistedPreferences } from '@/test/resetPreferences';
import { routeDetail } from '@/test/syntheticRoute';
import { ActivityDetailPage } from './ActivityDetailPage';

const NBSP = ' ';
const ID = activityId(7);
const START = '2026-11-19T07:30:00+00:00';

let disposeTheme: (() => void) | undefined;

async function mount(path = `/activities/${ID}`) {
  const result = await renderApp(path);
  disposeTheme = result.disposeTheme;
  return result;
}

beforeEach(() => {
  resetPersistedPreferences();
  document.documentElement.classList.remove('dark');
  installFakeMatchMedia(false);
});

afterEach(async () => {
  disposeTheme?.();
  disposeTheme = undefined;
  await i18n.changeLanguage('it');
});

/** Il valore mostrato sotto un'etichetta del riepilogo (`dt` → `dd` successivo). */
function stat(label: string): HTMLElement {
  const term = screen.getByText(label, { selector: 'dt' });
  const value = term.nextElementSibling;
  if (!(value instanceof HTMLElement)) throw new Error(`nessun valore per ${label}`);
  return value;
}

function fullDetail(overrides: Partial<Detail> = {}): Detail {
  return makeDetail(7, {
    id: ID,
    sport: 'ride',
    startTime: START,
    distanceMeters: 42195,
    elapsedSeconds: 7384,
    movingSeconds: 7001,
    elevationGainMeters: 456.4,
    ...overrides,
  });
}

describe('dettaglio: riepilogo', () => {
  it('mostra data e ora, sport, distanza, durata, durata in movimento, dislivello, FC, potenza e cadenza', async () => {
    stubActivitiesApi(() => jsonResponse(fullDetail()));
    await mount();
    expect(await screen.findByRole('heading', { level: 1, name: 'Bici' })).toBeInTheDocument();
    expect(screen.getByText(formatDateTime(START, 'it') ?? 'x')).toBeInTheDocument();

    expect(stat('Distanza')).toHaveTextContent(`42,20 km`);
    expect(stat('Durata')).toHaveTextContent('2:03:04');
    expect(stat('Durata in movimento')).toHaveTextContent('1:56:41');
    expect(stat('Dislivello')).toHaveTextContent(`456 m`);
    expect(stat('FC media')).toHaveTextContent(`151 bpm`);
    expect(stat('Potenza media')).toHaveTextContent(`213 W`);
    expect(stat('Cadenza media')).toHaveTextContent(`84 rpm`);
    expect(screen.queryByText('non disponibile')).not.toBeInTheDocument();
  });

  it('i numeri sono grandi e leggibili (classi di testo grandi) e il riepilogo ha un titolo per gli screen reader', async () => {
    stubActivitiesApi(() => jsonResponse(fullDetail()));
    await mount();
    await screen.findByRole('heading', { level: 1, name: 'Bici' });
    expect(stat('Distanza')).toHaveClass('text-2xl', 'font-semibold');
    expect(screen.getByRole('heading', { level: 2, name: 'Riepilogo' })).toBeInTheDocument();
  });

  it('i campi nulli mostrano «non disponibile» (mai 0 o vuoto)', async () => {
    stubActivitiesApi(() =>
      jsonResponse(
        fullDetail({
          elevationGainMeters: null,
          summary: { avgHeartRate: null, maxHeartRate: null, avgPowerWatts: null, avgCadence: null },
        }),
      ),
    );
    await mount();
    await screen.findByRole('heading', { level: 1, name: 'Bici' });
    for (const label of ['Dislivello', 'FC media', 'Potenza media', 'Cadenza media']) {
      expect(stat(label)).toHaveTextContent('non disponibile');
      expect(stat(label)).not.toHaveTextContent(/\d/);
    }
    // I campi presenti restano al loro posto.
    expect(stat('Distanza')).toHaveTextContent(`42,20 km`);
    expect(screen.getAllByText('non disponibile')).toHaveLength(4);
  });

  it('un riepilogo del tutto assente non provoca errori', async () => {
    stubActivitiesApi(() => jsonResponse({ ...fullDetail(), summary: undefined, laps: undefined }));
    await mount();
    await screen.findByRole('heading', { level: 1, name: 'Bici' });
    expect(screen.getAllByText('non disponibile')).toHaveLength(3);
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    expect(screen.queryByRole('heading', { name: 'Giri' })).not.toBeInTheDocument();
  });

  it('uno sport sconosciuto si mostra come «Altro»', async () => {
    stubActivitiesApi(() => jsonResponse({ ...fullDetail(), sport: 'kayak' }));
    await mount();
    expect(await screen.findByRole('heading', { level: 1, name: 'Altro' })).toBeInTheDocument();
  });

  it('chiede il dettaglio con maxPoints=5000 e nessun altro dato di `activities`', async () => {
    const api = stubActivitiesApi(() => jsonResponse(fullDetail()));
    await mount();
    await screen.findByRole('heading', { level: 1, name: 'Bici' });
    // Il dettaglio dell'app compone anche la sezione di `analytics`: qui contano solo le richieste di `activities`.
    const activityUrls = api.urls().filter((url) => url.pathname.startsWith('/api/activities'));
    expect(activityUrls).toHaveLength(1);
    const [url] = activityUrls;
    expect(url?.pathname).toBe(`/api/activities/${ID}`);
    expect(url?.searchParams.get('maxPoints')).toBe('5000');
  });
});

describe('dettaglio: percorso', () => {
  it('senza GPS mostra la riga e nessun grafico', async () => {
    stubActivitiesApi(() => jsonResponse(fullDetail()));
    const { container } = await mount();
    await screen.findByRole('heading', { level: 1, name: 'Bici' });
    expect(screen.getByText('Questa attività non ha un percorso GPS.')).toBeInTheDocument();
    expect(screen.queryByRole('slider')).not.toBeInTheDocument();
    expect(container.querySelector('canvas, [role="img"], img, iframe')).toBeNull();
  });

  it('con GPS e quota mostra cursore e profilo sotto il riepilogo, senza coordinate nel testo', async () => {
    stubActivitiesApi(() => jsonResponse(routeDetail(11, { startTime: START, laps: [{ startTime: START, elapsedSeconds: 300, distanceMeters: 1000 }] })));
    const { container } = await mount();
    expect(await screen.findByRole('img', { name: 'Profilo altimetrico' })).toBeInTheDocument();
    const route = screen.getByRole('heading', { level: 2, name: 'Percorso' });
    const after = (node: Element) => Boolean(route.compareDocumentPosition(node) & Node.DOCUMENT_POSITION_FOLLOWING);
    expect(after(screen.getByRole('heading', { level: 2, name: 'Riepilogo' }))).toBe(false);
    expect(after(screen.getByRole('heading', { level: 2, name: 'Giri' }))).toBe(true);
    expect(screen.getByRole('slider', { name: 'Punto del percorso' })).toBeInTheDocument();
    expect(container.innerHTML).not.toMatch(/10[.,]12|20[.,]65/);
  });
});

describe('dettaglio: giri', () => {
  const laps = [
    { startTime: START, elapsedSeconds: 600, distanceMeters: 2500 },
    { startTime: '2026-11-19T07:40:05+00:00', elapsedSeconds: 3725, distanceMeters: 850 },
  ];

  it('elenca i giri con inizio relativo, durata e distanza', async () => {
    stubActivitiesApi(() => jsonResponse(fullDetail({ laps })));
    await mount();
    expect(await screen.findByRole('heading', { level: 2, name: 'Giri' })).toBeInTheDocument();
    const table = screen.getByRole('table');
    expect(within(table).getAllByRole('columnheader').map((header) => header.textContent)).toEqual([
      'Giro',
      'Inizio',
      'Durata',
      'Distanza',
    ]);
    const rows = within(table).getAllByRole('row').slice(1);
    expect(rows).toHaveLength(2);
    expect(within(rows[0]!).getAllByRole('cell').map((cell) => cell.textContent)).toEqual([
      '0:00',
      '10:00',
      `2,50${NBSP}km`,
    ]);
    expect(within(rows[0]!).getByRole('rowheader')).toHaveTextContent('Giro 1');
    // Inizio relativo: 07:40:05 - 07:30:00 = 10:05.
    expect(within(rows[1]!).getAllByRole('cell').map((cell) => cell.textContent)).toEqual([
      '10:05',
      '1:02:05',
      `850${NBSP}m`,
    ]);
    expect(within(rows[1]!).getByRole('rowheader')).toHaveTextContent('Giro 2');
  });

  it('un giro con campi nulli o istanti non validi mostra «non disponibile» senza errori', async () => {
    stubActivitiesApi(() =>
      jsonResponse(
        fullDetail({
          laps: [
            { startTime: 'non-una-data', elapsedSeconds: null, distanceMeters: null } as unknown as Detail['laps'][number],
          ],
        }),
      ),
    );
    await mount();
    await screen.findByRole('heading', { level: 2, name: 'Giri' });
    const row = within(screen.getByRole('table')).getAllByRole('row')[1]!;
    expect(within(row).getAllByText('non disponibile')).toHaveLength(3);
  });

  it('senza giri non c\'è la sezione', async () => {
    stubActivitiesApi(() => jsonResponse(fullDetail({ laps: [] })));
    await mount();
    await screen.findByRole('heading', { level: 1, name: 'Bici' });
    expect(screen.queryByRole('heading', { name: 'Giri' })).not.toBeInTheDocument();
    expect(screen.queryByRole('table')).not.toBeInTheDocument();
  });
});

describe('dettaglio: assente, non valido, errori', () => {
  it('404: pagina «Attività non trovata» con il link all\'elenco', async () => {
    stubActivitiesApi(() => new Response(null, { status: 404 }));
    await mount();
    expect(await screen.findByRole('heading', { level: 1, name: 'Attività non trovata' })).toBeInTheDocument();
    expect(screen.getByRole('link', { name: "Torna all'elenco" })).toHaveAttribute('href', '/activities');
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Riprova' })).not.toBeInTheDocument();
  });

  it('404 con corpo ProblemDetails: stessa pagina, senza testo del server', async () => {
    stubActivitiesApi(() =>
      jsonResponse({ type: 'urn:metrica:problem:activity-not-found', detail: 'SEGRETO', status: 404 }, 404),
    );
    await mount();
    expect(await screen.findByRole('heading', { level: 1, name: 'Attività non trovata' })).toBeInTheDocument();
    expect(document.body).not.toHaveTextContent('SEGRETO');
  });

  it.each(['abc-123', '12345', 'f47ac10b58cc4372a5670e02b2c3d479', `${ID}x`])(
    'id non valido %j: stessa pagina «non trovata» e nessuna richiesta di rete',
    async (id) => {
      const api = stubActivitiesApi(() => jsonResponse(fullDetail()));
      await mount(`/activities/${id}`);
      expect(await screen.findByRole('heading', { level: 1, name: 'Attività non trovata' })).toBeInTheDocument();
      expect(screen.getByRole('link', { name: "Torna all'elenco" })).toBeInTheDocument();
      expect(api.fetch).not.toHaveBeenCalled();
    },
  );

  it('mostra lo stato di caricamento finché la risposta non arriva', async () => {
    const gate = deferred<Response>();
    stubActivitiesApi(() => gate.promise);
    await mount();
    expect(await screen.findByRole('status')).toHaveTextContent("Caricamento dell'attività…");
    gate.resolve(jsonResponse(fullDetail()));
    await screen.findByRole('heading', { level: 1, name: 'Bici' });
    expect(screen.queryByText("Caricamento dell'attività…")).not.toBeInTheDocument();
  });

  it.each([
    ['500', () => jsonResponse({ title: 'SEGRETO' }, 500), 'Il servizio non risponde in questo momento. Riprova tra poco.'],
    ['502 a corpo vuoto', () => new Response(null, { status: 502 }), 'Il servizio non risponde in questo momento. Riprova tra poco.'],
    ['400', () => new Response(null, { status: 400 }), 'La richiesta non è valida. Riprova.'],
    ['rete assente', () => Promise.reject(new TypeError('Failed to fetch')), 'Impossibile raggiungere il server. Controlla la connessione e riprova.'],
  ])('errore %s: messaggio tradotto con «Riprova» (non è «non trovata»)', async (_name, respond, message) => {
    stubActivitiesApi(respond);
    await mount();
    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent(message);
    expect(alert).not.toHaveTextContent('SEGRETO');
    expect(within(alert).getByRole('button', { name: 'Riprova' })).toBeInTheDocument();
    expect(screen.queryByText('Attività non trovata')).not.toBeInTheDocument();
    expect(screen.getByRole('link', { name: "Torna all'elenco" })).toBeInTheDocument();
  });

  it('«Riprova» ripete la richiesta e mostra il dettaglio', async () => {
    let healthy = false;
    // Le richieste di `analytics` (sezione composta dall'app) rispondono «non ancora disponibile»: qui conta solo `activities`.
    const api = stubActivitiesApi((url) =>
      url.pathname.startsWith('/api/analytics') ? new Response(null, { status: 404 }) : healthy ? jsonResponse(fullDetail()) : new Response(null, { status: 503 }),
    );
    await mount();
    const alert = await screen.findByRole('alert');
    healthy = true;
    await userEvent.setup().click(within(alert).getByRole('button', { name: 'Riprova' }));
    expect(await screen.findByRole('heading', { level: 1, name: 'Bici' })).toBeInTheDocument();
    expect(api.urls().filter((url) => url.pathname === `/api/activities/${ID}`)).toHaveLength(2);
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });
});

describe('dettaglio: «Torna all\'elenco»', () => {
  it('senza provenienza porta all\'elenco semplice', async () => {
    stubActivitiesApi(() => jsonResponse(fullDetail()));
    await mount();
    await screen.findByRole('heading', { level: 1, name: 'Bici' });
    expect(screen.getByRole('link', { name: "Torna all'elenco" })).toHaveAttribute('href', '/activities');
  });

  it('conserva il filtro e la pagina da cui si arriva', async () => {
    stubActivitiesApi(() => jsonResponse(fullDetail()));
    await mount(`/activities/${ID}?sport=ride&page=3`);
    await screen.findByRole('heading', { level: 1, name: 'Bici' });
    expect(screen.getByRole('link', { name: "Torna all'elenco" })).toHaveAttribute('href', '/activities?sport=ride&page=3');
  });

  it('ignora i parametri non validi', async () => {
    stubActivitiesApi(() => jsonResponse(fullDetail()));
    await mount(`/activities/${ID}?sport=bogus&page=-2`);
    await screen.findByRole('heading', { level: 1, name: 'Bici' });
    expect(screen.getByRole('link', { name: "Torna all'elenco" })).toHaveAttribute('href', '/activities');
  });

  it('dall\'elenco il link al dettaglio porta con sé filtro e pagina e il ritorno li ripristina', async () => {
    stubActivitiesApi((url) =>
      url.pathname === '/api/activities'
        ? jsonResponse({ items: [{ ...fullDetail(), stream: undefined }], page: 2, pageSize: 20, total: 45 })
        : jsonResponse(fullDetail()),
    );
    const { router } = await mount('/activities?sport=ride&page=2');
    const link = await within(await screen.findByRole('table', { name: 'Elenco delle attività' })).findByRole('link');
    expect(link).toHaveAttribute('href', `/activities/${ID}?sport=ride&page=2`);

    const user = userEvent.setup();
    await user.click(link);
    await screen.findByRole('heading', { level: 1, name: 'Bici' });
    await user.click(screen.getByRole('link', { name: "Torna all'elenco" }));
    await waitFor(() => expect(router.state.location.pathname).toBe('/activities'));
    expect(router.state.location.search).toEqual({ sport: 'ride', page: 2 });
  });
});

describe('dettaglio: lingua', () => {
  it('in inglese etichette, sport e numeri seguono la lingua', async () => {
    stubActivitiesApi(() => jsonResponse(fullDetail()));
    await mount();
    await screen.findByRole('heading', { level: 1, name: 'Bici' });
    await i18n.changeLanguage('en');
    expect(await screen.findByRole('heading', { level: 1, name: 'Ride' })).toBeInTheDocument();
    expect(stat('Distance')).toHaveTextContent(`42.20 km`);
    expect(stat('Avg heart rate')).toHaveTextContent(`151 bpm`);
    expect(screen.getByRole('link', { name: 'Back to the list' })).toBeInTheDocument();
  });
});

describe('dettaglio: fonte e segmenti (REQ-024, AC-012)', () => {
  const segment = (n: number, overrides: Partial<Segment> = {}): Segment => ({
    externalSegmentId: `seg-${n}`,
    name: `Salita ${n}`,
    distanceMeters: 1500 + n,
    elapsedSeconds: 305,
    startOffsetSeconds: 60 * n,
    endOffsetSeconds: 60 * n + 305,
    prRank: null,
    komRank: null,
    ...overrides,
  });

  it('mostra la fonte nel riepilogo (File e Strava)', async () => {
    stubActivitiesApi(() => jsonResponse(fullDetail({ source: 'strava' })));
    await mount();
    await screen.findByRole('heading', { level: 1, name: 'Bici' });
    expect(stat('Fonte')).toHaveTextContent('Strava');
  });

  it('una fonte sconosciuta si mostra come «Altra fonte»', async () => {
    stubActivitiesApi(() => jsonResponse(fullDetail({ source: 'garmin' })));
    await mount();
    await screen.findByRole('heading', { level: 1, name: 'Bici' });
    expect(stat('Fonte')).toHaveTextContent('Altra fonte');
    expect(document.body).not.toHaveTextContent('garmin');
  });

  it('elenca i segmenti con nome, distanza e tempo, in tabella con intestazioni e titolo', async () => {
    stubActivitiesApi(() =>
      jsonResponse(fullDetail({ source: 'strava', segments: [segment(1), segment(2, { elapsedSeconds: 3725 })] })),
    );
    await mount();
    expect(await screen.findByRole('heading', { level: 2, name: 'Segmenti' })).toBeInTheDocument();
    const table = screen.getByRole('table', { name: 'Segmenti' });
    expect(within(table).getAllByRole('columnheader').map((header) => header.textContent)).toEqual([
      'Segmento',
      'Distanza',
      'Tempo',
    ]);
    const rows = within(table).getAllByRole('row').slice(1);
    expect(rows).toHaveLength(2);
    expect(within(rows[0]!).getByRole('rowheader')).toHaveTextContent('Salita 1');
    expect(rows[0]).toHaveTextContent('1,50 km');
    expect(rows[0]).toHaveTextContent('5:05');
    expect(rows[1]).toHaveTextContent('Salita 2');
    expect(rows[1]).toHaveTextContent('1:02:05');
  });

  it('PR e KOM sono testo con una versione estesa per gli screen reader; senza piazzamenti nessuna etichetta', async () => {
    stubActivitiesApi(() =>
      jsonResponse(
        fullDetail({
          source: 'strava',
          segments: [
            segment(1, { prRank: 1, komRank: 1 }),
            segment(2, { prRank: 2, komRank: 3 }),
            segment(3),
            segment(4, { prRank: 0, komRank: null }),
          ],
        }),
      ),
    );
    await mount();
    await screen.findByRole('heading', { level: 2, name: 'Segmenti' });
    const rows = within(screen.getByRole('table', { name: 'Segmenti' })).getAllByRole('row').slice(1);

    expect(rows[0]).toHaveTextContent('PR');
    expect(rows[0]).toHaveTextContent('KOM');
    expect(within(rows[0]!).getByText('Record personale')).toHaveClass('sr-only');
    expect(within(rows[0]!).getByText('Miglior tempo (KOM)')).toHaveClass('sr-only');

    expect(rows[1]).toHaveTextContent('PR n. 2');
    expect(rows[1]).toHaveTextContent('KOM n. 3');
    expect(within(rows[1]!).getByText('Posizione 3 nella classifica KOM')).toHaveClass('sr-only');

    for (const index of [2, 3]) {
      expect(rows[index]).not.toHaveTextContent(/PR|KOM/);
      expect(within(rows[index]!).getByText('Nessun piazzamento')).toHaveClass('sr-only');
    }
  });

  it('il nome del segmento è testo: un nome con HTML non crea elementi', async () => {
    stubActivitiesApi(() =>
      jsonResponse(fullDetail({ source: 'strava', segments: [segment(1, { name: '<img src=x onerror=alert(1)>' })] })),
    );
    const { container } = await mount();
    expect(await screen.findByText('<img src=x onerror=alert(1)>')).toBeInTheDocument();
    expect(container.querySelector('img')).toBeNull();
  });

  it('un nome lunghissimo senza spazi può andare a capo (nessuno scorrimento orizzontale)', async () => {
    const name = 'S'.repeat(300);
    stubActivitiesApi(() => jsonResponse(fullDetail({ source: 'strava', segments: [segment(1, { name })] })));
    await mount();
    expect(await screen.findByText(name)).toHaveClass('break-words');
  });

  it('stato vuoto di un\'attività Strava: titolo, testo e nessuna tabella', async () => {
    stubActivitiesApi(() => jsonResponse(fullDetail({ source: 'strava', segments: [] })));
    await mount();
    const heading = await screen.findByRole('heading', { level: 2, name: 'Segmenti' });
    const region = screen.getByRole('region', { name: 'Segmenti' });
    expect(region).toContainElement(heading);
    expect(within(region).getByText('Nessun segmento in questa attività.')).toBeInTheDocument();
    expect(screen.queryByRole('table', { name: 'Segmenti' })).not.toBeInTheDocument();
  });

  it('stato vuoto di un\'attività da file: spiega che i segmenti vengono da Strava', async () => {
    stubActivitiesApi(() => jsonResponse(fullDetail({ source: 'file', segments: [] })));
    await mount();
    expect(
      await screen.findByText('I segmenti sono disponibili solo per le attività importate da Strava.'),
    ).toBeInTheDocument();
  });

  it('una risposta senza il campo segments non provoca errori e mostra lo stato vuoto', async () => {
    stubActivitiesApi(() => jsonResponse({ ...fullDetail({ source: 'strava' }), segments: undefined }));
    await mount();
    expect(await screen.findByText('Nessun segmento in questa attività.')).toBeInTheDocument();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });

  it('non mostra classifiche né dati di altri atleti: solo gli sforzi ricevuti', async () => {
    stubActivitiesApi(() =>
      jsonResponse(fullDetail({ source: 'strava', segments: [segment(1, { prRank: 1 })] })),
    );
    await mount();
    await screen.findByRole('heading', { level: 2, name: 'Segmenti' });
    expect(screen.queryByText(/classifica|leaderboard|atleti/i)).not.toBeInTheDocument();
    expect(screen.getAllByRole('row')).toHaveLength(2);
  });

  it('in inglese titolo, intestazioni, piazzamenti e stato vuoto seguono la lingua', async () => {
    stubActivitiesApi(() =>
      jsonResponse(fullDetail({ source: 'strava', segments: [segment(1, { prRank: 1, komRank: 2 })] })),
    );
    await mount();
    await screen.findByRole('heading', { level: 2, name: 'Segmenti' });
    await i18n.changeLanguage('en');
    const table = await screen.findByRole('table', { name: 'Segments' });
    expect(within(table).getAllByRole('columnheader').map((header) => header.textContent)).toEqual([
      'Segment',
      'Distance',
      'Time',
    ]);
    expect(table).toHaveTextContent('KOM #2');
    expect(within(table).getByText('Personal record')).toBeInTheDocument();
  });
});

describe('dettaglio: sezione opzionale (composizione)', () => {
  /** Il dettaglio da solo, senza la composizione dell'app: la sezione arriva (o no) dalla proprietà. */
  async function renderDetail(metricsSection?: (props: { activityId: string }) => React.ReactNode, matchSection?: (props: { activityId: string }) => React.ReactNode) {
    await initI18n();
    await i18n.changeLanguage('it');
    const root = createRootRoute();
    const list = createRoute({ getParentRoute: () => root, path: 'activities', component: () => null });
    const detail = createRoute({
      getParentRoute: () => root,
      path: 'activities/$activityId',
      component: () => <ActivityDetailPage activityId={ID} metricsSection={metricsSection} matchSection={matchSection} />,
    });
    const router = createRouter({ routeTree: root.addChildren([list, detail]), history: createMemoryHistory({ initialEntries: [`/activities/${ID}`] }) });
    await router.load();
    return render(
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <RouterProvider router={router} />
      </QueryClientProvider>,
    );
  }

  it('senza la sezione il dettaglio funziona come prima e non chiama altri servizi', async () => {
    const api = stubActivitiesApi(() => jsonResponse(fullDetail({ source: 'strava', segments: [] })));
    await renderDetail();
    expect(await screen.findByRole('heading', { level: 1, name: 'Bici' })).toBeInTheDocument();
    expect(stat('Distanza')).toHaveTextContent('42,20 km');
    expect(screen.getByRole('heading', { level: 2, name: 'Riepilogo' })).toBeInTheDocument();
    expect(screen.queryByRole('region', { name: 'Zone e carico' })).not.toBeInTheDocument();
    expect(api.urls().filter((url) => !url.pathname.startsWith('/api/activities'))).toHaveLength(0);
  });

  it('con la sezione la mostra dopo il riepilogo e le passa l\'id dell\'attività', async () => {
    stubActivitiesApi(() => jsonResponse(fullDetail({ source: 'strava', segments: [{ externalSegmentId: 'seg-1', name: 'Salita 1', distanceMeters: 1501, elapsedSeconds: 305, startOffsetSeconds: 60, endOffsetSeconds: 365, prRank: 1, komRank: null }] })));
    await renderDetail(({ activityId }) => <section aria-label="Sezione di prova">{`id=${activityId}`}</section>);
    const section = await screen.findByRole('region', { name: 'Sezione di prova' });
    expect(section).toHaveTextContent(`id=${ID}`);
    const headings = screen.getAllByRole('heading', { level: 2 }).map((heading) => heading.textContent);
    expect(headings[0]).toBe('Riepilogo');
    // La sezione sta tra il riepilogo e i segmenti.
    const summary = screen.getByRole('heading', { level: 2, name: 'Riepilogo' });
    const segments = screen.getByRole('heading', { level: 2, name: 'Segmenti' });
    expect(summary.compareDocumentPosition(section) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(section.compareDocumentPosition(segments) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });

  it('la sezione «Allenamento abbinato» (matchSection) sta dopo quella delle metriche e prima dei segmenti, con l\'id dell\'attività; da sola funziona lo stesso', async () => {
    stubActivitiesApi(() => jsonResponse(fullDetail({ source: 'strava', segments: [] })));
    await renderDetail(
      () => <section aria-label="Metriche di prova" />,
      ({ activityId }) => <section aria-label="Abbinamento di prova">{`abbinamento=${activityId}`}</section>,
    );
    const metrics = await screen.findByRole('region', { name: 'Metriche di prova' });
    const match = screen.getByRole('region', { name: 'Abbinamento di prova' });
    expect(match).toHaveTextContent(`abbinamento=${ID}`);
    expect(metrics.compareDocumentPosition(match) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(match.compareDocumentPosition(screen.getByRole('heading', { level: 2, name: 'Segmenti' })) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });

  it('con solo matchSection la mostra e non chiede nulla di più; senza, non c\'è', async () => {
    const api = stubActivitiesApi(() => jsonResponse(fullDetail({ source: 'strava', segments: [] })));
    await renderDetail(undefined, () => <section aria-label="Abbinamento di prova" />);
    expect(await screen.findByRole('region', { name: 'Abbinamento di prova' })).toBeInTheDocument();
    expect(api.urls().filter((url) => !url.pathname.startsWith('/api/activities'))).toHaveLength(0);
  });

  it('con la sezione assente e un errore del dettaglio, nessuna sezione', async () => {
    stubActivitiesApi(() => new Response(null, { status: 404 }));
    await renderDetail(() => <section aria-label="Sezione di prova" />);
    expect(await screen.findByRole('heading', { level: 1, name: 'Attività non trovata' })).toBeInTheDocument();
    expect(screen.queryByRole('region', { name: 'Sezione di prova' })).not.toBeInTheDocument();
  });
});
