import { expect, test, type Page, type Route } from '@playwright/test';
import { horizontalOverflow, italianLight, mockSession } from './support';

// Calendario (T22) con l'API di `training-plan` simulata (`page.route`): nessun servizio reale. Gira a 375 px e a 1280 px (progetti di
// `playwright.config.ts`). Riproduce AC-025: si crea un template con l'editor, lo si pianifica, lo si sposta di giorno e lo si esporta
// (FIT e ICS), tutto da tastiera. «Adesso» è fissato a mercoledì 2026-12-16 (UTC). Valori sintetici.

const englishLight = {
  cookies: [],
  origins: [{ origin: 'http://localhost:5173', localStorage: [{ name: 'metrica.language', value: 'en' }, { name: 'metrica.theme', value: 'light' }] }],
};

const NOW = new Date('2026-12-16T10:00:00Z');
const id = (n: number) => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;
const stamp = '2026-12-01T10:00:00+00:00';

interface Doc {
  schemaVersion: number;
  sport: string;
  nodes: { type: string; kind: string; duration: { kind: string; value?: number } }[];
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
  partial?: boolean;
  matched?: 'automatic' | 'manual';
}

const RUN_DOC: Doc = { schemaVersion: 1, sport: 'run', nodes: [{ type: 'step', kind: 'work', duration: { kind: 'time', value: 3600 } }] };
const MS = 86_400_000;
const dayMs = (day: string) => Date.parse(`${day}T00:00:00Z`);
const dayOf = (ms: number) => new Date(ms).toISOString().slice(0, 10);
const monday = (day: string) => dayOf(dayMs(day) - ((new Date(dayMs(day)).getUTCDay() + 6) % 7) * MS);

const planned = (entries: Entry[]) => ({
  durationSeconds: entries.reduce((sum, e) => sum + (e.partial ? 2700 : 3600), 0),
  durationPartial: entries.some((e) => e.partial),
  distanceMeters: entries.length * 10000,
  distancePartial: false,
  loadTss: entries.length * 55,
  loadPartial: false,
});

interface Options {
  templates?: Template[];
  entries?: Entry[];
  /** 409 al primo spostamento o alla prima modifica. */
  conflictOnce?: boolean;
}

async function mockTrainingPlan(page: Page, options: Options = {}) {
  await page.clock.setFixedTime(NOW);
  await mockSession(page);
  const templates = new Map((options.templates ?? []).map((t) => [t.id, t]));
  const entries = new Map((options.entries ?? []).map((e) => [e.id, e]));
  const requests: { method: string; path: string; search: string; ifMatch: string | null; body: unknown }[] = [];
  let conflict = options.conflictOnce ?? false;
  let nextId = 700;
  const json = (route: Route, body: unknown, status = 200, headers: Record<string, string> = {}) =>
    route.fulfill({ status, contentType: 'application/json', headers, body: JSON.stringify(body) });
  const problem = (route: Route, code: string, status: number) =>
    route.fulfill({
      status,
      contentType: 'application/problem+json',
      body: JSON.stringify({ type: `urn:metrica:problem:${code}`, title: 'TITOLO-DEL-SERVER', status, detail: 'DETTAGLIO-DEL-SERVER' }),
    });
  const templateSummary = (t: Template) => ({
    id: t.id,
    name: t.name,
    sport: t.sport,
    description: t.description,
    schemaVersion: 1,
    version: t.version,
    createdAt: stamp,
    updatedAt: stamp,
    durationSeconds: 3600,
    durationPartial: false,
    distanceMeters: null,
    distancePartial: true,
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
    state: e.matched ? 'matched' : 'planned',
    notMatchableReason: null,
    match: e.matched ? { state: e.matched, score: 0.9, activityId: id(1) } : null,
    planned: planned([e]),
    segments: [],
    createdAt: stamp,
    updatedAt: stamp,
    matchState: e.matched ?? 'none',
    dissolvedReason: null,
    adherence: e.matched ? { volume: { durationRatio: 0.95, distanceRatio: 0.8 } } : null,
  });
  const full = (e: Entry) => ({ ...item(e), schemaVersion: 1, document: e.document });

  await page.route('**/api/training-plan/**', async (route) => {
    const request = route.request();
    const url = new URL(request.url());
    const path = url.pathname.replace('/api/training-plan', '');
    const method = request.method();
    const body: unknown = request.postData() ? JSON.parse(request.postData() ?? 'null') : undefined;
    requests.push({ method, path, search: url.search, ifMatch: request.headers()['if-match'] ?? null, body });

    if (method === 'GET' && path === '/templates') return json(route, { items: [...templates.values()].map(templateSummary), limit: 500 });
    if (method === 'POST' && path === '/templates') {
      const request_ = body as Omit<Template, 'id' | 'version'>;
      const created: Template = { id: id(++nextId), version: 1, ...request_ };
      templates.set(created.id, created);
      return json(route, { ...templateSummary(created), document: created.document }, 201, { ETag: '"1"' });
    }
    const tpl = /^\/templates\/([^/]+)(\/export\.fit)?$/.exec(path);
    if (tpl) {
      const current = templates.get(tpl[1] ?? '');
      if (!current) return problem(route, 'template-not-found', 404);
      if (tpl[2]) {
        return route.fulfill({
          status: 200,
          headers: { 'content-type': 'application/octet-stream', 'content-disposition': 'attachment; filename="allenamento.fit"' },
          body: Buffer.from([0x0e, 0x10, 0, 0]),
        });
      }
      if (method === 'GET') {
        return json(
          route,
          {
            ...templateSummary(current),
            document: current.document,
            analytics: { available: true, reason: null },
            resolved: {
              segments: [],
              totals: {
                durationSeconds: 3600,
                durationPartial: false,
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
            },
          },
          200,
          { ETag: `"${current.version}"` },
        );
      }
    }
    if (method === 'GET' && (path === '/calendar' || path === '/calendar/export.ics')) {
      const from = url.searchParams.get('from') ?? '';
      const to = url.searchParams.get('to') ?? '';
      if (path === '/calendar/export.ics') {
        return route.fulfill({
          status: 200,
          headers: { 'content-type': 'text/calendar; charset=utf-8', 'content-disposition': 'attachment; filename="metrica-calendario.ics"' },
          body: 'BEGIN:VCALENDAR\r\nVERSION:2.0\r\nEND:VCALENDAR\r\n',
        });
      }
      const inRange = [...entries.values()].filter((e) => e.day >= from && e.day <= to).sort((a, b) => a.day.localeCompare(b.day) || a.id.localeCompare(b.id));
      const group = (key: (e: Entry) => string) => {
        const map = new Map<string, Entry[]>();
        for (const e of inRange) map.set(key(e), [...(map.get(key(e)) ?? []), e]);
        return [...map.entries()].sort(([a], [b]) => a.localeCompare(b));
      };
      return json(route, {
        from,
        to,
        today: '2026-12-16',
        analytics: { available: true, reason: null },
        entries: inRange.map(item),
        days: group((e) => e.day).map(([day, list]) => ({ day, entryCount: list.length, planned: planned(list) })),
        weeks: group((e) => monday(e.day)).map(([start, list]) => ({ start, end: dayOf(dayMs(start) + 6 * MS), entryCount: list.length, planned: planned(list) })),
      });
    }
    if (method === 'POST' && path === '/calendar/entries') {
      const request_ = body as { day: string; templateId: string };
      const source = templates.get(request_.templateId);
      if (!source) return problem(route, 'template-not-found', 404);
      const created: Entry = { id: id(++nextId), day: request_.day, sport: source.sport, title: source.name, version: 1, document: source.document, editedByUser: false };
      entries.set(created.id, created);
      return json(route, full(created), 201, { ETag: '"1"' });
    }
    const ent = /^\/calendar\/entries\/([^/]+)(\/move|\/copy)?$/.exec(path);
    if (ent) {
      const current = entries.get(ent[1] ?? '');
      if (!current) return problem(route, 'entry-not-found', 404);
      if (method === 'GET') return json(route, { ...full(current), analytics: { available: true, reason: null }, resolved: { segments: [], totals: {} } }, 200, { ETag: `"${current.version}"` });
      if (conflict && method !== 'DELETE') {
        conflict = false;
        return problem(route, 'version-conflict', 409);
      }
      if (request.headers()['if-match'] !== `"${current.version}"`) return problem(route, 'version-conflict', 409);
      if (method === 'DELETE') {
        entries.delete(current.id);
        return route.fulfill({ status: 204 });
      }
      if (method === 'PUT') {
        const replacement = body as { title: string };
        const updated = { ...current, title: replacement.title, version: current.version + 1, editedByUser: true };
        entries.set(updated.id, updated);
        return json(route, full(updated), 200, { ETag: `"${updated.version}"` });
      }
      if (ent[2] === '/move') {
        const day = (body as { day: string }).day;
        if (day === current.day) return json(route, full(current), 200, { ETag: `"${current.version}"` });
        const moved = { ...current, day, version: current.version + 1, editedByUser: true };
        entries.set(moved.id, moved);
        return json(route, full(moved), 200, { ETag: `"${moved.version}"` });
      }
      if (ent[2] === '/copy') {
        const copy: Entry = { ...current, id: id(++nextId), day: (body as { day: string }).day, version: 1, editedByUser: false, matched: undefined };
        entries.set(copy.id, copy);
        return json(route, full(copy), 201, { ETag: '"1"' });
      }
    }
    return problem(route, 'not-found', 404);
  });
  return { requests, templates, entries };
}

const entry = (n: number, day: string, title: string, extra: Partial<Entry> = {}): Entry => ({
  id: id(500 + n),
  day,
  sport: 'run',
  title,
  version: 1,
  document: RUN_DOC,
  editedByUser: false,
  ...extra,
});

async function expectNoHorizontalScroll(page: Page) {
  expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
}

test.describe('italiano', () => {
  test.use({ storageState: italianLight });

  test('AC-025: crea un template, lo pianifica, lo sposta di giorno e lo esporta (FIT e ICS), solo da tastiera', async ({ page }) => {
    const { requests } = await mockTrainingPlan(page);
    await page.goto('/libreria');

    // Crea il template con l'editor.
    await page.getByRole('button', { name: 'Nuovo template' }).focus();
    await page.keyboard.press('Enter');
    await expect(page.getByRole('heading', { level: 2, name: 'Nuovo template' })).toBeFocused();
    await page.keyboard.press('Tab');
    await page.keyboard.type('Corsa del giovedì');
    await page.getByRole('button', { name: 'Salva' }).focus();
    await page.keyboard.press('Enter');
    await expect(page.getByText('Template creato.')).toBeVisible();

    // Scarica il FIT.
    const fit = page.waitForEvent('download');
    await page.getByRole('button', { name: 'Scarica FIT' }).focus();
    await page.keyboard.press('Enter');
    expect((await fit).suggestedFilename()).toBe('allenamento.fit');

    // Lo pianifica per giovedì 24 dicembre e passa al calendario.
    await page.getByLabel('Giorno').fill('2026-12-24');
    await page.getByRole('button', { name: 'Pianifica', exact: true }).focus();
    await page.keyboard.press('Enter');
    await expect(page.getByText('Allenamento pianificato per il 2026-12-24.')).toBeVisible();
    await page.getByRole('link', { name: 'Vai al calendario' }).focus();
    await page.keyboard.press('Enter');
    await expect(page.getByRole('heading', { level: 1, name: 'Calendario' })).toBeVisible();

    // La settimana di oggi (14-20 dicembre) è vuota; la successiva ha l'allenamento di giovedì con il carico pianificato.
    await expect(page.getByRole('heading', { level: 2, name: /Settimana 51/ })).toBeVisible();
    await expect(page.getByText('Nessun allenamento pianificato in questo periodo.')).toBeVisible();
    await page.getByRole('button', { name: 'Periodo successivo' }).focus();
    await page.keyboard.press('Enter');
    await expect(page.getByRole('heading', { level: 2, name: /Settimana 52/ })).toBeVisible();
    const thursday = page.getByRole('region', { name: /giovedì 24 dicembre/ });
    const card = thursday.getByRole('article', { name: 'Corsa del giovedì' });
    await expect(card).toContainText('Pianificato');
    await expect(card).toContainText('durata 1:00:00');
    await expect(card).toContainText('carico 55 TSS');
    await expect(thursday.getByTestId('day-total')).toContainText('durata 1:00:00');
    await expect(page.getByRole('region', { name: 'Carico pianificato per settimana' })).toContainText('1 allenamento');
    await expectNoHorizontalScroll(page);

    // Lo sposta a sabato 26 dicembre da tastiera.
    await card.getByRole('button', { name: 'Sposta: Corsa del giovedì' }).focus();
    await page.keyboard.press('Enter');
    await expect(page.getByLabel('Nuovo giorno')).toBeFocused();
    await page.getByLabel('Nuovo giorno').fill('2026-12-26');
    await page.keyboard.press('Enter');
    const done = page.getByText('«Corsa del giovedì» spostato al 26 dicembre 2026.');
    await expect(done).toBeVisible();
    await expect(done).toBeFocused();
    expect(requests.find((r) => r.path.endsWith('/move'))).toMatchObject({ method: 'POST', ifMatch: '"1"', body: { day: '2026-12-26' } });
    const saturday = page.getByRole('region', { name: /sabato 26 dicembre/ });
    await expect(saturday.getByRole('article', { name: 'Corsa del giovedì' })).toContainText('carico 55 TSS');
    await expect(page.getByRole('region', { name: /giovedì 24 dicembre/ }).getByText('Nessun allenamento.')).toBeVisible();
    await expectNoHorizontalScroll(page);

    // Esporta l'ICS della settimana visibile.
    const ics = page.waitForEvent('download');
    await page.getByRole('button', { name: 'Scarica ICS' }).focus();
    await page.keyboard.press('Enter');
    expect((await ics).suggestedFilename()).toBe('metrica-calendario.ics');
    await expect(page.getByText('File scaricato: metrica-calendario.ics.')).toBeVisible();
    expect(requests.find((r) => r.path === '/calendar/export.ics')?.search).toBe('?from=2026-12-21&to=2026-12-27');
  });

  test('settimana e mese con voci di ogni stato non fanno scorrere la pagina in orizzontale, nemmeno con la tabella aperta', async ({ page }) => {
    await mockTrainingPlan(page, {
      entries: [
        entry(1, '2026-12-14', 'Fondo lento con un titolo molto lungo che deve andare a capo senza far scorrere la pagina in orizzontale', { matched: 'automatic' }),
        entry(2, '2026-12-14', 'Soglia', { matched: 'manual' }),
        entry(3, '2026-12-16', 'Ripetute brevi', { partial: true }),
        entry(4, '2026-12-17', 'Scarico'),
        entry(5, '2026-12-17', 'Lungo'),
        entry(6, '2026-12-17', 'Defaticamento'),
        entry(7, '2026-12-30', 'Fine anno'),
      ],
    });
    await page.goto('/calendario');
    await expect(page.getByRole('article', { name: 'Soglia' })).toBeVisible();
    await expect(page.getByRole('region', { name: /mercoledì 16 dicembre/ }).getByTestId('day-total')).toContainText('durata almeno 45:00 (parziale)');
    await expectNoHorizontalScroll(page);
    await page.getByRole('button', { name: 'Mostra la tabella dei valori' }).click();
    await expect(page.getByRole('table', { name: /Allenamenti del periodo/ })).toBeVisible();
    await expectNoHorizontalScroll(page);
    await page.getByRole('button', { name: 'Sposta: Soglia' }).click();
    await expectNoHorizontalScroll(page);
    await page.getByRole('button', { name: 'Elimina: Ripetute brevi' }).click();
    await expectNoHorizontalScroll(page);

    await page.getByRole('button', { name: 'Mese' }).click();
    await expect(page.getByRole('heading', { level: 2, name: 'dicembre 2026' })).toBeVisible();
    await expect(page.getByRole('group', { name: 'Giorni del mese' }).getByRole('button')).toHaveCount(35);
    await expectNoHorizontalScroll(page);
    await page.getByRole('button', { name: /^giovedì 17 dicembre 2026/ }).click();
    await expect(page.getByRole('region', { name: 'Giorno selezionato: giovedì 17 dicembre' }).getByRole('article')).toHaveCount(3);
    await expectNoHorizontalScroll(page);
    await page.getByRole('button', { name: 'Pianifica un allenamento' }).click();
    await expect(page.getByRole('form', { name: 'Pianifica un allenamento' })).toBeVisible();
    await expectNoHorizontalScroll(page);
  });

  test('il mese si usa con le frecce, Invio sceglie il giorno e Tab raggiunge le azioni', async ({ page }) => {
    await mockTrainingPlan(page, { entries: [entry(1, '2026-12-17', 'Giovedì lungo')] });
    await page.goto('/calendario');
    await page.getByRole('button', { name: 'Mese' }).click();
    const today = page.getByRole('button', { name: /^mercoledì 16 dicembre 2026/ });
    await today.focus();
    await expect(today).toHaveAttribute('tabindex', '0');
    await page.keyboard.press('ArrowRight');
    await expect(page.getByRole('button', { name: /^giovedì 17 dicembre 2026/ })).toBeFocused();
    await page.keyboard.press('Enter');
    await expect(page.getByRole('article', { name: 'Giovedì lungo' })).toBeVisible();
    // Fuori dalla griglia con Tab si arriva alle azioni del giorno scelto.
    await page.keyboard.press('Tab');
    await expect(page.getByRole('button', { name: 'Sposta: Giovedì lungo' })).toBeFocused();
    // Il focus è visibile.
    const outline = await page.getByRole('button', { name: 'Sposta: Giovedì lungo' }).evaluate((element) => getComputedStyle(element).outlineStyle);
    expect(outline).not.toBe('none');
  });

  test('copia, modifica ed elimina con If-Match; il conflitto 409 chiede di ricaricare e dice che le modifiche non salvate si scartano', async ({ page }) => {
    const { requests, entries } = await mockTrainingPlan(page, { entries: [entry(1, '2026-12-15', 'Soglia')], conflictOnce: true });
    await page.goto('/calendario');
    await expect(page.getByRole('article', { name: 'Soglia' })).toBeVisible();

    // Primo tentativo di modifica: 409.
    await page.getByRole('button', { name: 'Modifica: Soglia' }).click();
    await expect(page.getByLabel('Titolo')).toBeFocused();
    await page.getByLabel('Titolo').fill('Soglia lunga');
    await expect(page.getByRole('button', { name: 'Salva' })).toBeEnabled();
    await page.getByRole('button', { name: 'Salva' }).click();
    const alert = page.getByRole('alert');
    await expect(alert).toContainText('La voce è stata modificata altrove');
    await expect(alert).toContainText('le modifiche non salvate vengono scartate');
    await expect(page.getByText('TITOLO-DEL-SERVER')).toHaveCount(0);
    await alert.getByRole('button', { name: 'Ricarica il calendario' }).click();
    await expect(page.getByText('Calendario ricaricato.')).toBeVisible();
    await expect(page.getByRole('form', { name: 'Modifica: Soglia' })).toHaveCount(0);

    // Seconda modifica: riesce con If-Match della versione letta.
    await page.getByRole('button', { name: 'Modifica: Soglia' }).click();
    await page.getByLabel('Titolo').fill('Soglia lunga');
    await expect(page.getByRole('button', { name: 'Salva' })).toBeEnabled();
    await page.getByRole('button', { name: 'Salva' }).click();
    await expect(page.getByText('Allenamento salvato.')).toBeVisible();
    await expect(page.getByRole('article', { name: 'Soglia lunga' })).toBeVisible();
    expect(requests.filter((r) => r.method === 'PUT').map((r) => r.ifMatch)).toEqual(['"1"', '"1"']); // il primo ha avuto il 409, il secondo è riuscito

    // Copia sul sabato.
    await page.getByRole('button', { name: 'Copia: Soglia lunga' }).click();
    await page.getByLabel('Giorno della copia').fill('2026-12-19');
    await page.getByRole('button', { name: 'Conferma la copia' }).click();
    await expect(page.getByText('«Soglia lunga» copiato al 19 dicembre 2026.')).toBeVisible();
    await expect(page.getByRole('region', { name: /sabato 19 dicembre/ }).getByRole('article', { name: 'Soglia lunga' })).toBeVisible();
    expect(entries.size).toBe(2);

    // Elimina con conferma; «Annulla» riporta il focus su «Elimina».
    const del = page.getByRole('region', { name: /sabato 19 dicembre/ }).getByRole('button', { name: 'Elimina: Soglia lunga' });
    await del.click();
    await expect(page.getByRole('button', { name: 'Annulla' })).toBeFocused();
    await page.keyboard.press('Enter');
    await expect(del).toBeFocused();
    await del.click();
    await page.getByRole('button', { name: "Conferma l'eliminazione" }).click();
    const gone = page.getByText('«Soglia lunga» eliminato.');
    await expect(gone).toBeVisible();
    await expect(gone).toBeFocused();
    expect(entries.size).toBe(1);
    expect(requests.find((r) => r.method === 'DELETE')?.ifMatch).toBe('"1"');
  });

  test('l\'esportazione ICS non parte oltre 366 giorni', async ({ page }) => {
    const { requests } = await mockTrainingPlan(page);
    await page.goto('/calendario');
    const panel = page.getByRole('region', { name: 'Esporta in ICS' });
    await panel.getByLabel('Dal', { exact: true }).fill('2026-01-01');
    await panel.getByLabel('Al', { exact: true }).fill('2027-01-02');
    await panel.getByRole('button', { name: 'Scarica ICS' }).click();
    await expect(panel.getByRole('alert')).toContainText('al massimo 366 giorni');
    expect(requests.filter((r) => r.path === '/calendar/export.ics')).toHaveLength(0);
    await panel.getByLabel('Al', { exact: true }).fill('2026-12-31');
    const download = page.waitForEvent('download');
    await panel.getByRole('button', { name: 'Scarica ICS' }).click();
    await download;
    expect(requests.find((r) => r.path === '/calendar/export.ics')?.search).toBe('?from=2026-01-01&to=2026-12-31');
  });

  test('la barra in basso a 375 px non cambia e la pagina non scorre in orizzontale', async ({ page }, testInfo) => {
    test.skip(testInfo.project.name !== 'telefono-375', 'La barra in basso c\'è solo sotto i 768 px.');
    await mockTrainingPlan(page, { entries: [entry(1, '2026-12-15', 'Soglia')] });
    await page.goto('/calendario');
    await expect(page.getByRole('navigation', { name: 'Navigazione in basso' }).getByRole('link')).toHaveCount(8);
    await expectNoHorizontalScroll(page);
  });
});

test.describe('inglese', () => {
  test.use({ storageState: englishLight });

  test('testi in inglese, giorni UTC dichiarati e nessuno scorrimento orizzontale', async ({ page }) => {
    await mockTrainingPlan(page, { entries: [entry(1, '2026-12-15', 'Tempo run', { matched: 'automatic' })] });
    await page.goto('/calendario');
    await expect(page.getByRole('heading', { level: 1, name: 'Calendar' })).toBeVisible();
    await expect(page.getByRole('heading', { level: 2, name: /Week 51/ })).toBeVisible();
    await expect(page.getByText(/UTC days/)).toBeVisible();
    const card = page.getByRole('article', { name: 'Tempo run' });
    await expect(card).toContainText('Completed, matched automatically');
    await expect(card).toContainText('Volume adherence: duration 95%, distance 80%');
    await expect(card.getByRole('button', { name: 'Move: Tempo run' })).toBeVisible();
    await expectNoHorizontalScroll(page);
    await page.getByRole('button', { name: 'Month' }).click();
    await expect(page.getByRole('heading', { level: 2, name: 'December 2026' })).toBeVisible();
    await expectNoHorizontalScroll(page);
  });
});
