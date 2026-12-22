import { expect, test, type Page, type Route } from '@playwright/test';
import { fulfillSession, horizontalOverflow, italianLight, SESSION_PATH } from './support';

// Percorso completo della feature training-plan (T25): libreria -> calendario (con modifica degli step, REQ-010, e totali per giorno,
// REQ-034) -> piano (bozza, salvataggio, applicazione) -> Dashboard, con TUTTE le API simulate da un unico stato in memoria
// (`page.route`): nessun servizio reale. Gira a 375 px e a 1280 px (progetti di `playwright.config.ts`); le schermate principali si
// ripetono in inglese. «Adesso» è mercoledì 2026-12-16 (UTC). Valori sintetici e fissi.

const englishLight = {
  cookies: [],
  origins: [{ origin: 'http://localhost:5173', localStorage: [{ name: 'metrica.language', value: 'en' }, { name: 'metrica.theme', value: 'light' }] }],
};

const NOW = new Date('2026-12-16T10:00:00Z');
const TODAY = '2026-12-16';
const MS = 86_400_000;
const stamp = '2026-12-01T10:00:00+00:00';
const id = (n: number) => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;
const dayMs = (day: string) => Date.parse(`${day}T00:00:00Z`);
const dayOf = (ms: number) => new Date(ms).toISOString().slice(0, 10);
const monday = (day: string) => dayOf(dayMs(day) - ((new Date(dayMs(day)).getUTCDay() + 6) % 7) * MS);

interface Node {
  type: string;
  kind: string;
  duration: { kind: string; value?: number };
}
interface Doc {
  schemaVersion: number;
  sport: string;
  nodes: Node[];
}
interface Template {
  id: string;
  name: string;
  sport: string;
  description: string | null;
  version: number;
  document: Doc;
}
interface Entry {
  id: string;
  day: string;
  sport: string;
  title: string;
  version: number;
  document: Doc;
  editedByUser: boolean;
}
interface Micro {
  targetHours: number;
  isRecovery: boolean;
  workouts: unknown[];
}
interface PlanDoc {
  schemaVersion: number;
  sport: string;
  goal?: { name: string; date: string; raceType: string };
  startDate?: string;
  mesocycles: { phase: string; taperDays?: number; taperReductionPercent?: number; microcycles: Micro[] }[];
}
interface Plan {
  id: string;
  name: string;
  sport: string;
  version: number;
  document: PlanDoc;
}

const week = (hours: number): Micro => ({ targetHours: hours, isRecovery: false, workouts: [] });
const DRAFT_DOC: PlanDoc = {
  schemaVersion: 1,
  sport: 'run',
  goal: { name: 'Mezza di prova', date: '2027-01-03', raceType: 'half-marathon' },
  mesocycles: [
    { phase: 'base', microcycles: [week(4), week(5)] },
    { phase: 'taper', taperDays: 7, taperReductionPercent: 50, microcycles: [week(3)] },
  ],
};
const weeksOf = (doc: PlanDoc) => doc.mesocycles.flatMap((meso) => meso.microcycles.map((micro) => ({ meso, micro })));
const seconds = (doc: Doc) => doc.nodes.reduce((sum, node) => sum + (node.duration.kind === 'time' ? (node.duration.value ?? 0) : 0), 0);
const isPartial = (doc: Doc) => doc.nodes.some((node) => node.duration.kind !== 'time');

const json = (route: Route, body: unknown, status = 200, headers: Record<string, string> = {}) =>
  route.fulfill({ status, contentType: 'application/json', headers, body: JSON.stringify(body) });
const problem = (route: Route, code: string, status: number) =>
  route.fulfill({
    status,
    contentType: 'application/problem+json',
    body: JSON.stringify({ type: `urn:metrica:problem:${code}`, title: 'TITOLO-DEL-SERVER', status, detail: 'DETTAGLIO-DEL-SERVER' }),
  });

interface Seed {
  templates?: Template[];
  entries?: Entry[];
  plans?: Plan[];
}

async function mockAll(page: Page, seed: Seed = {}) {
  await page.clock.setFixedTime(NOW);
  const templates = new Map((seed.templates ?? []).map((t) => [t.id, t]));
  const entries = new Map((seed.entries ?? []).map((e) => [e.id, e]));
  const plans = new Map((seed.plans ?? []).map((p) => [p.id, p]));
  const requests: { method: string; path: string; ifMatch: string | null; body: unknown }[] = [];
  let nextId = 700;

  const planned = (list: Entry[]) => ({
    durationSeconds: list.reduce((sum, e) => sum + seconds(e.document), 0),
    durationPartial: list.some((e) => isPartial(e.document)),
    distanceMeters: null,
    distancePartial: true,
    loadTss: list.length * 55,
    loadPartial: false,
  });
  const item = (e: Entry) => ({
    id: e.id,
    day: e.day,
    sport: e.sport,
    title: e.title,
    version: e.version,
    planId: null,
    phase: null,
    editedByUser: e.editedByUser,
    state: 'planned',
    notMatchableReason: null,
    match: null,
    planned: planned([e]),
    segments: [],
    createdAt: stamp,
    updatedAt: stamp,
    matchState: 'none',
    dissolvedReason: null,
    adherence: null,
  });
  const full = (e: Entry) => ({ ...item(e), schemaVersion: 1, document: e.document });
  const templateSummary = (t: Template) => ({
    id: t.id,
    name: t.name,
    sport: t.sport,
    description: t.description,
    schemaVersion: 1,
    version: t.version,
    createdAt: stamp,
    updatedAt: stamp,
    durationSeconds: seconds(t.document),
    durationPartial: isPartial(t.document),
    distanceMeters: null,
    distancePartial: true,
  });
  const resolvedTotals = (doc: Doc) => ({
    segments: [],
    totals: {
      durationSeconds: seconds(doc),
      durationPartial: isPartial(doc),
      durationPartialReasons: [],
      distanceMeters: null,
      distancePartial: true,
      distancePartialReasons: [],
      loadTss: 55,
      loadPartial: false,
      loadPartialReasons: [],
      loadMethods: ['pace-run-rtss'],
      loadMethodNote: 'x',
    },
  });
  const planSummary = (p: Plan) => ({
    id: p.id,
    name: p.name,
    sport: p.sport,
    goalName: p.document.goal?.name ?? null,
    goalDate: p.document.goal?.date ?? null,
    startDate: p.document.startDate ?? null,
    weeks: weeksOf(p.document).length,
    version: p.version,
    createdAt: stamp,
    updatedAt: stamp,
  });
  const comparison = (p: Plan) => {
    const start = p.document.startDate ?? TODAY;
    const rows = weeksOf(p.document);
    return {
      planId: p.id,
      startDate: start,
      endDate: dayOf(dayMs(start) + rows.length * 7 * MS - MS),
      today: TODAY,
      analytics: { available: true, reason: null },
      weeks: rows.map((row, index) => {
        const from = dayOf(dayMs(start) + index * 7 * MS);
        const to = dayOf(dayMs(from) + 6 * MS);
        const state = to < TODAY ? 'past' : from > TODAY ? 'future' : 'current';
        const target = row.micro.targetHours;
        return {
          weekIndex: index,
          start: from,
          end: to,
          state,
          isPartial: state === 'current',
          phase: row.meso.phase,
          isRecovery: false,
          plannedTargetTss: null,
          plannedTargetHours: target,
          plannedEntryCount: 0,
          plannedEntriesTss: null,
          plannedEntriesHours: null,
          plannedEntriesTssPartial: false,
          plannedEntriesHoursPartial: false,
          plannedTss: null,
          plannedTssSource: null,
          plannedHours: target,
          plannedHoursSource: 'target',
          performedTss: null,
          performedHours: state === 'future' ? null : target * 0.5,
          tssDeviation: null,
          tssDeviationPercent: null,
          hoursDeviation: null,
          hoursDeviationPercent: null,
          tssAdherence: null,
          hoursAdherence: state === 'future' ? null : 0.5,
        };
      }),
    };
  };
  const dashboard = () => {
    const all = [...entries.values()].sort((a, b) => a.day.localeCompare(b.day));
    const inWeek = all.filter((e) => e.day >= '2026-12-14' && e.day <= '2026-12-20');
    const active = [...plans.values()].find((p) => p.document.startDate && p.document.startDate <= TODAY);
    const rows = active ? weeksOf(active.document).length : 0;
    return {
      today: TODAY,
      week: { from: '2026-12-14', to: '2026-12-20' },
      analytics: { available: true, reason: null },
      entries: inWeek.map(item),
      plannedLoad: { entryCount: inWeek.length, week: planned(inWeek), days: [] },
      performedLoad: { tss: 0, movingSeconds: 0, distanceMeters: 0, activityCount: 0 },
      performedLoadUnavailableReason: null,
      adherence: { matchedEntryCount: 0, volume: { durationRatio: null, distanceRatio: null }, load: null, loadUnavailableReason: null },
      upcoming: all
        .filter((e) => e.day > TODAY)
        .slice(0, 5)
        .map((e) => ({ entryId: e.id, day: e.day, title: e.title, sport: e.sport, state: 'planned', planned: planned([e]) })),
      activePlan: active
        ? {
            id: active.id,
            name: active.name,
            goalName: active.document.goal?.name ?? null,
            goalDate: active.document.goal?.date ?? null,
            startDate: active.document.startDate ?? TODAY,
            endDate: dayOf(dayMs(active.document.startDate ?? TODAY) + rows * 7 * MS - MS),
            weekNumber: 1,
            totalWeeks: rows,
            currentPhase: 'base',
            version: active.version,
          }
        : null,
    };
  };

  await page.route(
    (url) => url.pathname.startsWith('/api/'),
    async (route) => {
      const request = route.request();
      const url = new URL(request.url());
      if (url.pathname === SESSION_PATH) return fulfillSession(route);
      if (url.pathname === '/api/analytics/load') {
        const from = url.searchParams.get('from') ?? '';
        const to = url.searchParams.get('to') ?? '';
        const days: unknown[] = [];
        for (let ms = dayMs(from); ms <= dayMs(to); ms += MS) days.push({ day: dayOf(ms), load: 0, ctl: 10, atl: 12, tsb: -2 });
        return json(route, { from, to, sport: null, method: 'ctl-atl-ema-1-over-n', ctlDays: 42, atlDays: 7, seriesStart: from, days, algorithmVersion: 1, recomputing: false });
      }
      if (url.pathname === '/api/analytics/status') return json(route, { state: 'idle', openJobs: 0, algorithmVersion: 1 });
      const path = url.pathname.replace('/api/training-plan', '');
      const method = request.method();
      const body: unknown = request.postData() ? JSON.parse(request.postData() ?? 'null') : undefined;
      requests.push({ method, path, ifMatch: request.headers()['if-match'] ?? null, body });

      if (method === 'GET' && path === '/dashboard') return json(route, dashboard());

      // Libreria
      if (method === 'GET' && path === '/templates') return json(route, { items: [...templates.values()].map(templateSummary), limit: 500 });
      if (method === 'POST' && path === '/templates') {
        const created: Template = { id: id(++nextId), version: 1, ...(body as Omit<Template, 'id' | 'version'>) };
        templates.set(created.id, created);
        return json(route, { ...templateSummary(created), document: created.document }, 201, { ETag: '"1"' });
      }
      const tpl = /^\/templates\/([^/]+)$/.exec(path);
      if (tpl && method === 'GET') {
        const current = templates.get(tpl[1] ?? '');
        if (!current) return problem(route, 'template-not-found', 404);
        return json(route, { ...templateSummary(current), document: current.document, analytics: { available: true, reason: null }, resolved: resolvedTotals(current.document) }, 200, { ETag: `"${current.version}"` });
      }

      // Calendario
      if (method === 'GET' && path === '/calendar') {
        const from = url.searchParams.get('from') ?? '';
        const to = url.searchParams.get('to') ?? '';
        const inRange = [...entries.values()].filter((e) => e.day >= from && e.day <= to).sort((a, b) => a.day.localeCompare(b.day) || a.id.localeCompare(b.id));
        const group = (key: (e: Entry) => string) => {
          const map = new Map<string, Entry[]>();
          for (const e of inRange) map.set(key(e), [...(map.get(key(e)) ?? []), e]);
          return [...map.entries()].sort(([a], [b]) => a.localeCompare(b));
        };
        return json(route, {
          from,
          to,
          today: TODAY,
          analytics: { available: true, reason: null },
          entries: inRange.map(item),
          days: group((e) => e.day).map(([day, list]) => ({ day, entryCount: list.length, planned: planned(list) })),
          weeks: group((e) => monday(e.day)).map(([start, list]) => ({ start, end: dayOf(dayMs(start) + 6 * MS), entryCount: list.length, planned: planned(list) })),
        });
      }
      if (method === 'POST' && path === '/calendar/entries') {
        const asked = body as { day: string; templateId: string };
        const source = templates.get(asked.templateId);
        if (!source) return problem(route, 'template-not-found', 404);
        const created: Entry = { id: id(++nextId), day: asked.day, sport: source.sport, title: source.name, version: 1, document: source.document, editedByUser: false };
        entries.set(created.id, created);
        return json(route, full(created), 201, { ETag: '"1"' });
      }
      const ent = /^\/calendar\/entries\/([^/]+)$/.exec(path);
      if (ent) {
        const current = entries.get(ent[1] ?? '');
        if (!current) return problem(route, 'entry-not-found', 404);
        if (method === 'GET') return json(route, { ...full(current), analytics: { available: true, reason: null }, resolved: resolvedTotals(current.document) }, 200, { ETag: `"${current.version}"` });
        if (method === 'PUT') {
          if (request.headers()['if-match'] !== `"${current.version}"`) return problem(route, 'version-conflict', 409);
          const asked = body as { title: string; sport: string; document: Doc };
          const updated: Entry = { ...current, title: asked.title, sport: asked.sport, document: asked.document, version: current.version + 1, editedByUser: true };
          entries.set(updated.id, updated);
          return json(route, full(updated), 200, { ETag: `"${updated.version}"` });
        }
      }

      // Piani
      if (method === 'GET' && path === '/plans') return json(route, { items: [...plans.values()].map(planSummary), limit: 50 });
      if (method === 'POST' && path === '/plans/draft') return json(route, { plan: DRAFT_DOC, assumptions: [{ id: 'weeks-rule', text: 'Durata totale: 3 settimane (ipotesi di prova).' }], warnings: [] });
      if (method === 'POST' && path === '/plans') {
        const asked = body as { name: string; sport: string; document: PlanDoc };
        const created: Plan = { id: id(++nextId), name: asked.name, sport: asked.sport, version: 1, document: asked.document };
        plans.set(created.id, created);
        return json(route, { ...planSummary(created), schemaVersion: 1, document: created.document, warnings: [] }, 201, { ETag: '"1"' });
      }
      const pl = /^\/plans\/([^/]+)(\/apply|\/comparison)?$/.exec(path);
      if (pl) {
        const current = plans.get(pl[1] ?? '');
        if (!current) return problem(route, 'plan-not-found', 404);
        if (pl[2] === '/comparison') return current.document.startDate ? json(route, comparison(current)) : problem(route, 'plan-not-applied', 400);
        if (method === 'GET') return json(route, { ...planSummary(current), schemaVersion: 1, document: current.document, warnings: [] }, 200, { ETag: `"${current.version}"` });
        if (pl[2] === '/apply') {
          if (request.headers()['if-match'] !== `"${current.version}"`) return problem(route, 'version-conflict', 409);
          const startDate = (body as { startDate: string }).startDate;
          const applied: Plan = { ...current, document: { ...current.document, startDate }, version: current.version + 1 };
          plans.set(applied.id, applied);
          return json(route, { replaced: 0, preserved: 0, preservedEntries: [], added: 3, unchanged: 0, startDate, version: applied.version });
        }
      }
      return problem(route, 'not-found', 404);
    },
  );
  return { requests, templates, entries, plans };
}

async function expectNoHorizontalScroll(page: Page) {
  expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
}

const RUN_DOC: Doc = { schemaVersion: 1, sport: 'run', nodes: [{ type: 'step', kind: 'work', duration: { kind: 'time', value: 3600 } }] };

test.describe('percorso completo (italiano)', () => {
  test.use({ storageState: italianLight });

  test('libreria, calendario, piano e Dashboard di seguito, con le stesse voci dall\'una all\'altra', async ({ page }) => {
    const { requests } = await mockAll(page);

    // 1. Libreria: crea un template e lo pianifica per giovedì 24 dicembre.
    await page.goto('/libreria');
    await expect(page.getByText('Non hai ancora nessun template')).toBeVisible();
    await page.getByRole('button', { name: 'Nuovo template' }).click();
    await expect(page.getByRole('heading', { level: 2, name: 'Nuovo template' })).toBeFocused();
    await page.getByLabel('Nome', { exact: true }).fill('Corsa del giovedì');
    await expectNoHorizontalScroll(page);
    await page.getByRole('button', { name: 'Salva', exact: true }).click();
    await expect(page.getByText('Template creato.')).toBeVisible();
    await page.getByLabel('Giorno').fill('2026-12-24');
    await page.getByRole('button', { name: 'Pianifica', exact: true }).click();
    await expect(page.getByText('Allenamento pianificato per il 2026-12-24.')).toBeVisible();
    await expectNoHorizontalScroll(page);

    // 2. Calendario: la voce c'è, con i totali per giorno nella tabella; si modificano gli step della voce (REQ-010).
    await page.getByRole('link', { name: 'Vai al calendario' }).click();
    await expect(page.getByRole('heading', { level: 1, name: 'Calendario' })).toBeVisible();
    await page.getByRole('button', { name: 'Periodo successivo' }).click();
    const thursday = page.getByRole('region', { name: /giovedì 24 dicembre/ });
    const card = thursday.getByRole('article', { name: 'Corsa del giovedì' });
    await expect(card).toContainText('durata');
    await page.getByRole('button', { name: 'Mostra la tabella dei valori' }).click();
    const totals = page.getByRole('table', { name: 'Carico pianificato per giorno' });
    await expect(totals.getByRole('row', { name: /2026-12-24/ })).toContainText(':');
    await expectNoHorizontalScroll(page);

    await card.getByRole('button', { name: 'Modifica: Corsa del giovedì' }).click();
    const form = page.getByRole('form', { name: 'Modifica: Corsa del giovedì' });
    await expect(form.getByLabel('Titolo')).toBeVisible();
    await form.getByRole('button', { name: /^Aggiungi step/ }).first().click();
    await expectNoHorizontalScroll(page);
    await form.getByRole('button', { name: 'Salva', exact: true }).click();
    await expect(page.getByText('Allenamento salvato.')).toBeVisible();
    const put = requests.find((r) => r.method === 'PUT' && r.path.startsWith('/calendar/entries/'));
    expect(put?.ifMatch).toBe('"1"');
    expect((put?.body as { document: Doc }).document.nodes).toHaveLength(2);
    await expect(thursday.getByRole('article', { name: 'Corsa del giovedì' })).toContainText('Modificato a mano');

    // 3. Piani: bozza, salvataggio, applicazione dal lunedì 21 dicembre.
    await page.goto('/piani');
    await page.getByRole('button', { name: 'Crea da una bozza' }).click();
    await page.getByLabel('Nome della gara (facoltativo)').fill('Mezza di prova');
    await page.getByLabel('Data della gara').fill('2027-01-03');
    await page.getByLabel('Ore settimanali disponibili').fill('6');
    await page.getByRole('checkbox', { name: 'lunedì' }).check();
    await page.getByRole('button', { name: 'Genera la bozza' }).click();
    await expect(page.getByRole('heading', { level: 2, name: 'Bozza da confermare' })).toBeFocused();
    await expectNoHorizontalScroll(page);
    await page.getByRole('button', { name: 'Conferma e salva il piano' }).click();
    await expect(page.getByText('Piano creato.')).toBeVisible();
    await page.getByLabel('Data di inizio dell\'applicazione').fill('2026-12-14');
    await page.getByRole('button', { name: 'Applica al calendario' }).click();
    await expect(page.getByRole('region', { name: 'Esito dell\'applicazione' })).toBeFocused();
    await expect(page.getByRole('table', { name: 'Confronto settimanale tra carico pianificato e svolto' })).toBeVisible();
    await expectNoHorizontalScroll(page);

    // 4. Dashboard: il piano attivo e il prossimo allenamento sono quelli appena creati.
    await page.goto('/dashboard');
    await expect(page.getByRole('heading', { level: 1, name: 'Dashboard' })).toBeVisible();
    await expect(page.getByRole('region', { name: 'Piano attivo' })).toContainText('Mezza di prova');
    await expect(page.getByRole('region', { name: 'Prossimi allenamenti' })).toContainText('Corsa del giovedì');
    await expectNoHorizontalScroll(page);
  });
});

test.describe('schermate principali (inglese)', () => {
  test.use({ storageState: englishLight });

  test('libreria, calendario, piani e Dashboard in inglese, senza scorrimento orizzontale', async ({ page }) => {
    const template: Template = { id: id(1), name: 'Thursday run', sport: 'run', description: null, version: 1, document: RUN_DOC };
    const thursday: Entry = { id: id(501), day: '2026-12-17', sport: 'run', title: 'Thursday run', version: 1, document: RUN_DOC, editedByUser: false };
    const plan: Plan = { id: id(901), name: 'Half marathon', sport: 'run', version: 2, document: { ...DRAFT_DOC, startDate: '2026-12-14' } };
    await mockAll(page, { templates: [template], entries: [thursday], plans: [plan] });

    await page.goto('/libreria');
    await expect(page.getByRole('heading', { level: 1, name: 'Workout library' })).toBeVisible();
    await expect(page.getByRole('list', { name: 'Template list' }).getByRole('listitem')).toHaveCount(1);
    await expectNoHorizontalScroll(page);

    await page.goto('/calendario');
    await expect(page.getByRole('heading', { level: 1, name: 'Calendar' })).toBeVisible();
    await expect(page.getByRole('article', { name: 'Thursday run' })).toBeVisible();
    await page.getByRole('button', { name: 'Show the table of values' }).click();
    await expect(page.getByRole('table', { name: 'Planned load by day' })).toBeVisible();
    await expectNoHorizontalScroll(page);

    await page.goto('/piani');
    await expect(page.getByRole('heading', { level: 1, name: 'Training plans' })).toBeVisible();
    await expect(page.getByRole('list', { name: 'Plan list' }).getByRole('listitem')).toHaveCount(1);
    await expectNoHorizontalScroll(page);

    await page.goto('/dashboard');
    await expect(page.getByRole('heading', { level: 1, name: 'Dashboard' })).toBeVisible();
    await expect(page.getByRole('region', { name: 'Active plan' })).toContainText('Half marathon');
    await expectNoHorizontalScroll(page);
  });
});
