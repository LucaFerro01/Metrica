import { expect, test, type ConsoleMessage, type Locator, type Page, type Route } from '@playwright/test';
import { fulfillSession, horizontalOverflow, italianLight, SESSION_PATH } from './support';

// Mappa e profilo altimetrico nel dettaglio dell'attività (maps: AC-001…AC-006) sulla build di produzione, con MapLibre vero e
// l'API simulata (`page.route`). Dati sintetici e coordinate inventate. I file della mappa rispondono 404, salvo nei test dello
// sfondo, che servono un PMTiles minimo generato qui in memoria: nessun download.

const ORIGIN = 'http://localhost:5173';
const ID = '00000000-0000-4000-8000-000000000042';
const DETAIL_PATH = `/api/activities/${ID}`;
const START = Date.parse('2026-11-18T07:30:00+00:00');

/** Stato di partenza con lingua e tema dati. */
const state = (language: 'it' | 'en', theme: 'light' | 'dark') => ({
  cookies: [],
  origins: [
    {
      origin: ORIGIN,
      localStorage: [
        { name: 'metrica.language', value: language },
        { name: 'metrica.theme', value: theme },
      ],
    },
  ],
});

// Senza animazioni la mappa si sposta subito: nessuna attesa a tempo.
test.use({ storageState: italianLight, contextOptions: { reducedMotion: 'reduce' } });

// Percorso a «L»: 15 passi di circa 100 m verso nord, poi 15 verso est, uno ogni 30 s. Il punto `i` sta a `i × 100 m`,
// al secondo `i × 30`, alla quota `100 + i × 5` m. Tre giri da 10 passi: l'ultimo finisce sull'arrivo.
const POINTS = Array.from({ length: 31 }, (_, i) => i);
const latitude = POINTS.map((i) => 12.3456 + Math.min(i, 15) * 0.0009);
const longitude = POINTS.map((i) => 45.6789 + Math.max(i - 15, 0) * 0.000921);
/** Gradi delle coordinate qui sopra: non devono comparire in indirizzi, console o memoria del browser. */
const COORDINATES = /12\.3[4-6]\d|45\.[6-7]\d\d/;

function detail({ gps = true, altitude = true } = {}) {
  return {
    id: ID,
    externalId: 'c'.repeat(64),
    sport: 'ride',
    startTime: new Date(START).toISOString(),
    distanceMeters: 3000,
    elapsedSeconds: 900,
    movingSeconds: 880,
    elevationGainMeters: 150,
    source: 'file',
    summary: { avgHeartRate: 151, maxHeartRate: 180, avgPowerWatts: 212, avgCadence: 84 },
    laps: [0, 1, 2].map((i) => ({
      startTime: new Date(START + i * 300_000).toISOString(),
      elapsedSeconds: 300,
      distanceMeters: 1000,
    })),
    segments: [],
    stream: {
      timeOffsetSeconds: POINTS.map((i) => i * 30),
      latitude: gps ? latitude : null,
      longitude: gps ? longitude : null,
      altitudeMeters: altitude ? POINTS.map((i) => 100 + i * 5) : null,
      heartRate: null,
      powerWatts: null,
      cadence: null,
      speedMetersPerSecond: null,
    },
  };
}

interface Traffic {
  /** Ogni richiesta del browser, comprese quelle dei web worker. */
  requests: string[];
  /** Testo e indirizzo di ogni messaggio in console (pagina e worker). */
  console: { type: string; text: string; url: string }[];
  pageErrors: string[];
}

type MapsHandler = (route: Route, url: URL) => Promise<void> | void;

/** Intercetta ogni `/api/*` (i file della mappa danno 404 salvo `maps`) e registra richieste e console. */
async function open(page: Page, options: { gps?: boolean; altitude?: boolean; maps?: MapsHandler } = {}): Promise<Traffic> {
  const traffic: Traffic = { requests: [], console: [], pageErrors: [] };
  const record = (message: ConsoleMessage) =>
    traffic.console.push({ type: message.type(), text: message.text(), url: message.location().url });
  page.context().on('request', (request) => traffic.requests.push(request.url()));
  page.on('console', record);
  page.on('worker', (worker) => worker.on('console', record));
  page.on('pageerror', (error) => traffic.pageErrors.push(error.message));

  await page.route(
    (url) => url.pathname.startsWith('/api/'),
    async (route) => {
      const url = new URL(route.request().url());
      if (url.pathname === SESSION_PATH) return fulfillSession(route);
      if (url.pathname === DETAIL_PATH) {
        return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(detail(options)) });
      }
      if (url.pathname.startsWith('/api/maps/') && options.maps) return options.maps(route, url);
      return route.fulfill({ status: 404, body: '' });
    },
  );
  await page.goto(`/activities/${ID}`);
  return traffic;
}

const isPhone = (page: Page) => (page.viewportSize()?.width ?? 0) < 768;
const mapBox = (page: Page) => page.locator('.route-map');
const slider = (page: Page) => page.getByRole('slider', { name: /Punto del percorso|Point on the route/ });
const startMark = (page: Page) => page.locator('[data-mark="start"]');
const finishMark = (page: Page) => page.locator('[data-mark="finish"]');
const cursorMark = (page: Page) => page.locator('[data-mark="cursor"]');
const missingText = 'Lo sfondo della mappa non è disponibile: si vede solo il percorso.';

/** Attende la mappa disegnata; senza sfondo anche l'avviso, dopo il quale lo stile non cambia più. */
async function mapReady(page: Page, warning: string | null = missingText) {
  await expect(page.locator('canvas.maplibregl-canvas')).toBeVisible();
  await expect(startMark(page)).toBeVisible();
  if (warning) await expect(mapBox(page).locator('xpath=..').getByText(warning)).toBeVisible();
}

/** Centro di un segno rispetto al riquadro della mappa: non cambia scorrendo la pagina. */
async function offset(page: Page, mark: Locator): Promise<{ x: number; y: number }> {
  const [box, frame] = [await mark.boundingBox(), await mapBox(page).boundingBox()];
  // Il centro del contenitore del segno: l'etichetta è posizionata in assoluto e non lo sposta.
  return {
    x: Math.round(box!.x + box!.width / 2 - frame!.x),
    y: Math.round(box!.y + box!.height / 2 - frame!.y),
  };
}

const span = async (page: Page) => {
  const [a, b] = [await offset(page, startMark(page)), await offset(page, finishMark(page))];
  return Math.hypot(a.x - b.x, a.y - b.y);
};

const center = (locator: Locator) => locator.evaluate((element) => element.scrollIntoView({ block: 'center' }));

/** Dove si vede il punto `index` (relativo alla mappa), lasciando poi il cursore sulla partenza. */
async function positionOfPoint(page: Page, index: number) {
  await slider(page).fill(String(index));
  await expect(cursorMark(page)).toHaveCount(1);
  const at = await offset(page, cursorMark(page));
  await slider(page).fill('0');
  await expect.poll(() => offset(page, cursorMark(page))).not.toEqual(at);
  await center(mapBox(page));
  const frame = (await mapBox(page).boundingBox())!;
  return { x: frame.x + at.x, y: frame.y + at.y };
}

/** Pixel della mappa vicini a un colore: dice che cosa è stato davvero disegnato sul canvas. */
async function pixelsOfColor(page: Page, hex: string): Promise<number> {
  const png = await mapBox(page).screenshot();
  return page.evaluate(
    async ({ base64, color }) => {
      const bytes = Uint8Array.from(atob(base64), (character) => character.charCodeAt(0));
      const bitmap = await createImageBitmap(new Blob([bytes], { type: 'image/png' }));
      const context = new OffscreenCanvas(bitmap.width, bitmap.height).getContext('2d')!;
      context.drawImage(bitmap, 0, 0);
      const { data } = context.getImageData(0, 0, bitmap.width, bitmap.height);
      const wanted = [1, 3, 5].map((at) => Number.parseInt(color.slice(at, at + 2), 16));
      let count = 0;
      for (let i = 0; i < data.length; i += 4) {
        if (wanted.every((value, channel) => Math.abs(data[i + channel]! - value) <= 6)) count += 1;
      }
      return count;
    },
    { base64: png.toString('base64'), color: hex },
  );
}

/** REQ-017, AC-006: stessa origine, nessuna coordinata o indice di tile in indirizzi, console e memoria del browser. */
async function expectPrivate(page: Page, traffic: Traffic) {
  for (const request of traffic.requests) {
    if (/^(data|blob):/.test(request)) continue;
    expect(new URL(request).origin).toBe(ORIGIN);
    expect(decodeURIComponent(request)).not.toMatch(COORDINATES);
  }
  for (const message of traffic.console) {
    const full = `${message.text} ${message.url}`;
    expect(full).not.toMatch(COORDINATES);
    expect(full).not.toMatch(/pmtiles:\/\/|\/\d+\/\d+\/\d+/);
    // Gli unici errori ammessi sono quelli che il browser scrive da sé per le risposte 404 simulate (senza indirizzo nel testo).
    if (message.type === 'error') expect(message.text).toMatch(/^Failed to load resource/);
  }
  expect(traffic.pageErrors).toEqual([]);
  // Qui si ispeziona la memoria del browser: l'accesso tramite `shared/lib/storage` non avrebbe senso.
  // eslint-disable-next-line no-restricted-globals
  const stored = await page.evaluate(() => JSON.stringify([{ ...localStorage }, { ...sessionStorage }]));
  expect(stored).not.toMatch(COORDINATES);
}

const requestedPaths = (traffic: Traffic) => traffic.requests.map((request) => new URL(request).pathname);
/** Chunk caricati a richiesta per mappa e profilo, e file della mappa. */
const ROUTE_ASSETS = /maplibre|ElevationChart|^\/api\/maps\//;

test.describe('percorso senza sfondo', () => {
  test('AC-001, AC-005: traccia intera, partenza, arrivo, giri, profilo, avviso e resto del dettaglio', async ({ page }) => {
    const traffic = await open(page);
    await mapReady(page);

    const map = page.getByRole('group', { name: 'Mappa del percorso' });
    await expect(map).toHaveAccessibleDescription('Percorso di 3,00\u00a0km. Giri: 3, elencati nella tabella dei giri.');
    await expect(map.getByRole('img', { name: 'Partenza' })).toBeVisible();
    await expect(map.getByRole('img', { name: 'Arrivo' })).toBeVisible();
    // Il terzo giro finisce sull'arrivo: il suo segno è diradato, l'arrivo resta.
    await expect(map.getByRole('img', { name: /^Fine del giro/ })).toHaveCount(2);
    await expect(page.locator('[data-mark="lap"]')).toHaveCount(3);
    await expect(map.getByText('© OpenStreetMap, Protomaps')).toBeVisible();
    await expect.poll(() => pixelsOfColor(page, '#c2410c')).toBeGreaterThan(200);

    // Inquadrata per intero: tutti i segni visibili stanno nel riquadro.
    const frame = (await mapBox(page).boundingBox())!;
    for (const mark of [startMark(page), finishMark(page)]) {
      const at = await offset(page, mark);
      expect(at.x).toBeGreaterThan(0);
      expect(at.x).toBeLessThan(frame.width);
      expect(at.y).toBeGreaterThan(0);
      expect(at.y).toBeLessThan(frame.height);
    }

    await expect(page.getByRole('img', { name: 'Profilo altimetrico' }).locator('.recharts-line-curve')).toHaveCount(1);
    await page.getByRole('button', { name: 'Mostra la tabella dei valori' }).click();
    await expect(page.getByRole('table', { name: /Campione di 31 punti su 31/ })).toBeVisible();
    await expect(page.getByRole('heading', { level: 2, name: 'Giri' })).toBeVisible();
    await expect(page.getByRole('heading', { level: 1, name: 'Bici' })).toBeVisible();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);

    // Il riscontro positivo di AC-004: con il GPS libreria, grafico e sfondo si chiedono davvero.
    const paths = requestedPaths(traffic);
    expect(paths.some((path) => path.includes('maplibreEngine'))).toBe(true);
    expect(paths.some((path) => path.includes('ElevationChart'))).toBe(true);
    expect(paths).toContain('/api/maps/basemap.pmtiles');
    await expectPrivate(page, traffic);
  });

  test('AC-002: le frecce sul cursore spostano il punto sulla mappa e aggiornano il testo', async ({ page }) => {
    await open(page);
    await mapReady(page);
    await expect(cursorMark(page)).toHaveCount(0);

    await slider(page).focus();
    await expect(cursorMark(page)).toHaveCount(1);
    const atStart = await offset(page, cursorMark(page));
    await slider(page).press('ArrowRight');
    await slider(page).press('ArrowRight');
    await expect(slider(page)).toHaveAttribute('aria-valuetext', 'Distanza 200\u00a0m, tempo 1:00, quota 110\u00a0m');
    await expect(page.getByTestId('cursor-text')).toHaveText('Distanza 200\u00a0m, tempo 1:00, quota 110\u00a0m');
    // I primi passi vanno verso nord: il punto sale.
    await expect.poll(async () => (await offset(page, cursorMark(page))).y).toBeLessThan(atStart.y);
    await expect(page.locator('.recharts-reference-line-line')).toHaveCount(1);
  });

  test('AC-003: un clic sulla traccia sceglie il punto sul profilo', async ({ page }) => {
    await open(page);
    await mapReady(page);
    for (const index of [5, 25]) {
      const at = await positionOfPoint(page, index);
      await page.mouse.click(at.x, at.y);
      await expect(slider(page)).toHaveValue(String(index));
      await expect(page.locator('.recharts-reference-line-line')).toHaveCount(1);
    }
  });

  test('la mappa da tastiera: frecce, più e meno, bottoni di zoom e «inquadra tutto»', async ({ page }) => {
    await open(page);
    await mapReady(page);
    const canvas = page.locator('canvas.maplibregl-canvas');
    const initial = await offset(page, startMark(page));
    const initialSpan = await span(page);

    // Il canvas si raggiunge con Tab.
    let reached = false;
    for (let i = 0; i < 60 && !reached; i += 1) {
      await page.keyboard.press('Tab');
      reached = await canvas.evaluate((element) => element === document.activeElement);
    }
    expect(reached).toBe(true);
    await page.keyboard.press('ArrowRight');
    await expect.poll(async () => (await offset(page, startMark(page))).x).toBeLessThan(initial.x);

    await page.keyboard.press('Equal');
    await expect.poll(() => span(page)).toBeGreaterThan(initialSpan * 1.5);
    await page.keyboard.press('Minus');
    await expect.poll(() => span(page)).toBeLessThan(initialSpan * 1.1);

    await page.getByRole('button', { name: 'Ingrandisci' }).press('Enter');
    await expect.poll(() => span(page)).toBeGreaterThan(initialSpan * 1.5);
    await page.getByRole('button', { name: 'Riduci' }).press('Enter');
    await expect.poll(() => span(page)).toBeLessThan(initialSpan * 1.1);
    await page.getByRole('button', { name: 'Riduci' }).press('Enter');
    await expect.poll(() => span(page)).toBeLessThan(initialSpan * 0.6);
    await page.getByRole('button', { name: 'Inquadra tutto il percorso' }).press('Enter');
    await expect.poll(() => offset(page, startMark(page))).toEqual(initial);
  });

  test('AC-006: spostando e ingrandendo la mappa nessun terzo e nessuna coordinata esce', async ({ page }) => {
    const traffic = await open(page);
    await mapReady(page);
    const initial = await offset(page, startMark(page));
    await center(mapBox(page));
    const frame = (await mapBox(page).boundingBox())!;
    await page.mouse.move(frame.x + frame.width / 2, frame.y + frame.height / 2);
    await page.mouse.down();
    await page.mouse.move(frame.x + frame.width / 2 - 60, frame.y + frame.height / 2 - 40, { steps: 5 });
    await page.mouse.up();
    await expect.poll(() => offset(page, startMark(page))).not.toEqual(initial);
    const before = await span(page);
    await page.getByRole('button', { name: 'Ingrandisci' }).click();
    await expect.poll(() => span(page)).toBeGreaterThan(before * 1.5);
    await expectPrivate(page, traffic);
  });

  test('i web worker di MapLibre passano da `page.route`', async ({ page }) => {
    let fromWorker = 0;
    await open(page, {
      maps: (route, url) => {
        if (url.pathname !== '/api/maps/probe-from-worker') return route.fulfill({ status: 404, body: '' });
        fromWorker += 1;
        return route.fulfill({ status: 418, body: '' });
      },
    });
    await mapReady(page);
    await expect.poll(() => page.workers().length).toBeGreaterThan(0);
    const worker = page.workers()[0]!;
    // Il 418 può venire solo dall'intercettazione: senza, risponderebbe il proxy di anteprima.
    expect(await worker.evaluate(() => fetch('/api/maps/probe-from-worker').then((response) => response.status))).toBe(418);
    expect(fromWorker).toBe(1);
  });

  test('il cambio di tema ridisegna la mappa e conserva il cursore', async ({ page }) => {
    await open(page);
    await mapReady(page);
    await slider(page).fill('5');
    await expect(cursorMark(page)).toHaveCount(1);
    await page.evaluate(() => document.documentElement.classList.add('dark'));
    await expect.poll(() => pixelsOfColor(page, '#fb923c')).toBeGreaterThan(200);
    await expect(cursorMark(page)).toHaveCount(1);
  });

  test('senza quota: mappa e cursore, niente profilo', async ({ page }) => {
    const traffic = await open(page, { altitude: false });
    await mapReady(page);
    await slider(page).fill('2');
    await expect(slider(page)).toHaveAttribute('aria-valuetext', 'Distanza 200\u00a0m, tempo 1:00');
    await expect(page.getByRole('img', { name: 'Profilo altimetrico' })).toHaveCount(0);
    expect(requestedPaths(traffic).filter((path) => path.includes('ElevationChart'))).toEqual([]);
  });

  test('bersagli di 44 px sul telefono', async ({ page }) => {
    test.skip(!isPhone(page), 'il requisito riguarda il telefono');
    await open(page);
    await mapReady(page);
    for (const target of [
      page.getByRole('button', { name: 'Ingrandisci' }),
      page.getByRole('button', { name: 'Riduci' }),
      page.getByRole('button', { name: 'Inquadra tutto il percorso' }),
      slider(page),
      page.getByRole('button', { name: 'Mostra la tabella dei valori' }),
    ]) {
      const box = (await target.boundingBox())!;
      expect(box.width).toBeGreaterThanOrEqual(44);
      expect(box.height).toBeGreaterThanOrEqual(44);
    }
  });
});

test.describe('percorso: stati', () => {
  test('AC-004: senza GPS solo la riga, e nessuna richiesta di libreria, grafico o sfondo', async ({ page }) => {
    const traffic = await open(page, { gps: false });
    await expect(page.getByText('Questa attività non ha un percorso GPS.')).toBeVisible();
    await expect(page.getByRole('heading', { level: 2, name: 'Giri' })).toBeVisible();
    await expect(slider(page)).toHaveCount(0);
    await expect(mapBox(page)).toHaveCount(0);
    await page.waitForLoadState('networkidle');
    expect(requestedPaths(traffic).filter((path) => ROUTE_ASSETS.test(path))).toEqual([]);
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });

  test('senza WebGL: messaggio al posto della mappa, profilo e dettaglio restano', async ({ page }) => {
    await page.addInitScript(() => {
      const original = HTMLCanvasElement.prototype.getContext;
      HTMLCanvasElement.prototype.getContext = function (this: HTMLCanvasElement, type: string, ...rest: unknown[]) {
        return type.startsWith('webgl') ? null : (original as (...args: unknown[]) => unknown).call(this, type, ...rest);
      } as typeof HTMLCanvasElement.prototype.getContext;
    });
    const traffic = await open(page);
    await expect(page.getByText('La mappa non è disponibile su questo dispositivo o browser.')).toBeVisible();
    await slider(page).fill('5');
    await expect(page.locator('.recharts-reference-line-line')).toHaveCount(1);
    await expect(page.getByRole('heading', { level: 2, name: 'Giri' })).toBeVisible();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
    await expectPrivate(page, traffic);
  });

  test('chunk della mappa non scaricato: messaggio con «Ricarica», il resto resta', async ({ page }) => {
    await page.route(
      (url) => /\/assets\/maplibreEngine-.*\.js$/.test(url.pathname),
      (route) => route.abort(),
    );
    await open(page);
    await expect(page.getByRole('alert').filter({ hasText: 'Non è stato possibile caricare la mappa.' })).toBeVisible();
    const reload = page.getByRole('button', { name: 'Ricarica la pagina' });
    expect((await reload.boundingBox())?.height).toBeGreaterThanOrEqual(44);
    await expect(page.getByRole('img', { name: 'Profilo altimetrico' })).toBeVisible();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });
});

test.describe('percorso in inglese', () => {
  test.use({ storageState: state('en', 'light') });

  test('testi della mappa, dei controlli, del cursore e dello stato senza sfondo', async ({ page }) => {
    await open(page);
    await mapReady(page, 'The map background is not available: only the route is shown.');
    const map = page.getByRole('group', { name: 'Route map' });
    await expect(map).toHaveAccessibleDescription('Route of 3.00\u00a0km. Laps: 3, listed in the laps table.');
    for (const name of ['Start', 'Finish', 'End of lap 1', 'End of lap 2']) {
      await expect(map.getByRole('img', { name, exact: true })).toBeVisible();
    }
    for (const name of ['Zoom in', 'Zoom out', 'Fit the whole route']) {
      await expect(map.getByRole('button', { name })).toBeVisible();
    }
    await slider(page).fill('2');
    await expect(slider(page)).toHaveAttribute('aria-valuetext', 'Distance 200\u00a0m, time 1:00, altitude 110\u00a0m');
    await expect(page.getByRole('img', { name: 'Elevation profile' })).toBeVisible();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });
});

test.describe('percorso col tocco', () => {
  test.use({ hasTouch: true });

  /**
   * Un dito vero che sale di 150 px: gli eventi di tocco passano da CDP, così decide il browser (con `touch-action`) se la pagina
   * scorre. `Input.synthesizeScrollGesture` in headless non scorre nemmeno sul testo. Solo Chromium.
   */
  async function swipeUp(page: Page, target: Locator) {
    await center(target);
    const box = (await target.boundingBox())!;
    const [x, y] = [Math.round(box.x + box.width / 2), Math.round(box.y + box.height / 2)];
    const cdp = await page.context().newCDPSession(page);
    const before = await page.evaluate(() => window.scrollY);
    await cdp.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: [{ x, y }] });
    for (let step = 1; step <= 10; step += 1) {
      await cdp.send('Input.dispatchTouchEvent', { type: 'touchMove', touchPoints: [{ x, y: y - step * 15 }] });
    }
    await cdp.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] });
    await expect.poll(() => page.evaluate(() => window.scrollY)).toBeGreaterThan(before + 50);
    await cdp.detach();
  }

  test('AC-003: un tocco sulla traccia sceglie il punto', async ({ page }) => {
    await open(page);
    await mapReady(page);
    const at = await positionOfPoint(page, 5);
    await page.touchscreen.tap(at.x, at.y);
    await expect(slider(page)).toHaveValue('5');
    await expect(page.locator('.recharts-reference-line-line')).toHaveCount(1);
  });

  test('tocco sul profilo: `tap` e trascinamento orizzontale muovono il cursore', async ({ page }) => {
    await open(page);
    await mapReady(page);
    const grid = page.getByRole('img', { name: 'Profilo altimetrico' }).locator('.recharts-cartesian-grid');
    await expect(grid).toBeVisible();
    await center(grid);

    // Il grafico si ridimensiona dopo il primo disegno: il riquadro si rilegge a ogni tentativo.
    await expect(async () => {
      const box = (await grid.boundingBox())!;
      await page.touchscreen.tap(box.x + box.width - 2, box.y + box.height / 2);
      await expect(slider(page)).toHaveValue('30', { timeout: 500 });
    }).toPass();
    await expect(cursorMark(page)).toHaveCount(1);

    const box = (await grid.boundingBox())!;
    const y = box.y + box.height / 2;
    const cdp = await page.context().newCDPSession(page);
    const touch = (type: 'touchStart' | 'touchMove' | 'touchEnd', x?: number) =>
      cdp.send('Input.dispatchTouchEvent', { type, touchPoints: x === undefined ? [] : [{ x, y }] });
    await touch('touchStart', box.x + box.width - 2);
    for (let step = 1; step <= 10; step += 1) await touch('touchMove', box.x + box.width - 2 - (step * (box.width - 4)) / 20);
    // Metà grafico: il punto di mezzo, mentre il dito è ancora appoggiato.
    await expect.poll(async () => Math.abs(Number(await slider(page).inputValue()) - 15)).toBeLessThanOrEqual(1);
    await touch('touchEnd');
    await cdp.detach();
  });

  test('un dito che scorre sulla mappa o sul profilo scorre la pagina e non muove la mappa', async ({ page }) => {
    await open(page);
    await mapReady(page);
    const initial = await offset(page, startMark(page));
    await swipeUp(page, mapBox(page));
    // La pagina può essere ancora in movimento: la mappa è ferma quando il segno torna allo stesso scarto.
    await expect.poll(() => offset(page, startMark(page))).toEqual(initial);
    await swipeUp(page, page.getByRole('img', { name: 'Profilo altimetrico' }));
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });

  test('bersagli di 44 px dove si tocca, a ogni larghezza', async ({ page }) => {
    await open(page);
    await mapReady(page);
    for (const name of ['Ingrandisci', 'Riduci', 'Inquadra tutto il percorso']) {
      const box = (await page.getByRole('button', { name }).boundingBox())!;
      expect(box.width).toBeGreaterThanOrEqual(44);
      expect(box.height).toBeGreaterThanOrEqual(44);
    }
  });
});

// --- Sfondo sintetico -------------------------------------------------------------------------------------------------------

const varint = (value: number): number[] => (value < 128 ? [value] : [(value % 128) + 128, ...varint(Math.floor(value / 128))]);
const zigzag = (value: number) => (value < 0 ? -2 * value - 1 : 2 * value);
/** Campo protobuf a lunghezza esplicita. */
const field = (number: number, bytes: number[]) => [...varint(number * 8 + 2), ...varint(bytes.length), ...bytes];

/** Tile vettoriale con un solo strato `water`: un quadrato che copre tutto il tile. */
function waterTile(): Buffer {
  const geometry = [
    9, // MoveTo, un punto
    ...[-64, -64].map(zigzag),
    26, // LineTo, tre punti
    ...[4224, 0, 0, 4224, -4224, 0].map(zigzag),
    15, // ClosePath
  ].flatMap(varint);
  const feature = [3 * 8, 3, ...field(4, geometry)]; // tipo: poligono
  const layer = [...field(1, [...Buffer.from('water')]), ...field(2, feature), 5 * 8, ...varint(4096), 15 * 8, 2];
  return Buffer.from(field(3, layer));
}

/** PMTiles v3 minimo, senza compressione: un solo tile allo zoom 0, con il riquadro `[ovest, sud, est, nord]` dato. */
function pmtiles(tile: Buffer, bounds: [number, number, number, number]): Buffer {
  const directory = Buffer.from([1, 0, 1, ...varint(tile.length), 1]); // una voce: id 0, serie 1, lunghezza, scarto 0
  const metadata = Buffer.from('{}');
  const header = Buffer.alloc(127);
  header.write('PMTiles');
  header.writeUInt8(3, 7);
  const metadataAt = 127 + directory.length;
  const tileAt = metadataAt + metadata.length;
  [127, directory.length, metadataAt, metadata.length, tileAt, 0, tileAt, tile.length, 1, 1, 1].forEach((value, i) =>
    header.writeBigUInt64LE(BigInt(value), 8 + i * 8),
  );
  // Raggruppato, nessuna compressione (indici e tile), tipo MVT, zoom da 0 a 0.
  Buffer.from([1, 1, 1, 1, 0, 0]).copy(header, 96);
  bounds.forEach((value, i) => header.writeInt32LE(value * 1e7, 102 + i * 4));
  return Buffer.concat([header, directory, metadata, tile]);
}

const PNG_1X1 = Buffer.from(
  'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==',
  'base64',
);

/** I file della mappa: l'archivio a intervalli (come il gateway) e uno sprite vuoto. `served` elenca ciò che è uscito. */
function basemapFiles(archive: Buffer, served: string[]): MapsHandler {
  return (route, url) => {
    const name = url.pathname.slice('/api/maps/'.length);
    if (name === 'basemap.pmtiles') {
      const range = /^bytes=(\d+)-(\d+)$/.exec(route.request().headers()['range'] ?? '');
      if (!range) return route.fulfill({ status: 400, body: '' });
      const start = Number(range[1]);
      const end = Math.min(Number(range[2]), archive.length - 1);
      served.push(`${name} ${start}-${end}`);
      return route.fulfill({
        status: 206,
        contentType: 'application/octet-stream',
        headers: { 'content-range': `bytes ${start}-${end}/${archive.length}` },
        body: archive.subarray(start, end + 1),
      });
    }
    served.push(name);
    if (/^sprites\/v4\/(light|dark)\.json$/.test(name)) return route.fulfill({ contentType: 'application/json', body: '{}' });
    if (/^sprites\/v4\/(light|dark)\.png$/.test(name)) return route.fulfill({ contentType: 'image/png', body: PNG_1X1 });
    return route.fulfill({ status: 404, body: '' });
  };
}

const WORLD: [number, number, number, number] = [-180, -85, 180, 85];

test.describe('percorso con sfondo (PMTiles sintetico)', () => {
  for (const [theme, water, line] of [
    ['light', '#80deea', '#c2410c'],
    ['dark', '#31353f', '#fb923c'],
  ] as const) {
    test.describe(`tema ${theme}`, () => {
      test.use({ storageState: state('it', theme) });

      test('lo sfondo si disegna sotto la traccia, dalla stessa origine e senza avvisi', async ({ page }) => {
        const served: string[] = [];
        const traffic = await open(page, { maps: basemapFiles(pmtiles(waterTile(), WORLD), served) });
        await mapReady(page, null);
        await expect.poll(() => pixelsOfColor(page, water)).toBeGreaterThan(5_000);
        await expect.poll(() => pixelsOfColor(page, line)).toBeGreaterThan(200);
        await expect(page.getByText(missingText)).toHaveCount(0);
        await expect(page.getByText(/esce dalla zona/)).toHaveCount(0);
        await expect(page.getByText('© OpenStreetMap, Protomaps')).toBeVisible();
        expect(served).toContain(`sprites/v4/${theme}.json`);

        // Spostamento e zoom con lo sfondo: nessun terzo (AC-006).
        const before = await span(page);
        await page.getByRole('button', { name: 'Ingrandisci' }).click();
        await expect.poll(() => span(page)).toBeGreaterThan(before * 1.5);
        await expectPrivate(page, traffic);
      });
    });
  }

  test('percorso fuori dalla zona coperta: avviso, traccia visibile', async ({ page }) => {
    await open(page, { maps: basemapFiles(pmtiles(waterTile(), [0, 0, 1, 1]), []) });
    await mapReady(page, 'Il percorso esce dalla zona coperta dallo sfondo della mappa.');
    await expect.poll(() => pixelsOfColor(page, '#c2410c')).toBeGreaterThan(200);
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });

  test('un tile illeggibile non scrive nulla in console e lascia la traccia', async ({ page }) => {
    const served: string[] = [];
    const broken = Buffer.alloc(64, 0xff);
    const archive = pmtiles(broken, WORLD);
    const traffic = await open(page, { maps: basemapFiles(archive, served) });
    await mapReady(page, null);
    // Il tile guasto è stato davvero chiesto: è l'ultimo intervallo dell'archivio.
    await expect.poll(() => served).toContain(`basemap.pmtiles ${archive.length - broken.length}-${archive.length - 1}`);
    await expect.poll(() => pixelsOfColor(page, '#c2410c')).toBeGreaterThan(200);
    await page.waitForLoadState('networkidle');
    await expectPrivate(page, traffic);
  });
});
