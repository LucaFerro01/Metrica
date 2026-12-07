import { expect, test, type Page, type Route } from '@playwright/test';
import { fulfillSession, horizontalOverflow, italianLight, SESSION_PATH } from './support';

// Profilo → Strava (stato della sincronizzazione e «Sincronizza ora») e, nelle attività, fonte e segmenti (T16;
// REQ-013, REQ-014, REQ-023, REQ-024; AC-012, AC-013, AC-019). Tutte le chiamate `/api/*` sono intercettate: nessun servizio
// reale. Girano a 375 px e a 1280 px (progetti di `playwright.config.ts`); nessuna pagina deve scorrere in orizzontale.

test.use({ storageState: italianLight });

const SYNC = '/api/ingestion/strava/sync';
const LAST = '2026-12-04T10:15:00+00:00';

const ACCOUNT = {
  id: '11111111-1111-4111-8111-111111111111',
  displayName: 'Anna Rossi',
  email: 'anna@example.com',
  hasPassword: true,
  stravaLinked: true,
  stravaStatus: 'active',
};

const state = (overrides: Record<string, unknown> = {}) => ({
  status: 'not_started',
  foundCount: 0,
  importedCount: 0,
  failedCount: 0,
  errorCode: null,
  lastSyncedAt: null,
  pausedUntil: null,
  ...overrides,
});

const json = (route: Route, body: unknown, status = 200) =>
  route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });

const problem = (route: Route, status: number, code: string) =>
  route.fulfill({
    status,
    contentType: 'application/problem+json',
    body: JSON.stringify({ type: `urn:metrica:problem:${code}`, title: 'TESTO-DEL-SERVER', status, detail: 'DETTAGLIO-DEL-SERVER' }),
  });

interface Mock {
  account?: typeof ACCOUNT;
  get?: (route: Route, reads: number) => Promise<void> | void;
  post?: (route: Route) => Promise<void> | void;
}

async function mockApi(page: Page, options: Mock = {}) {
  const calls: string[] = [];
  let reads = 0;
  await page.route(
    (url) => url.pathname.startsWith('/api/'),
    async (route) => {
      const request = route.request();
      const url = new URL(request.url());
      const key = `${request.method()} ${url.pathname}`;
      calls.push(key);
      switch (key) {
        case `GET ${SESSION_PATH}`:
          return fulfillSession(route);
        case 'GET /api/identity/account/me':
          return json(route, options.account ?? ACCOUNT);
        case 'GET /api/identity/external/providers':
          return json(route, { strava: true });
        case `GET ${SYNC}`:
          reads += 1;
          return options.get ? options.get(route, reads) : json(route, state());
        case `POST ${SYNC}`:
          return options.post ? options.post(route) : json(route, state({ status: 'running' }), 202);
        default:
          return route.fulfill({ status: 404 });
      }
    },
  );
  return calls;
}

const noOverflow = async (page: Page) => expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
const syncNow = (page: Page) => page.getByRole('button', { name: 'Sincronizza ora' });

test.describe('Profilo: stato della sincronizzazione', () => {
  test('non avviata: «Sincronizza ora» avvia e mostra «in corso» con il pulsante disabilitato', async ({ page }) => {
    const calls = await mockApi(page, { post: (route) => json(route, state({ status: 'running', foundCount: 0 }), 202) });
    await page.goto('/profilo');
    await expect(page.getByText('La sincronizzazione non è ancora iniziata.')).toBeVisible();
    await noOverflow(page);
    await syncNow(page).click();
    await expect(page.getByText('Sincronizzazione in corso…')).toBeVisible();
    await expect(syncNow(page)).toBeDisabled();
    expect(calls.filter((call) => call === `POST ${SYNC}`)).toHaveLength(1);
    await noOverflow(page);
  });

  test('in corso con avanzamento, poi in pausa e completata con errori: nessuno scorrimento orizzontale', async ({ page }) => {
    const steps = [
      state({ status: 'running', foundCount: 120, importedCount: 45 }),
      state({ status: 'running', foundCount: 120, importedCount: 45, pausedUntil: '2026-12-05T16:30:00+00:00' }),
      state({ status: 'completed', foundCount: 120, importedCount: 110, failedCount: 3, lastSyncedAt: LAST }),
    ];
    let current = 0;
    await mockApi(page, { get: (route) => json(route, steps[Math.min(current, steps.length - 1)]) });
    await page.goto('/profilo');
    await expect(page.getByText('Attività trovate: 120. Importate o aggiornate: 45.')).toBeVisible();
    await expect(page.getByText(/già presenti e invariate/)).toBeVisible();
    await expect(syncNow(page)).toBeDisabled();
    await noOverflow(page);

    // Ricaricando la pagina si legge il passo successivo (il polling reale è da 5 s: qui non si attende).
    current = 1;
    await page.reload();
    await expect(page.getByText(/In pausa per i limiti di richieste di Strava\. Riprende intorno a/)).toBeVisible();
    await noOverflow(page);

    current = 2;
    await page.reload();
    await expect(page.getByText(/Sincronizzazione completata il/)).toBeVisible();
    await expect(page.getByText('Attività non importate a causa di errori: 3.')).toBeVisible();
    await expect(syncNow(page)).toBeEnabled();
    await noOverflow(page);
  });

  test('il polling porta da «in corso» a «completata» da solo', async ({ page }) => {
    await mockApi(page, {
      get: (route, reads) =>
        json(route, reads < 2 ? state({ status: 'running', foundCount: 5, importedCount: 1 }) : state({ status: 'completed', lastSyncedAt: LAST })),
    });
    await page.goto('/profilo');
    await expect(page.getByText('Sincronizzazione in corso…')).toBeVisible();
    await expect(page.getByText(/Sincronizzazione completata il/)).toBeVisible({ timeout: 15_000 });
    await expect(syncNow(page)).toBeEnabled();
    await noOverflow(page);
  });

  test('409: avvisa che è già in corso e mostra lo stato in corso', async ({ page }) => {
    await mockApi(page, {
      get: (route, reads) => json(route, reads === 1 ? state() : state({ status: 'running', foundCount: 2 })),
      post: (route) => problem(route, 409, 'sync-in-progress'),
    });
    await page.goto('/profilo');
    await syncNow(page).click();
    await expect(page.getByText('Una sincronizzazione è già in corso.')).toBeVisible();
    await expect(page.getByText('Sincronizzazione in corso…')).toBeVisible();
    await expect(syncNow(page)).toBeDisabled();
    await expect(page.locator('body')).not.toContainText('TESTO-DEL-SERVER');
    await expect(page.locator('body')).not.toContainText('DETTAGLIO-DEL-SERVER');
    await noOverflow(page);
  });

  test('404 not-linked: avvisa che Strava non risulta collegato, senza testo del server', async ({ page }) => {
    await mockApi(page, { post: (route) => problem(route, 404, 'not-linked') });
    await page.goto('/profilo');
    await syncNow(page).click();
    await expect(page.getByText('Strava non risulta collegato. Collegalo di nuovo dal Profilo.')).toBeVisible();
    await expect(page.locator('body')).not.toContainText('TESTO-DEL-SERVER');
    await expect(page.locator('body')).not.toContainText('DETTAGLIO-DEL-SERVER');
    await noOverflow(page);
  });

  for (const [name, code, text] of [
    ['permesso mancante', 'missing-scope', /Manca il permesso di leggere tutte le attività \(activity:read_all\)/],
    ['recupero fallito', 'backfill-failed', /Non è stato possibile scaricare le attività da Strava/],
  ] as const) {
    test(`errore ${name} (${code}): testo con il rimedio`, async ({ page }) => {
      await mockApi(page, { get: (route) => json(route, state({ status: 'error', errorCode: code })) });
      await page.goto('/profilo');
      await expect(page.getByText(text)).toBeVisible();
      await expect(syncNow(page)).toBeEnabled();
      await noOverflow(page);
    });
  }

  test('collegamento da rifare (reauth_required): «Ricollega Strava», nessuna sincronizzazione', async ({ page }) => {
    const calls = await mockApi(page, { account: { ...ACCOUNT, stravaStatus: 'reauth_required' } });
    await page.goto('/profilo');
    const link = page.getByRole('link', { name: 'Ricollega Strava' });
    await expect(link).toBeVisible();
    expect(new URL((await link.getAttribute('href')) ?? '', 'http://localhost:5173').searchParams.get('returnUrl')).toBe('/profilo');
    await expect(syncNow(page)).toHaveCount(0);
    expect(calls).not.toContain(`GET ${SYNC}`);
    await noOverflow(page);
  });

  test('stato revoked: «Ricollega Strava» al posto di «Sincronizza ora»', async ({ page }) => {
    await mockApi(page, { get: (route) => json(route, state({ status: 'revoked' })) });
    await page.goto('/profilo');
    await expect(page.getByRole('link', { name: 'Ricollega Strava' })).toBeVisible();
    await expect(syncNow(page)).toHaveCount(0);
    await noOverflow(page);
  });

  test('lettura dello stato non riuscita: errore tradotto con «Riprova», senza testo del server', async ({ page }) => {
    await mockApi(page, { get: (route, reads) => (reads === 1 ? problem(route, 500, 'boom') : json(route, state())) });
    await page.goto('/profilo');
    await expect(page.getByText('Non è stato possibile leggere lo stato della sincronizzazione.')).toBeVisible();
    await expect(page.locator('body')).not.toContainText('TESTO-DEL-SERVER');
    await page.getByRole('button', { name: 'Riprova' }).click();
    await expect(page.getByText('La sincronizzazione non è ancora iniziata.')).toBeVisible();
    await noOverflow(page);
  });
});

test.describe('Profilo: lingua inglese', () => {
  test.use({
    storageState: {
      cookies: [],
      origins: [
        {
          origin: 'http://localhost:5173',
          localStorage: [
            { name: 'metrica.language', value: 'en' },
            { name: 'metrica.theme', value: 'light' },
          ],
        },
      ],
    },
  });

  test('i testi dello stato e dei pulsanti seguono la lingua', async ({ page }) => {
    await mockApi(page, { get: (route) => json(route, state({ status: 'completed', foundCount: 1, importedCount: 1, lastSyncedAt: LAST })) });
    await page.goto('/profilo');
    await expect(page.getByText(/Sync completed on/)).toBeVisible();
    await expect(page.getByRole('button', { name: 'Sync now' })).toBeEnabled();
    await noOverflow(page);
  });
});

// --- Attività: fonte e segmenti ---------------------------------------------------------------------------------------

const uuid = (n: number) => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;

function item(n: number, source: string) {
  return {
    id: uuid(n),
    externalId: `ext-${n}`,
    sport: 'run',
    startTime: '2026-11-19T07:30:00+00:00',
    distanceMeters: 10_000,
    elapsedSeconds: 3_000,
    elevationGainMeters: 80,
    source,
  };
}

const longName = 'Salita-lunghissima-senza-spazi-'.repeat(8);

function detail(source: string, segments: unknown[]) {
  return {
    ...item(1, source),
    movingSeconds: 2_900,
    summary: { avgHeartRate: 150, maxHeartRate: 180, avgPowerWatts: null, avgCadence: 84 },
    laps: [],
    segments,
    stream: {
      timeOffsetSeconds: [0, 3000],
      latitude: null,
      longitude: null,
      altitudeMeters: null,
      heartRate: null,
      powerWatts: null,
      cadence: null,
      speedMetersPerSecond: null,
    },
  };
}

const segment = (n: number, overrides: Record<string, unknown> = {}) => ({
  externalSegmentId: `seg-${n}`,
  name: `Salita ${n}`,
  distanceMeters: 1_200 + n,
  elapsedSeconds: 305,
  startOffsetSeconds: n * 100,
  endOffsetSeconds: n * 100 + 305,
  prRank: null,
  komRank: null,
  ...overrides,
});

async function mockActivities(page: Page, options: { detail?: unknown; list?: unknown[] } = {}) {
  const urls: URL[] = [];
  await page.route(
    (url) => url.pathname.startsWith('/api/'),
    async (route) => {
      const url = new URL(route.request().url());
      urls.push(url);
      if (url.pathname === SESSION_PATH) return fulfillSession(route);
      if (url.pathname === '/api/activities') {
        const source = url.searchParams.get('source');
        const all = options.list ?? [item(1, 'file'), item(2, 'strava')];
        const items = source ? all.filter((entry) => (entry as { source: string }).source === source) : all;
        return json(route, { items, page: 1, pageSize: 20, total: items.length });
      }
      if (url.pathname === `/api/activities/${uuid(1)}`) return json(route, options.detail);
      return route.fulfill({ status: 404 });
    },
  );
  return urls;
}

test.describe('Attività: fonte e segmenti', () => {
  test('la lista mostra la fonte di ogni attività (anche due uguali) e il filtro per fonte', async ({ page }) => {
    const urls = await mockActivities(page, { list: [item(1, 'file'), item(2, 'strava')] });
    await page.goto('/activities');
    const phone = (page.viewportSize()?.width ?? 0) < 768;
    const container = phone ? page.getByRole('list', { name: 'Elenco delle attività' }) : page.getByRole('table', { name: 'Elenco delle attività' });
    await expect(container.getByText('File', { exact: true }).filter({ visible: true })).toHaveCount(1);
    await expect(container.getByText('Strava', { exact: true }).filter({ visible: true })).toHaveCount(1);
    await noOverflow(page);

    await page.getByRole('group', { name: 'Filtra per fonte' }).getByRole('button', { name: 'Strava' }).click();
    await expect(page).toHaveURL(/\/activities\?source=strava$/);
    await expect(container.getByText('File', { exact: true })).toHaveCount(0);
    await expect(container.getByText('Strava', { exact: true }).filter({ visible: true })).toHaveCount(1);
    expect(urls.some((url) => url.pathname === '/api/activities' && url.searchParams.get('source') === 'strava')).toBe(true);
    await noOverflow(page);
  });

  test('il dettaglio mostra fonte e segmenti con PR e KOM, anche con un nome lunghissimo', async ({ page }) => {
    await mockActivities(page, {
      detail: detail('strava', [segment(1, { prRank: 1, komRank: 1 }), segment(2, { name: longName, prRank: 2, komRank: 4 }), segment(3)]),
    });
    await page.goto(`/activities/${uuid(1)}`);
    await expect(page.getByRole('heading', { level: 2, name: 'Segmenti' })).toBeVisible();
    const table = page.getByRole('table', { name: 'Segmenti' });
    await expect(table.getByRole('row')).toHaveCount(4);
    await expect(table.getByText('Salita 1')).toBeVisible();
    await expect(table).toContainText('PR');
    await expect(table).toContainText('KOM n. 4');
    await expect(page.getByText('Fonte', { exact: true })).toBeVisible();
    await noOverflow(page);
  });

  test('stato vuoto accessibile: per Strava senza segmenti e per un file', async ({ page }) => {
    await mockActivities(page, { detail: detail('strava', []) });
    await page.goto(`/activities/${uuid(1)}`);
    const region = page.getByRole('region', { name: 'Segmenti' });
    await expect(region.getByText('Nessun segmento in questa attività.')).toBeVisible();
    await noOverflow(page);

    await page.unroute((url) => url.pathname.startsWith('/api/'));
    await mockActivities(page, { detail: detail('file', []) });
    await page.reload();
    await expect(page.getByRole('region', { name: 'Segmenti' }).getByText(/solo per le attività importate da Strava/)).toBeVisible();
    await noOverflow(page);
  });
});
