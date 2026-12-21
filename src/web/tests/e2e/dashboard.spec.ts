import { expect, test, type Page, type Route } from '@playwright/test';
import { fulfillSession, horizontalOverflow, italianLight, SESSION_PATH } from './support';

// Dashboard e abbinamento nel dettaglio attività (T24; REQ-036, REQ-037, REQ-038; AC-026, AC-027) con le API simulate (`page.route`): nessun
// servizio reale. Gira a 375 px e a 1280 px (progetti di `playwright.config.ts`). «Adesso» è mercoledì 2026-12-16 (UTC); la Dashboard usa il
// «oggi» della risposta. Valori sintetici e fissi.

const englishLight = {
  cookies: [],
  origins: [{ origin: 'http://localhost:5173', localStorage: [{ name: 'metrica.language', value: 'en' }, { name: 'metrica.theme', value: 'light' }] }],
};

const NOW = new Date('2026-12-16T10:00:00Z');
const id = (n: number) => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;
const stamp = '2026-12-01T10:00:00+00:00';
const json = (route: Route, body: unknown, status = 200, headers: Record<string, string> = {}) =>
  route.fulfill({ status, contentType: 'application/json', headers, body: JSON.stringify(body) });
const problem = (route: Route, code: string, status: number, extra: Record<string, unknown> = {}) =>
  route.fulfill({
    status,
    contentType: 'application/problem+json',
    body: JSON.stringify({ type: `urn:metrica:problem:${code}`, title: 'TITOLO-DEL-SERVER', status, detail: 'DETTAGLIO-DEL-SERVER', ...extra }),
  });

const planned = (overrides: Record<string, unknown> = {}) => ({
  durationSeconds: 3600,
  durationPartial: false,
  distanceMeters: 10000,
  distancePartial: false,
  loadTss: 55,
  loadPartial: false,
  ...overrides,
});

const entry = (n: number, overrides: Record<string, unknown> = {}) => ({
  id: id(500 + n),
  day: '2026-12-14',
  sport: 'run',
  title: `Voce ${n}`,
  version: 1,
  planId: null,
  phase: null,
  editedByUser: false,
  state: 'planned',
  notMatchableReason: null,
  match: null,
  planned: planned(),
  segments: [],
  createdAt: stamp,
  updatedAt: stamp,
  matchState: 'none',
  dissolvedReason: null,
  adherence: null,
  ...overrides,
});

const dashboard = (overrides: Record<string, unknown> = {}) => ({
  today: '2026-12-16',
  week: { from: '2026-12-14', to: '2026-12-20' },
  analytics: { available: true, reason: null },
  entries: [
    entry(1, { title: 'Corsa lenta', state: 'matched', matchState: 'automatic', match: { state: 'automatic', score: 0.95, activityId: id(1) }, adherence: { volume: { durationRatio: 0.97, distanceRatio: 0.98 } } }),
    entry(2, { title: 'Ripetute', day: '2026-12-15', state: 'missed' }),
    entry(3, { title: 'Fondo lungo con un titolo piuttosto lungo per provare il ritorno a capo a 375 pixel', day: '2026-12-19' }),
    entry(4, { title: 'Brick di prova', sport: 'multisport', day: '2026-12-18', state: 'notMatchable', matchState: 'notMatchable', notMatchableReason: 'multisport' }),
  ],
  plannedLoad: { entryCount: 4, week: planned({ durationSeconds: 18000, distanceMeters: 50000, loadTss: 250 }), days: [] },
  performedLoad: { tss: 123.4, movingSeconds: 14400, distanceMeters: 42000, activityCount: 3 },
  performedLoadUnavailableReason: null,
  adherence: { matchedEntryCount: 1, volume: { durationRatio: 0.97, distanceRatio: 0.98 }, load: { performedTss: 123.4, plannedTss: 250, ratio: 0.4936 }, loadUnavailableReason: null },
  upcoming: [{ entryId: id(503), day: '2026-12-19', title: 'Fondo lungo con un titolo piuttosto lungo per provare il ritorno a capo a 375 pixel', sport: 'run', state: 'planned', planned: planned({ durationSeconds: 5400 }) }],
  activePlan: { id: id(901), name: 'Mezza di primavera', goalName: 'Mezza di prova', goalDate: '2027-01-24', startDate: '2026-12-14', endDate: '2027-01-17', weekNumber: 1, totalWeeks: 5, currentPhase: 'base', version: 3 },
  ...overrides,
});

function loadCurve(from: string, to: string) {
  const days: { day: string; load: number; ctl: number; atl: number; tsb: number }[] = [];
  for (let ms = Date.parse(`${from}T00:00:00Z`), index = 0; ms <= Date.parse(`${to}T00:00:00Z`); ms += 86_400_000, index += 1) {
    days.push({ day: new Date(ms).toISOString().slice(0, 10), load: index % 3 === 1 ? 60 : 0, ctl: 10 + index / 10, atl: 12 + index / 8, tsb: -2 });
  }
  return { from, to, sport: null, method: 'ctl-atl-ema-1-over-n', ctlDays: 42, atlDays: 7, seriesStart: from, days, algorithmVersion: 1, recomputing: false };
}

interface DashboardOptions {
  dashboard?: unknown;
  /** Risposta a `GET /load` di analytics (di predefinito una curva sintetica). */
  load?: (route: Route, from: string, to: string) => Promise<void> | void;
  failDashboard?: boolean;
}

async function mockDashboard(page: Page, options: DashboardOptions = {}) {
  await page.clock.setFixedTime(NOW);
  const requests: { path: string; search: string }[] = [];
  await page.route(
    (url) => url.pathname.startsWith('/api/'),
    async (route) => {
      const url = new URL(route.request().url());
      if (url.pathname === SESSION_PATH) return fulfillSession(route);
      requests.push({ path: url.pathname, search: url.search });
      if (url.pathname === '/api/training-plan/dashboard') return options.failDashboard ? problem(route, 'internal-error', 500) : json(route, options.dashboard ?? dashboard());
      if (url.pathname === '/api/training-plan/plans') return json(route, { items: [], limit: 50 });
      if (url.pathname === '/api/analytics/load') {
        const from = url.searchParams.get('from') ?? '';
        const to = url.searchParams.get('to') ?? '';
        return options.load ? options.load(route, from, to) : json(route, loadCurve(from, to));
      }
      if (url.pathname === '/api/analytics/status') return json(route, { state: 'idle', openJobs: 0, algorithmVersion: 1 });
      return problem(route, 'not-found', 404);
    },
  );
  return { requests };
}

test.describe('Dashboard (italiano)', () => {
  test.use({ storageState: italianLight });

  test('AC-026: settimana con stato e aderenza, prossimi, carico, curva fino a oggi, piano attivo e limiti; nessuno scorrimento orizzontale', async ({ page }) => {
    const { requests } = await mockDashboard(page);
    await page.goto('/dashboard');
    await expect(page.getByRole('heading', { level: 1, name: 'Dashboard' })).toBeVisible();

    const week = page.getByRole('region', { name: 'Settimana corrente' });
    await expect(week.getByRole('list', { name: 'Allenamenti della settimana' }).getByRole('listitem')).toHaveCount(4);
    await expect(week).toContainText('Svolto, abbinato automaticamente');
    await expect(week).toContainText(/Aderenza di volume: durata 97\s?%, distanza 98\s?%/);
    await expect(week).toContainText('Non svolto');
    await expect(week).toContainText('Non abbinabile (multisport)');

    await expect(page.getByRole('region', { name: 'Prossimi allenamenti' })).toContainText('Pianificato');

    const load = page.getByRole('region', { name: 'Carico della settimana' });
    await expect(load).toContainText(/123,4 TSS in 3 attività/);
    await expect(load).toContainText(/rapporto 49\s?%/);
    await expect(load).toContainText('Non è una percentuale di aderenza');

    const curve = page.getByRole('region', { name: 'Curva di forma (CTL, ATL, TSB)' });
    await expect(curve.getByRole('img', { name: /^Curva di forma dal/ })).toBeVisible();
    await curve.getByRole('button', { name: 'Mostra la tabella dei valori' }).click();
    await expect(curve.getByRole('table', { name: 'Valori della curva di forma' })).toBeVisible();
    // Solo il passato: la curva si chiede fino a oggi (UTC), mai oltre.
    const loads = requests.filter((request) => request.path === '/api/analytics/load');
    expect(loads).toHaveLength(1);
    expect(new URLSearchParams(loads[0]?.search).get('to')).toBe('2026-12-16');

    await expect(page.getByRole('region', { name: 'Piano attivo' })).toContainText('Settimana 1 di 5');
    const limits = page.getByRole('region', { name: 'Limiti da conoscere' });
    await expect(limits.getByRole('listitem')).toHaveCount(4);
    await expect(limits).toContainText('UTC');
    await expect(limits).toContainText('multisport');
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });

  test('da tastiera: il collegamento «Apri i piani» si raggiunge con Tab e porta ai piani', async ({ page }) => {
    await mockDashboard(page);
    await page.goto('/dashboard');
    const link = page.getByRole('region', { name: 'Piano attivo' }).getByRole('link', { name: 'Apri i piani' });
    await expect(link).toBeVisible();
    await link.focus();
    await expect(link).toBeFocused();
    await page.keyboard.press('Enter');
    await expect(page).toHaveURL(/\/piani$/);
  });

  test('analytics non risponde: il carico svolto manca e lo dice con il motivo, la curva ha il suo errore e il resto resta', async ({ page }) => {
    await mockDashboard(page, {
      dashboard: dashboard({
        analytics: { available: false, reason: 'timeout' },
        performedLoad: null,
        performedLoadUnavailableReason: 'timeout',
        adherence: { matchedEntryCount: 1, volume: { durationRatio: 0.97, distanceRatio: 0.98 }, load: null, loadUnavailableReason: 'timeout' },
      }),
      load: (route) => problem(route, 'internal-error', 500),
    });
    await page.goto('/dashboard');
    const load = page.getByRole('region', { name: 'Carico della settimana' });
    await expect(load).toContainText('Il carico svolto non è disponibile in questo momento: il servizio di analisi non ha risposto in tempo.');
    await expect(load).toContainText('Rapporto non calcolabile');
    await expect(page.getByRole('region', { name: 'Curva di forma (CTL, ATL, TSB)' }).getByRole('alert')).toBeVisible();
    await expect(page.getByRole('region', { name: 'Settimana corrente' }).getByRole('listitem')).toHaveCount(4);
    await expect(page.getByText('TITOLO-DEL-SERVER')).toHaveCount(0);
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });

  test('errore del servizio: avviso con «Riprova», senza testo del server, e il secondo tentativo riesce', async ({ page }) => {
    let calls = 0;
    await mockDashboard(page);
    await page.route('**/api/training-plan/dashboard', (route) => {
      calls += 1;
      return calls === 1 ? problem(route, 'internal-error', 500) : json(route, dashboard());
    });
    await page.goto('/dashboard');
    const alert = page.getByRole('alert', { name: 'Dashboard non disponibile' });
    await expect(alert).toBeVisible();
    await expect(page.getByText('TITOLO-DEL-SERVER')).toHaveCount(0);
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
    await alert.getByRole('button', { name: 'Riprova' }).click();
    await expect(page.getByRole('region', { name: 'Settimana corrente' })).toBeVisible();
  });

  test('senza voci, prossimi e piano mostra gli stati vuoti', async ({ page }) => {
    await mockDashboard(page, {
      dashboard: dashboard({
        entries: [],
        plannedLoad: { entryCount: 0, week: planned({ durationSeconds: 0, distanceMeters: 0, loadTss: 0 }), days: [] },
        performedLoad: { tss: 0, movingSeconds: 0, distanceMeters: 0, activityCount: 0 },
        adherence: { matchedEntryCount: 0, volume: { durationRatio: null, distanceRatio: null }, load: { performedTss: 0, plannedTss: 0, ratio: null }, loadUnavailableReason: null },
        upcoming: [],
        activePlan: null,
      }),
    });
    await page.goto('/dashboard');
    await expect(page.getByText('Nessun allenamento pianificato questa settimana.')).toBeVisible();
    await expect(page.getByText('Nessun allenamento da svolgere nei prossimi 90 giorni.')).toBeVisible();
    await expect(page.getByText(/Nessun piano attivo oggi/)).toBeVisible();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });
});

test.describe('Dashboard (inglese)', () => {
  test.use({ storageState: englishLight });

  test('titoli, stati e note in inglese, senza scorrimento orizzontale', async ({ page }) => {
    await mockDashboard(page);
    await page.goto('/dashboard');
    await expect(page.getByRole('region', { name: 'Current week' })).toContainText('Completed, matched automatically');
    for (const name of ['Upcoming workouts', 'Weekly load', 'Fitness curve (CTL, ATL, TSB)', 'Active plan', 'Limits to be aware of']) {
      await expect(page.getByRole('region', { name })).toBeVisible();
    }
    await expect(page.getByRole('region', { name: 'Weekly load' })).toContainText('This is not an adherence percentage');
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });
});

// ------------------------------------------------------------------ Dettaglio attività: «Allenamento abbinato»

const ACTIVITY = id(7);
const A = id(501);
const B = id(502);
const detail = {
  id: ACTIVITY,
  externalId: 'a'.repeat(64),
  sport: 'run',
  startTime: '2026-12-14T07:30:00+00:00',
  distanceMeters: 9800,
  elapsedSeconds: 3700,
  movingSeconds: 3500,
  elevationGainMeters: 40,
  source: 'file',
  summary: { avgHeartRate: 150, maxHeartRate: 175, avgPowerWatts: null, avgCadence: 84 },
  laps: [],
  segments: [],
  stream: { timeOffsetSeconds: [0, 3700], latitude: null, longitude: null, altitudeMeters: null, heartRate: null, powerWatts: null, cadence: null, speedMetersPerSecond: null },
};

interface MatchOptions {
  /** Esito del primo PUT (per provare 409 e 422); poi il comportamento normale. */
  firstPut?: (route: Route) => Promise<void> | void;
  initial?: 'automatic' | 'manual' | 'none';
}

async function mockMatch(page: Page, options: MatchOptions = {}) {
  await page.clock.setFixedTime(NOW);
  const state = {
    versions: new Map<string, number>([[A, 3], [B, 1]]),
    /** Voce abbinata all'attività (se c'è) e stato. */
    current: options.initial === 'none' ? null : ({ entryId: A, state: options.initial ?? 'automatic' } as { entryId: string; state: string } | null),
    dissolved: new Map<string, string>(),
    puts: [] as { entryId: string; ifMatch: string | null }[],
  };
  let firstPut = options.firstPut;
  const titles: Record<string, string> = { [A]: 'Corsa lenta', [B]: 'Corsa alternativa' };
  const days: Record<string, string> = { [A]: '2026-12-14', [B]: '2026-12-15' };
  const candidates = () =>
    [A, B].map((entryId) => ({
      entryId,
      day: days[entryId],
      title: titles[entryId],
      sport: 'run',
      version: state.versions.get(entryId),
      score: entryId === A ? 0.97 : null,
      matchState: state.current?.entryId === entryId ? state.current.state : 'none',
      isCurrent: state.current?.entryId === entryId,
    }));
  const entryMatch = (entryId: string) => {
    const active = state.current?.entryId === entryId ? state.current : null;
    const dissolvedReason = state.dissolved.get(entryId) ?? null;
    return {
      entryId,
      version: state.versions.get(entryId),
      state: active ? active.state : dissolvedReason ? 'dissolved' : 'none',
      notMatchableReason: null,
      dissolvedReason: active ? null : dissolvedReason,
      activityId: active || dissolvedReason ? ACTIVITY : null,
      explanation: active
        ? active.state === 'automatic'
          ? { rule: 'auto-same-day-tolerance', score: 0.97, durationTolerance: 0.3, distanceTolerance: 0.3, windowDays: 0, criterion: 'duration' }
          : { rule: 'athlete-choice', score: null, durationTolerance: 0.3, distanceTolerance: 0.3, windowDays: 3, criterion: null }
        : { rule: dissolvedReason ?? 'no-match', score: null, durationTolerance: 0.3, distanceTolerance: 0.3, windowDays: 3, criterion: null },
      adherence: active ? { volume: { durationRatio: 0.97, distanceRatio: 0.98 }, load: { performedTss: 50, plannedTss: 55, ratio: 0.909 }, loadUnavailableReason: null } : null,
    };
  };

  await page.route(
    (url) => url.pathname.startsWith('/api/'),
    async (route) => {
      const request = route.request();
      const url = new URL(request.url());
      const path = url.pathname;
      if (path === SESSION_PATH) return fulfillSession(route);
      if (path === `/api/activities/${ACTIVITY}`) return json(route, detail);
      if (path.startsWith('/api/analytics/')) return problem(route, 'activity-not-found', 404);
      if (path === `/api/training-plan/activities/${ACTIVITY}/match`) {
        return json(route, {
          activityId: ACTIVITY,
          day: '2026-12-14',
          sport: 'run',
          match: state.current ? { entryId: state.current.entryId, state: state.current.state, score: state.current.state === 'automatic' ? 0.97 : null, version: state.versions.get(state.current.entryId) } : null,
          candidates: candidates(),
        });
      }
      const match = /^\/api\/training-plan\/calendar\/entries\/([^/]+)\/match$/.exec(path);
      if (match) {
        const entryId = match[1] ?? '';
        if (request.method() === 'GET') return json(route, entryMatch(entryId));
        const ifMatch = request.headers()['if-match'] ?? null;
        if (request.method() === 'PUT') {
          state.puts.push({ entryId, ifMatch });
          if (firstPut) {
            const handler = firstPut;
            firstPut = undefined;
            return handler(route);
          }
          if (ifMatch !== `"${state.versions.get(entryId)}"`) return problem(route, 'version-conflict', 409);
          const previous = state.current;
          if (previous && previous.entryId === entryId && previous.state === 'automatic') {
            state.current = { entryId, state: 'manual' };
            state.versions.set(entryId, (state.versions.get(entryId) ?? 0) + 1);
          } else {
            if (previous) {
              state.dissolved.set(previous.entryId, 'manual-replaced');
              state.versions.set(previous.entryId, (state.versions.get(previous.entryId) ?? 0) + 1);
            }
            state.current = { entryId, state: 'manual' };
            state.versions.set(entryId, (state.versions.get(entryId) ?? 0) + 1);
          }
          return json(route, entryMatch(entryId));
        }
        if (request.method() === 'DELETE') {
          if (ifMatch !== `"${state.versions.get(entryId)}"`) return problem(route, 'version-conflict', 409);
          if (state.current?.entryId !== entryId) return problem(route, 'no-active-match', 409);
          state.current = null;
          state.dissolved.set(entryId, 'athlete-dissolved');
          state.versions.set(entryId, (state.versions.get(entryId) ?? 0) + 1);
          return json(route, entryMatch(entryId));
        }
      }
      return problem(route, 'not-found', 404);
    },
  );
  return state;
}

test.describe('abbinamento nel dettaglio attività (italiano)', () => {
  test.use({ storageState: italianLight });

  test('AC-027: da tastiera si cambia l\'abbinamento su un altro allenamento dello stesso sport: nuovo stato «a mano», il precedente non è più svolto', async ({ page }) => {
    const state = await mockMatch(page);
    await page.goto(`/activities/${ACTIVITY}`);
    // Al primo accesso il server di sviluppo compila a freddo i chunk lazy: si aspetta la sezione con un margine ampio, poi i controlli restano a 5 s.
    await page.getByRole('region', { name: /^(Allenamento abbinato|Matched workout)$/ }).waitFor({ timeout: 30_000 });
    const section = page.getByRole('region', { name: 'Allenamento abbinato' });
    await expect(section.getByText('Corsa lenta')).toBeVisible();
    await expect(section).toContainText('Svolto, abbinato automaticamente');
    await expect(section).toContainText(/la durata differisce meno del 30\s?% da quella pianificata/);
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);

    const change = section.getByRole('button', { name: 'Cambia allenamento' });
    await change.focus();
    await page.keyboard.press('Enter');
    const choice = section.getByRole('radio', { name: /Corsa alternativa/ });
    await expect(choice).toBeFocused();
    await page.keyboard.press('Space');
    await expect(choice).toBeChecked();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
    await page.keyboard.press('Tab');
    await expect(section.getByRole('button', { name: 'Abbina a questo allenamento' })).toBeFocused();
    await page.keyboard.press('Enter');

    const notice = section.getByText(/Abbinamento aggiornato: ora è «Corsa alternativa» \(a mano\)\. L'allenamento «Corsa lenta» non risulta più svolto\./);
    await expect(notice).toBeVisible();
    await expect(notice).toBeFocused();
    await expect(section).toContainText('Svolto, abbinato a mano');
    await expect(section).toContainText('Abbinato da te');
    expect(state.puts).toEqual([{ entryId: B, ifMatch: '"1"' }]);
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });

  test('Conferma e poi Sciogli (con conferma) con If-Match; alla fine nessun abbinamento', async ({ page }) => {
    const state = await mockMatch(page);
    await page.goto(`/activities/${ACTIVITY}`);
    // Al primo accesso il server di sviluppo compila a freddo i chunk lazy: si aspetta la sezione con un margine ampio, poi i controlli restano a 5 s.
    await page.getByRole('region', { name: /^(Allenamento abbinato|Matched workout)$/ }).waitFor({ timeout: 30_000 });
    const section = page.getByRole('region', { name: 'Allenamento abbinato' });
    await section.getByRole('button', { name: "Conferma l'abbinamento" }).click();
    await expect(section.getByText('Abbinamento confermato: da ora è un abbinamento a mano.')).toBeFocused();
    expect(state.puts).toEqual([{ entryId: A, ifMatch: '"3"' }]);
    await section.getByRole('button', { name: "Sciogli l'abbinamento" }).click();
    await expect(section.getByRole('button', { name: 'Annulla' })).toBeFocused();
    await section.getByRole('button', { name: 'Sì, sciogli' }).click();
    await expect(section.getByText(/Abbinamento sciolto\. L'allenamento «Corsa lenta» non risulta più svolto/)).toBeVisible();
    await expect(section.getByText('Nessun allenamento abbinato a questa attività.')).toBeVisible();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });

  test('409: il messaggio dice che le modifiche non salvate sono scartate, i dati si ricaricano e si può riprovare', async ({ page }) => {
    await mockMatch(page, { firstPut: (route) => problem(route, 'version-conflict', 409) });
    await page.goto(`/activities/${ACTIVITY}`);
    // Al primo accesso il server di sviluppo compila a freddo i chunk lazy: si aspetta la sezione con un margine ampio, poi i controlli restano a 5 s.
    await page.getByRole('region', { name: /^(Allenamento abbinato|Matched workout)$/ }).waitFor({ timeout: 30_000 });
    const section = page.getByRole('region', { name: 'Allenamento abbinato' });
    await section.getByRole('button', { name: "Conferma l'abbinamento" }).click();
    await expect(section.getByRole('alert')).toContainText('le modifiche non salvate sono state scartate');
    await expect(page.getByText('TITOLO-DEL-SERVER')).toHaveCount(0);
    await section.getByRole('button', { name: "Conferma l'abbinamento" }).click();
    await expect(section.getByText('Abbinamento confermato: da ora è un abbinamento a mano.')).toBeVisible();
  });

  test('422: il motivo è in parole dentro la scelta e il resto del dettaglio resta', async ({ page }) => {
    await mockMatch(page, { firstPut: (route) => problem(route, 'activity-not-candidate', 422, { reason: 'outside-window' }) });
    await page.goto(`/activities/${ACTIVITY}`);
    // Al primo accesso il server di sviluppo compila a freddo i chunk lazy: si aspetta la sezione con un margine ampio, poi i controlli restano a 5 s.
    await page.getByRole('region', { name: /^(Allenamento abbinato|Matched workout)$/ }).waitFor({ timeout: 30_000 });
    const section = page.getByRole('region', { name: 'Allenamento abbinato' });
    await section.getByRole('button', { name: 'Cambia allenamento' }).click();
    await section.getByRole('radio', { name: /Corsa alternativa/ }).check();
    await section.getByRole('button', { name: 'Abbina a questo allenamento' }).click();
    await expect(section.getByRole('alert')).toContainText("Non si può abbinare: l'attività è a più di 3 giorni UTC dall'allenamento.");
    await expect(page.getByText('outside-window')).toHaveCount(0);
    await expect(page.getByRole('heading', { level: 1, name: 'Corsa' })).toBeVisible();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });

  test('senza abbinamento si può abbinare un allenamento a mano', async ({ page }) => {
    await mockMatch(page, { initial: 'none' });
    await page.goto(`/activities/${ACTIVITY}`);
    // Al primo accesso il server di sviluppo compila a freddo i chunk lazy: si aspetta la sezione con un margine ampio, poi i controlli restano a 5 s.
    await page.getByRole('region', { name: /^(Allenamento abbinato|Matched workout)$/ }).waitFor({ timeout: 30_000 });
    const section = page.getByRole('region', { name: 'Allenamento abbinato' });
    await expect(section.getByText('Nessun allenamento abbinato a questa attività.')).toBeVisible();
    await section.getByRole('button', { name: 'Abbina un allenamento' }).click();
    await section.getByRole('radio', { name: /Corsa lenta/ }).check();
    await section.getByRole('button', { name: 'Abbina a questo allenamento' }).click();
    await expect(section.getByText(/Abbinamento creato: «Corsa lenta» \(a mano\)\./)).toBeVisible();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });
});

test.describe('abbinamento nel dettaglio attività (inglese)', () => {
  test.use({ storageState: englishLight });

  test('titoli, spiegazione e azioni in inglese', async ({ page }) => {
    await mockMatch(page);
    await page.goto(`/activities/${ACTIVITY}`);
    // Al primo accesso il server di sviluppo compila a freddo i chunk lazy: si aspetta la sezione con un margine ampio, poi i controlli restano a 5 s.
    await page.getByRole('region', { name: /^(Allenamento abbinato|Matched workout)$/ }).waitFor({ timeout: 30_000 });
    const section = page.getByRole('region', { name: 'Matched workout' });
    await expect(section).toContainText('Completed, matched automatically');
    await expect(section.getByRole('button', { name: 'Confirm the match' })).toBeVisible();
    await expect(section.getByRole('button', { name: 'Change workout' })).toBeVisible();
    await expect(section.getByRole('button', { name: 'Dissolve the match' })).toBeVisible();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });
});
