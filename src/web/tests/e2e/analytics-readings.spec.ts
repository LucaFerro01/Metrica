import { expect, test, type Page, type Route } from '@playwright/test';
import { horizontalOverflow, italianLight, mockSession } from './support';

// Sezioni di lettura della pagina Analisi (T18): curva di forma, riepiloghi, record, stime e confronto, con l'API simulata
// (`page.route`). Girano a 375 px e a 1280 px, in italiano e in inglese. Tutti i dati sono sintetici e relativi a oggi (UTC).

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

const id = (n: number) => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;
const json = (route: Route, body: unknown, status = 200) =>
  route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });

const iso = (date: Date) => date.toISOString().slice(0, 10);
const addDays = (day: string, count: number) => iso(new Date(Date.parse(`${day}T00:00:00Z`) + count * 86_400_000));
const between = (from: string, to: string) => {
  const days: string[] = [];
  for (let day = from; day <= to; day = addDays(day, 1)) days.push(day);
  return days;
};

const totals = (n: number) => ({ distanceMeters: 10_000 * n, movingSeconds: 3000 * n, elevationGainMeters: 100 * n, tss: 50 * n, activityCount: n });

function load(from: string, to: string) {
  let ctl = 0;
  let atl = 0;
  const days = between(from, to).map((day, index) => {
    const dayLoad = index % 3 === 1 ? 60 : 0;
    const tsb = ctl - atl;
    ctl += (dayLoad - ctl) / 42;
    atl += (dayLoad - atl) / 7;
    return { day, load: dayLoad, ctl, atl, tsb };
  });
  return { from, to, sport: null, method: 'ctl-atl-ema-1-over-n', ctlDays: 42, atlDays: 7, seriesStart: from, days, algorithmVersion: 1, recomputing: false };
}

function summaries(period: string, from: string, to: string) {
  const periods: unknown[] = [];
  let start = addDays(from, -3);
  for (let i = 0; start <= to; i += 1) {
    periods.push({ start, end: addDays(start, 6), total: totals(i % 4 === 0 ? 0 : 2), bySport: [{ sport: 'run', totals: totals(1) }] });
    start = addDays(start, 7);
  }
  return { period, from, to, method: 'calendar-summaries-utc', periods, total: totals(20), bySport: [{ sport: 'run', totals: totals(10) }, { sport: 'ride', totals: totals(10) }], algorithmVersion: 1, recomputing: false };
}

const WINDOWS: [string, string, string, string][] = [
  ['run', 'time', '1km', 's'], ['run', 'time', '5km', 's'], ['run', 'time', '10km', 's'], ['run', 'time', 'half', 's'], ['run', 'time', 'marathon', 's'],
  ['ride', 'power', '5s', 'W'], ['ride', 'power', '1min', 'W'], ['ride', 'power', '5min', 'W'], ['ride', 'power', '20min', 'W'], ['ride', 'power', '60min', 'W'],
  ['swim', 'time', '100m', 's'], ['swim', 'time', '400m', 's'], ['swim', 'time', '1500m', 's'],
];

function records(today: string) {
  return {
    items: WINDOWS.map(([sport, kind, windowKey, unit], index) =>
      index % 2 === 0
        ? { sport, kind, windowKey, unit, value: kind === 'power' ? 300 + index : 900 + index * 100, activityId: id(500 + index), day: addDays(today, -index - 1), omittedReason: null }
        : { sport, kind, windowKey, unit, value: null, activityId: null, day: null, omittedReason: 'insufficient-data' },
    ),
    algorithmVersion: 1,
    recomputing: false,
  };
}

function estimates(from: string, to: string, today: string) {
  return {
    from,
    to,
    vo2max: {
      method: 'vo2max-trend-sma-28d', unit: 'ml/kg/min', indicative: true, omittedReason: null, latest: 52.3, confidence: 'medium',
      points: [-10, -5, -1].map((offset, i) => ({ day: addDays(to, offset), value: 51 + i, method: 'vo2max-acsm-run-hrr', smoothed: 51 + i / 2, windowCount: i + 1 })),
      dataUsed: ['samples=3', 'window-days=28'], limits: ['indicative', 'no-lab-test'], algorithmVersion: 1,
    },
    ftp: {
      method: 'ftp-95pct-20min', unit: 'W', indicative: true, omittedReason: null, watts: 286, best20MinWatts: 301, sourceActivityId: id(503), sourceDay: addDays(today, -9),
      effortCount: 4, nearBestCount: 3, confidence: 'high', dataUsed: ['window=20min', 'efforts=4'], limits: ['indicative', 'no-lab-test'], algorithmVersion: 1,
    },
    tdee: {
      method: 'tdee-mifflin-plus-activities', unit: 'kJ', indicative: true, omittedReason: null, omittedDays: 1,
      days: [-2, -1].map((offset) => ({ day: addDays(to, offset), totalKj: 9000, basalKj: 7500, activityKj: 1500, confidence: 'medium', dataUsed: ['bmr=mifflin-st-jeor'], limits: ['indicative'] })),
      algorithmVersion: 1,
    },
    algorithmVersion: 1,
    recomputing: false,
  };
}

const metric = (a: number, b: number) => ({ a, b, difference: b - a, percentChange: a === 0 ? null : ((b - a) / a) * 100 });
const comparison = (a: number, b: number) => ({ distance: metric(a * 1000, b * 1000), movingTime: metric(a * 100, b * 100), elevation: metric(0, b), tss: metric(a, b) });

function compare(aFrom: string, aTo: string, bFrom: string, bTo: string) {
  return {
    a: { from: aFrom, to: aTo }, b: { from: bFrom, to: bTo }, method: 'period-comparison',
    total: comparison(40, 50), bySport: [{ sport: 'run', comparison: comparison(40, 50) }, { sport: 'swim', comparison: comparison(0, 5) }],
    algorithmVersion: 1, recomputing: false,
  };
}

interface Options {
  failing?: string;
  recomputing?: boolean;
  /** Intervallo richiesto a /load, per le verifiche. */
  loadRanges?: string[];
  /** Oggi (UTC, ISO) calcolato una sola volta dal test, per non attraversare la mezzanotte tra una chiamata e l'altra. */
  today?: string;
  /** Ritardo di ogni risposta dell'API (caricamento lento). */
  delayMs?: number;
  /** Nessun profilo, nessuna attivita': ogni sezione risponde vuota. */
  empty?: boolean;
}

const emptyTotals = totals(0);

/** Risposte di un utente senza profilo né attività; `null` per i percorsi che restano quelli di sempre (stato, costanti, zone). */
function emptyReading(path: string, q: URLSearchParams, today: string): unknown {
  switch (path) {
    case '/load':
      return { ...load(q.get('from')!, q.get('to')!), seriesStart: null, days: [] };
    case '/summaries':
      return { period: q.get('period'), from: q.get('from'), to: q.get('to'), method: 'calendar-summaries-utc', periods: [], total: emptyTotals, bySport: [], algorithmVersion: 1, recomputing: false };
    case '/records':
      return { items: [], algorithmVersion: 1, recomputing: false };
    case '/estimates':
      return {
        from: q.get('from') ?? addDays(today, -29), to: q.get('to') ?? today,
        vo2max: { method: 'vo2max-trend-sma-28d', unit: 'ml/kg/min', indicative: true, omittedReason: 'insufficient-data', latest: null, confidence: null, points: [], dataUsed: [], limits: [], algorithmVersion: 1 },
        ftp: { method: 'ftp-95pct-20min', unit: 'W', indicative: true, omittedReason: 'insufficient-data', watts: null, best20MinWatts: null, sourceActivityId: null, sourceDay: null, effortCount: 0, nearBestCount: 0, confidence: null, dataUsed: [], limits: [], algorithmVersion: 1 },
        tdee: { method: 'tdee-mifflin-plus-activities', unit: 'kJ', indicative: true, omittedReason: 'missing-threshold', omittedDays: 30, days: [], algorithmVersion: 1 },
        algorithmVersion: 1, recomputing: false,
      };
    case '/compare':
      return {
        a: { from: q.get('aFrom'), to: q.get('aTo') }, b: { from: q.get('bFrom'), to: q.get('bTo') }, method: 'period-comparison',
        total: { distance: metric(0, 0), movingTime: metric(0, 0), elevation: metric(0, 0), tss: metric(0, 0) }, bySport: [], algorithmVersion: 1, recomputing: false,
      };
    default:
      return null;
  }
}

async function mockReadings(page: Page, options: Options = {}) {
  await mockSession(page);
  const today = options.today ?? iso(new Date());
  await page.route('**/api/analytics/**', async (route) => {
    const url = new URL(route.request().url());
    const path = url.pathname.replace('/api/analytics', '');
    const q = url.searchParams;
    if (route.request().method() !== 'GET') return json(route, { type: 'urn:metrica:problem:not-found', title: 'x', status: 404 }, 404);
    if (path === `/${options.failing}`) return json(route, { type: 'urn:metrica:problem:internal-error', title: 'x', status: 500 }, 500);
    if (options.delayMs) await new Promise((resolve) => setTimeout(resolve, options.delayMs));
    const recomputing = options.recomputing === true;
    const withFlag = <T extends object>(body: T) => ({ ...body, recomputing });
    if (options.empty) {
      const emptyBody = emptyReading(path, q, today);
      if (emptyBody) return json(route, emptyBody);
    }
    switch (path) {
      case '/load': {
        options.loadRanges?.push(`${q.get('from')}..${q.get('to')}`);
        return json(route, withFlag(load(q.get('from')!, q.get('to')!)));
      }
      case '/summaries': return json(route, withFlag(summaries(q.get('period')!, q.get('from')!, q.get('to')!)));
      case '/records': return json(route, withFlag(records(today)));
      case '/estimates': return json(route, withFlag(estimates(q.get('from') ?? addDays(today, -29), q.get('to') ?? today, today)));
      case '/compare': return json(route, withFlag(compare(q.get('aFrom')!, q.get('aTo')!, q.get('bFrom')!, q.get('bTo')!)));
      case '/status': return json(route, { state: recomputing ? 'recomputing' : 'idle', openJobs: recomputing ? 1 : 0, algorithmVersion: 1 });
      case '/profile': return json(route, { asOf: today, kinds: [], pendingProposals: [] });
      case '/zones': return json(route, { on: today, metrics: [] });
      case '/load/settings': return json(route, { ctlDays: 42, atlDays: 7 });
      default: return json(route, { type: 'urn:metrica:problem:not-found', title: 'x', status: 404 }, 404);
    }
  });
}

async function expectNoHorizontalScroll(page: Page) {
  expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
}

test.describe('italiano', () => {
  test.use({ storageState: italianLight });

  test('le cinque sezioni si vedono con i loro valori e senza scorrimento orizzontale', async ({ page }) => {
    await mockReadings(page);
    await page.goto('/analisi');
    for (const name of ['Curva di forma', 'Riepiloghi', 'Record personali', 'Stime fisiologiche', 'Confronto tra periodi']) {
      await expect(page.getByRole('region', { name, exact: true })).toBeVisible();
    }
    await expect(page.getByRole('img', { name: /^Curva di forma dal/ })).toBeVisible();
    await expect(page.getByText('Costanti usate: CTL 42 giorni, ATL 7 giorni.')).toBeVisible();
    await expect(page.getByRole('table', { name: 'Record: Bici' })).toBeVisible();
    await expect(page.getByText('52,3 ml/kg/min')).toBeVisible();
    await expect(page.getByRole('table', { name: 'Confronto: Totale' })).toBeVisible();
    await expect(page.getByText('Stima indicativa: non è un consiglio medico né un test di laboratorio.').first()).toBeVisible();
    await expectNoHorizontalScroll(page);
  });

  test('curva con 1830 giorni e tabella aperta: nessuno scorrimento orizzontale e tabella raggiungibile da tastiera', async ({ page }) => {
    const today = iso(new Date());
    const loadRanges: string[] = [];
    await mockReadings(page, { loadRanges, today });
    await page.goto('/analisi');
    const region = page.getByRole('region', { name: 'Curva di forma', exact: true });
    await region.getByRole('button', { name: 'Intervallo personalizzato' }).click();
    await region.getByLabel('Dal', { exact: true }).fill(addDays(today, -1829));
    await region.getByRole('button', { name: 'Applica' }).click();
    await expect(region.getByRole('img', { name: /^Curva di forma dal/ })).toBeVisible();
    await expect.poll(() => loadRanges.at(-1)).toBe(`${addDays(today, -1829)}..${today}`);
    const toggle = region.getByRole('button', { name: 'Mostra la tabella dei valori' });
    await toggle.focus();
    await page.keyboard.press('Enter');
    await expect(region.getByRole('button', { name: 'Nascondi la tabella dei valori' })).toHaveAttribute('aria-expanded', 'true');
    const table = region.getByRole('region', { name: 'Valori della curva di forma', exact: true });
    await table.focus();
    await expect(table).toBeFocused();
    await expectNoHorizontalScroll(page);
  });

  test('riepiloghi con tabella larga e confronto con intervalli scelti: nessuno scorrimento orizzontale', async ({ page }) => {
    await mockReadings(page);
    await page.goto('/analisi');
    const summariesRegion = page.getByRole('region', { name: 'Riepiloghi', exact: true });
    await summariesRegion.getByLabel('Periodo').selectOption('month');
    await expect(summariesRegion.getByRole('table', { name: 'Riepiloghi per mese' })).toBeVisible();
    const compareRegion = page.getByRole('region', { name: 'Confronto tra periodi', exact: true });
    await compareRegion.getByRole('button', { name: 'Ultime 12 settimane rispetto alle 12 precedenti' }).click();
    await expect(compareRegion.getByRole('table', { name: 'Confronto: Nuoto' })).toBeVisible();
    await expectNoHorizontalScroll(page);
  });

  test('«Come si calcola» si apre e si chiude con la tastiera', async ({ page }) => {
    await mockReadings(page);
    await page.goto('/analisi');
    const region = page.getByRole('region', { name: 'Confronto tra periodi', exact: true });
    const button = region.getByRole('button', { name: 'Come si calcola: Confronto tra periodi' });
    await button.focus();
    await page.keyboard.press('Enter');
    await expect(button).toHaveAttribute('aria-expanded', 'true');
    await expect(region.getByRole('region', { name: 'Spiegazione: Confronto tra periodi', exact: true })).toBeVisible();
    await page.keyboard.press('Escape');
    await expect(button).toHaveAttribute('aria-expanded', 'false');
    await expect(button).toBeFocused();
  });

  test('una sezione in errore non nasconde le altre e permette di riprovare', async ({ page }) => {
    await mockReadings(page, { failing: 'records' });
    await page.goto('/analisi');
    const records = page.getByRole('region', { name: 'Record personali', exact: true });
    await expect(records.getByRole('alert')).toBeVisible();
    await expect(records.getByRole('button', { name: 'Riprova' })).toBeVisible();
    await expect(page.getByRole('region', { name: 'Riepiloghi', exact: true }).getByRole('table', { name: 'Riepiloghi per settimana' })).toBeVisible();
    await expectNoHorizontalScroll(page);
  });

  test('dati in aggiornamento: un solo avviso per la pagina', async ({ page }) => {
    await mockReadings(page, { recomputing: true });
    await page.goto('/analisi');
    await expect(page.getByText('Dati in aggiornamento')).toHaveCount(1);
  });
});


test.describe('stati della pagina (italiano)', () => {
  test.use({ storageState: italianLight });

  test('caricamento lento: gli stati di caricamento si vedono, poi arrivano le sezioni, senza scorrimento orizzontale', async ({ page }) => {
    const today = iso(new Date());
    await mockReadings(page, { today, delayMs: 1500 });
    await page.goto('/analisi');
    await expect(page.getByRole('heading', { level: 1, name: 'Analisi' })).toBeVisible();
    await expect(page.getByText('Caricamento della curva di forma…')).toBeVisible();
    await expect(page.getByText('Caricamento dei riepiloghi…')).toBeVisible();
    await expectNoHorizontalScroll(page);
    await expect(page.getByRole('img', { name: /^Curva di forma dal/ })).toBeVisible({ timeout: 15_000 });
    await expect(page.getByText('Caricamento della curva di forma…')).toHaveCount(0);
    await expectNoHorizontalScroll(page);
  });

  test('dati vuoti: nessun profilo e nessuna attività, ogni sezione mostra il suo stato vuoto, senza scorrimento orizzontale', async ({ page }) => {
    const today = iso(new Date());
    await mockReadings(page, { today, empty: true });
    await page.goto('/analisi');
    await expect(page.getByRole('heading', { level: 1, name: 'Analisi' })).toBeVisible();
    await expect(page.getByText(/Nessun carico registrato fino al/)).toBeVisible();
    await expect(page.getByText("Nessuna attività nell'intervallo scelto.")).toBeVisible();
    await expect(page.getByText('Non ci sono ancora record')).toBeVisible();
    await expect(page.getByText('Stima non disponibile: dati insufficienti.').first()).toBeVisible();
    await expect(page.getByText('Nessuna attività in nessuno dei due periodi.')).toBeVisible();
    await expect(page.getByText('Il profilo è vuoto')).toBeVisible();
    await expectNoHorizontalScroll(page);
  });
});

test.describe('english', () => {
  test.use({ storageState: englishLight });

  test('sections and tables are translated, with no horizontal scroll', async ({ page }) => {
    await mockReadings(page);
    await page.goto('/analisi');
    for (const name of ['Fitness curve', 'Summaries', 'Personal records', 'Physiological estimates', 'Period comparison']) {
      await expect(page.getByRole('region', { name, exact: true })).toBeVisible();
    }
    await expect(page.getByRole('table', { name: 'Records: Ride' })).toBeVisible();
    await expect(page.getByRole('table', { name: 'Comparison: Total' })).toBeVisible();
    await expectNoHorizontalScroll(page);
  });
});
