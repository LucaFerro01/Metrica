import { expect, test, type Page, type Route } from '@playwright/test';
import { fulfillSession, horizontalOverflow, italianLight, SESSION_PATH } from './support';

// «Zone e carico» nel dettaglio dell'attività (T19; REQ-028, REQ-029; AC-024, AC-025) con l'API simulata (`page.route`): con e senza
// stream, con il ricalcolo in corso, in italiano e in inglese, e con errori che non bloccano il dettaglio. Girano a 375 px e a
// 1280 px (progetti di `playwright.config.ts`). Dati sintetici e fissi: nessuna dipendenza dalla data odierna.

const englishLight = {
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
};

const ID = '00000000-0000-4000-8000-000000000007';
const json = (route: Route, body: unknown, status = 200) =>
  route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });

const detail = {
  id: ID,
  externalId: 'a'.repeat(64),
  sport: 'ride',
  startTime: '2026-11-18T07:30:00+00:00',
  distanceMeters: 42195,
  elapsedSeconds: 7384,
  movingSeconds: 7001,
  elevationGainMeters: 456,
  source: 'file',
  summary: { avgHeartRate: 151, maxHeartRate: 180, avgPowerWatts: 212, avgCadence: 84 },
  laps: [],
  segments: [],
  stream: {
    timeOffsetSeconds: [0, 7384],
    latitude: null,
    longitude: null,
    altitudeMeters: null,
    heartRate: null,
    powerWatts: null,
    cadence: null,
    speedMetersPerSecond: null,
  },
};

function zone(metric: string, limits: number[], seconds: number[]) {
  return {
    metric,
    unit: metric === 'hr' ? 'bpm' : metric === 'power' ? 'W' : 'm/s',
    method: metric === 'hr' ? 'hr-karvonen-5' : 'power-coggan-7',
    limits,
    seconds,
    totalSeconds: seconds.reduce((sum, value) => sum + value, 0),
  };
}

const withStream = {
  activityId: ID,
  sport: 'ride',
  day: '2026-11-18',
  load: { tss: 85.4, method: 'power-np-coggan' },
  normalizedPower: 212.4,
  intensityFactor: 0.853,
  pacePer100m: null,
  zones: [
    zone('hr', [120, 130, 140, 150], [600, 1200, 1800, 900, 300]),
    zone('power', [110, 150, 180, 210, 240, 300], [300, 600, 1500, 1200, 600, 300, 300]),
  ],
  records: [],
  vo2maxSample: null,
  energySample: null,
  omitted: [],
  anomalies: [{ stream: 'power', kind: 'out-of-range', count: 3, firstOffsetSeconds: 10, lastOffsetSeconds: 400, affectedSeconds: 7 }],
  algorithmVersion: 1,
  computedAt: '2026-11-18T10:00:00+00:00',
  recomputing: false,
};

const withoutStream = {
  ...withStream,
  load: null,
  normalizedPower: null,
  intensityFactor: null,
  zones: [],
  anomalies: [],
  omitted: [
    { key: 'zones.hr', reason: 'missing-stream' },
    { key: 'zones.power', reason: 'missing-threshold' },
    { key: 'tss', reason: 'missing-stream' },
    { key: 'intensity_factor', reason: 'missing-stream' },
    { key: 'normalized_power', reason: 'missing-stream' },
  ],
};

interface Options {
  metrics?: (route: Route, calls: number) => Promise<void> | void;
  status?: 'idle' | 'recomputing';
}

async function mockDetail(page: Page, options: Options = {}) {
  let metricsCalls = 0;
  await page.route(
    (url) => url.pathname.startsWith('/api/'),
    async (route) => {
      const url = new URL(route.request().url());
      if (url.pathname === SESSION_PATH) return fulfillSession(route);
      if (url.pathname === `/api/activities/${ID}`) return json(route, detail);
      if (url.pathname === `/api/analytics/activities/${ID}/metrics`) {
        metricsCalls += 1;
        return options.metrics ? options.metrics(route, metricsCalls) : json(route, withStream);
      }
      if (url.pathname === '/api/analytics/status') {
        const recomputing = options.status === 'recomputing';
        return json(route, { state: recomputing ? 'recomputing' : 'idle', openJobs: recomputing ? 1 : 0, algorithmVersion: 1 });
      }
      return json(route, { type: 'urn:metrica:problem:not-found', title: 'x', status: 404 }, 404);
    },
  );
}

test.describe('zone e carico nel dettaglio (italiano)', () => {
  test.use({ storageState: italianLight });

  test('attività con stream: carico, NP, IF, tabelle delle zone e avvisi, senza scorrimento orizzontale', async ({ page }) => {
    await mockDetail(page);
    await page.goto(`/activities/${ID}`);
    const section = page.getByRole('region', { name: 'Zone e carico' });
    await expect(section.getByRole('heading', { level: 2, name: 'Zone e carico' })).toBeVisible();
    await expect(section.getByText('Potenza normalizzata (Coggan)').first()).toBeVisible();
    await expect(section.getByText('212 W')).toBeVisible();
    await expect(section.getByText('0,85')).toBeVisible();
    const table = section.getByRole('table', { name: 'Tempo nelle zone: Potenza' });
    await expect(table).toBeVisible();
    await expect(table.getByRole('columnheader')).toHaveText(['Zona', 'Da', 'A', 'Tempo', 'Quota']);
    await expect(table.getByRole('row')).toHaveCount(8);
    await expect(section.getByRole('table', { name: 'Tempo nelle zone: Frequenza cardiaca' })).toBeVisible();
    await expect(section.getByRole('list', { name: 'Avvisi sui dati' })).toContainText('Potenza');
    // Il dettaglio resta intero.
    await expect(page.getByRole('heading', { level: 1, name: 'Bici' })).toBeVisible();
    await expect(page.getByText('Distanza', { exact: true })).toBeVisible();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });

  test('attività senza stream: dice quali dati mancano e perché, con il link alla pagina Analisi', async ({ page }) => {
    await mockDetail(page, { metrics: (route) => json(route, withoutStream) });
    await page.goto(`/activities/${ID}`);
    const section = page.getByRole('region', { name: 'Zone e carico' });
    const missing = section.getByRole('list', { name: 'Dati mancanti' });
    await expect(missing).toBeVisible();
    await expect(missing.getByRole('listitem')).toHaveCount(4);
    await expect(missing).toContainText("Nell'attività non è registrato il dato necessario");
    await expect(missing).toContainText('Manca la soglia necessaria');
    await expect(section.getByRole('table')).toHaveCount(0);
    const link = missing.getByRole('link', { name: 'Imposta le soglie nella pagina Analisi' });
    await expect(link).toHaveAttribute('href', '/analisi');
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
    await link.click();
    await expect(page).toHaveURL(/\/analisi$/);
  });

  test('ricalcolo in corso: lo dice e i dati restano visibili', async ({ page }) => {
    await mockDetail(page, { metrics: (route) => json(route, { ...withStream, recomputing: true }), status: 'recomputing' });
    await page.goto(`/activities/${ID}`);
    const section = page.getByRole('region', { name: 'Zone e carico' });
    await expect(section.getByText(/Dati in aggiornamento/)).toBeVisible();
    await expect(section.getByRole('table', { name: 'Tempo nelle zone: Potenza' })).toBeVisible();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });

  test('metriche non ancora disponibili (404): messaggio con «Riprova»; il dettaglio resta e il secondo tentativo riesce', async ({ page }) => {
    await mockDetail(page, {
      metrics: (route, calls) => (calls === 1 ? json(route, { type: 'urn:metrica:problem:activity-not-found', title: 'TESTO-DEL-SERVER', status: 404 }, 404) : json(route, withStream)),
    });
    await page.goto(`/activities/${ID}`);
    const section = page.getByRole('region', { name: 'Zone e carico' });
    await expect(section.getByText(/non sono ancora disponibili/)).toBeVisible();
    await expect(page.getByText('TESTO-DEL-SERVER')).toHaveCount(0);
    await expect(page.getByRole('heading', { level: 1, name: 'Bici' })).toBeVisible();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
    await section.getByRole('button', { name: 'Riprova' }).click();
    await expect(section.getByRole('table', { name: 'Tempo nelle zone: Potenza' })).toBeVisible();
  });

  test('errore del server: avviso con «Riprova», senza testo del server; il dettaglio resta', async ({ page }) => {
    await mockDetail(page, {
      metrics: (route) => json(route, { type: 'urn:metrica:problem:internal-error', title: 'TESTO-DEL-SERVER', status: 500 }, 500),
    });
    await page.goto(`/activities/${ID}`);
    const section = page.getByRole('region', { name: 'Zone e carico' });
    await expect(section.getByRole('alert')).toContainText('Il servizio non risponde in questo momento');
    await expect(page.getByText('TESTO-DEL-SERVER')).toHaveCount(0);
    await expect(page.getByRole('heading', { level: 1, name: 'Bici' })).toBeVisible();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });

  test('caricamento lento: stato accessibile finché le metriche non arrivano', async ({ page }) => {
    let release: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    await mockDetail(page, {
      metrics: async (route) => {
        await gate;
        await json(route, withStream);
      },
    });
    await page.goto(`/activities/${ID}`);
    const section = page.getByRole('region', { name: 'Zone e carico' });
    await expect(section.getByRole('status').filter({ hasText: 'Caricamento delle metriche' })).toBeVisible();
    release();
    await expect(section.getByRole('table', { name: 'Tempo nelle zone: Potenza' })).toBeVisible();
  });

  test('da tastiera: Tab raggiunge «Come si calcola», Invio apre la spiegazione e Esc la chiude', async ({ page }) => {
    await mockDetail(page);
    await page.goto(`/activities/${ID}`);
    const section = page.getByRole('region', { name: 'Zone e carico' });
    await expect(section.getByRole('table', { name: 'Tempo nelle zone: Potenza' })).toBeVisible();
    const button = section.getByRole('button', { name: 'Come si calcola: Carico (TSS)' });
    let reached = false;
    for (let i = 0; i < 80 && !reached; i += 1) {
      await page.keyboard.press('Tab');
      reached = await button.evaluate((element) => element === document.activeElement);
    }
    expect(reached).toBe(true);
    await page.keyboard.press('Enter');
    await expect(button).toHaveAttribute('aria-expanded', 'true');
    const panel = section.getByRole('region', { name: 'Spiegazione: Carico (TSS)' });
    await expect(panel).toBeVisible();
    await expect(panel).toContainText("Versione dell'algoritmo: 1");
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
    await page.keyboard.press('Escape');
    await expect(button).toHaveAttribute('aria-expanded', 'false');
    await expect(button).toBeFocused();
  });
});

test.describe('zone e carico nel dettaglio (inglese)', () => {
  test.use({ storageState: englishLight });

  test('testi, intestazioni e unità seguono la lingua', async ({ page }) => {
    await mockDetail(page);
    await page.goto(`/activities/${ID}`);
    const section = page.getByRole('region', { name: 'Zones and load' });
    await expect(section.getByRole('heading', { level: 2, name: 'Zones and load' })).toBeVisible();
    const table = section.getByRole('table', { name: 'Time in zones: Power' });
    await expect(table.getByRole('columnheader')).toHaveText(['Zone', 'From', 'To', 'Time', 'Share']);
    await expect(section.getByText('Method: Normalized power (Coggan)')).toBeVisible();
    await expect(section.getByText('0.85')).toBeVisible();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });

  test('senza stream: motivi e invito in inglese', async ({ page }) => {
    await mockDetail(page, { metrics: (route) => json(route, withoutStream) });
    await page.goto(`/activities/${ID}`);
    const section = page.getByRole('region', { name: 'Zones and load' });
    const missing = section.getByRole('list', { name: 'Missing data' });
    await expect(missing).toContainText('The activity does not record the necessary data.');
    await expect(missing.getByRole('link', { name: 'Set the thresholds on the Analysis page' })).toHaveAttribute('href', '/analisi');
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });
});
