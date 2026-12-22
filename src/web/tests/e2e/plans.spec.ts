import { expect, test, type Page, type Route } from '@playwright/test';
import { horizontalOverflow, italianLight, mockSession } from './support';

// Piani periodizzati (T23) con l'API di `training-plan` simulata (`page.route`): nessun servizio reale. Gira a 375 px e a 1280 px (progetti
// di `playwright.config.ts`). Riproduce il «Done when» di T23: si crea un piano dalla bozza (con le ipotesi mostrate), lo si modifica, lo si
// applica al calendario, si riapplica con i conteggi di sostituite e preservate e si legge il confronto settimanale (passata, in corso,
// futura). «Adesso» è fissato a mercoledì 2026-12-16 (UTC). Valori sintetici.

const englishLight = {
  cookies: [],
  origins: [{ origin: 'http://localhost:5173', localStorage: [{ name: 'metrica.language', value: 'en' }, { name: 'metrica.theme', value: 'light' }] }],
};

const NOW = new Date('2026-12-16T10:00:00Z');
const TODAY = '2026-12-16';
const MS = 86_400_000;
const dayMs = (day: string) => Date.parse(`${day}T00:00:00Z`);
const dayOf = (ms: number) => new Date(ms).toISOString().slice(0, 10);
const id = (n: number) => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;
const stamp = '2026-12-01T10:00:00+00:00';

interface Micro {
  targetHours?: number;
  targetTss?: number;
  isRecovery: boolean;
  workouts: { dayIndex: number; templateId: string }[];
}
interface PlanDoc {
  schemaVersion: number;
  sport: string;
  goal?: { name?: string; date?: string; raceType?: string };
  startDate?: string;
  mesocycles: { phase: string; name?: string; taperDays?: number; taperReductionPercent?: number; microcycles: Micro[] }[];
}
interface Plan {
  id: string;
  name: string;
  sport: string;
  version: number;
  document: PlanDoc;
}

const week = (hours: number, isRecovery = false): Micro => ({ targetHours: hours, isRecovery, workouts: [] });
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

interface Options {
  plans?: Plan[];
  /** 409 al primo salvataggio. */
  conflictOnce?: boolean;
  /** Errori per campo del salvataggio (400 validation-failed), una volta. */
  validationErrors?: [string, string][];
  analytics?: { available: boolean; reason: string | null };
  /** Esiti successivi di apply. */
  applyResults?: Record<string, unknown>[];
}

async function mockTrainingPlan(page: Page, options: Options = {}) {
  await page.clock.setFixedTime(NOW);
  await mockSession(page);
  const plans = new Map((options.plans ?? []).map((p) => [p.id, p]));
  const requests: { method: string; path: string; search: string; ifMatch: string | null; body: unknown }[] = [];
  const applyResults = [...(options.applyResults ?? [])];
  let conflict = options.conflictOnce ?? false;
  let errors = options.validationErrors;
  let nextId = 800;
  const json = (route: Route, body: unknown, status = 200, headers: Record<string, string> = {}) =>
    route.fulfill({ status, contentType: 'application/json', headers, body: JSON.stringify(body) });
  const problem = (route: Route, code: string, status: number) =>
    route.fulfill({
      status,
      contentType: 'application/problem+json',
      body: JSON.stringify({ type: `urn:metrica:problem:${code}`, title: 'TITOLO-DEL-SERVER', status, detail: 'DETTAGLIO-DEL-SERVER' }),
    });
  const validation = (route: Route, fields: [string, string][]) =>
    route.fulfill({
      status: 400,
      contentType: 'application/problem+json',
      body: JSON.stringify({
        type: 'urn:metrica:problem:validation-failed',
        title: 'TITOLO-DEL-SERVER',
        status: 400,
        detail: 'DETTAGLIO-DEL-SERVER',
        errors: fields.map(([field, code]) => ({ field, type: `urn:metrica:problem:${code}` })),
      }),
    });
  const summary = (p: Plan) => ({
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
  const warningsOf = (p: Plan) => {
    const rows = weeksOf(p.document);
    const out: { code: string; message: string; location: string }[] = [];
    rows.forEach((row, index) => {
      const previous = rows[index - 1];
      if (previous?.micro.targetHours && row.micro.targetHours && row.micro.targetHours > previous.micro.targetHours * 1.1 && !row.micro.isRecovery) {
        out.push({ code: 'load-increase-over-10-percent', message: 'Il carico sale oltre il 10%: avviso, convenzione, non soglia di sicurezza.', location: `mesocycles[0].microcycles[${index}]` });
      }
    });
    return out;
  };
  const full = (p: Plan) => ({ ...summary(p), schemaVersion: 1, document: p.document, warnings: warningsOf(p) });
  const comparison = (p: Plan) => {
    const start = p.document.startDate ?? TODAY;
    const rows = weeksOf(p.document);
    return {
      planId: p.id,
      startDate: start,
      endDate: dayOf(dayMs(start) + rows.length * 7 * MS - MS),
      today: TODAY,
      analytics: options.analytics ?? { available: true, reason: null },
      weeks: rows.map((row, index) => {
        const from = dayOf(dayMs(start) + index * 7 * MS);
        const to = dayOf(dayMs(from) + 6 * MS);
        const state = to < TODAY ? 'past' : from > TODAY ? 'future' : 'current';
        const planned = row.micro.targetHours ?? 0;
        const performed = state === 'future' || options.analytics?.available === false ? null : Math.round(planned * (state === 'past' ? 0.9 : 0.4) * 10) / 10;
        return {
          weekIndex: index,
          start: from,
          end: to,
          state,
          isPartial: state === 'current',
          phase: row.meso.phase,
          isRecovery: row.micro.isRecovery,
          plannedTargetTss: null,
          plannedTargetHours: planned,
          plannedEntryCount: 0,
          plannedEntriesTss: null,
          plannedEntriesTssPartial: false,
          plannedEntriesHours: null,
          plannedEntriesHoursPartial: false,
          plannedTss: null,
          plannedTssSource: null,
          plannedHours: planned,
          plannedHoursSource: 'target',
          performedTss: null,
          performedHours: performed,
          tssDeviation: null,
          tssDeviationPercent: null,
          hoursDeviation: performed === null ? null : performed - planned,
          hoursDeviationPercent: null,
          tssAdherence: null,
          hoursAdherence: performed === null || planned === 0 ? null : performed / planned,
        };
      }),
    };
  };

  await page.route('**/api/training-plan/**', async (route) => {
    const request = route.request();
    const url = new URL(request.url());
    const path = url.pathname.replace('/api/training-plan', '');
    const method = request.method();
    const body: unknown = request.postData() ? JSON.parse(request.postData() ?? 'null') : undefined;
    requests.push({ method, path, search: url.search, ifMatch: request.headers()['if-match'] ?? null, body });

    if (method === 'GET' && path === '/templates') return json(route, { items: [], limit: 500 });
    if (method === 'GET' && path === '/plans') return json(route, { items: [...plans.values()].map(summary), limit: 50 });
    if (method === 'POST' && path === '/plans/draft') return json(route, {
      plan: DRAFT_DOC,
      assumptions: [
        { id: 'weeks-rule', text: 'Durata totale: 3 settimane (ipotesi di prova).' },
        { id: 'taper-convention', text: 'Taper di 7 giorni: è una convenzione, non una regola validata.' },
      ],
      warnings: [],
    });
    if (method === 'POST' && path === '/plans') {
      const request_ = body as { name: string; sport: string; document: PlanDoc };
      if (errors) {
        const fields = errors;
        errors = undefined;
        return validation(route, fields);
      }
      const created: Plan = { id: id(++nextId), name: request_.name, sport: request_.sport, version: 1, document: request_.document };
      plans.set(created.id, created);
      return json(route, full(created), 201, { ETag: '"1"' });
    }
    const match = /^\/plans\/([^/]+)(\/apply|\/comparison)?$/.exec(path);
    if (match) {
      const current = plans.get(match[1] ?? '');
      if (!current) return problem(route, 'plan-not-found', 404);
      if (match[2] === '/comparison') return current.document.startDate ? json(route, comparison(current)) : problem(route, 'plan-not-applied', 400);
      if (method === 'GET') return json(route, full(current), 200, { ETag: `"${current.version}"` });
      if (conflict && method !== 'DELETE' && !match[2]) {
        conflict = false;
        current.version += 1;
        return problem(route, 'version-conflict', 409);
      }
      if (request.headers()['if-match'] !== `"${current.version}"`) return problem(route, 'version-conflict', 409);
      if (method === 'DELETE') {
        plans.delete(current.id);
        return route.fulfill({ status: 204 });
      }
      if (method === 'PUT') {
        if (errors) {
          const fields = errors;
          errors = undefined;
          return validation(route, fields);
        }
        const request_ = body as { name: string; sport: string; document: PlanDoc };
        const updated: Plan = { ...current, name: request_.name, sport: request_.sport, document: request_.document, version: current.version + 1 };
        plans.set(updated.id, updated);
        return json(route, full(updated), 200, { ETag: `"${updated.version}"` });
      }
      if (match[2] === '/apply') {
        const startDate = (body as { startDate: string }).startDate;
        const applied: Plan = { ...current, document: { ...current.document, startDate }, version: current.version + 1 };
        plans.set(applied.id, applied);
        return json(route, { replaced: 0, preserved: 0, preservedEntries: [], added: 0, unchanged: 0, ...applyResults.shift(), startDate, version: applied.version });
      }
    }
    return problem(route, 'not-found', 404);
  });
  return { requests, plans };
}

async function expectNoHorizontalScroll(page: Page) {
  expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
}

const existing = (n: number, name: string, document: PlanDoc = DRAFT_DOC): Plan => ({ id: id(900 + n), name, sport: 'run', version: 1, document });

test.describe('italiano', () => {
  test.use({ storageState: italianLight });

  test('crea un piano dalla bozza (con le ipotesi), lo modifica, lo applica, lo riapplica e legge il confronto', async ({ page }) => {
    const { requests } = await mockTrainingPlan(page, {
      applyResults: [{}, { replaced: 2, added: 1, unchanged: 0, preserved: 1, preservedEntries: [{ entryId: id(501), reason: 'modified' }] }],
    });
    await page.goto('/piani');
    await expect(page.getByText('Non hai ancora nessun piano: creane uno o parti da una bozza.')).toBeVisible();

    // Bozza: dati della gara e giorni disponibili, da tastiera.
    await page.getByRole('button', { name: 'Crea da una bozza' }).focus();
    await page.keyboard.press('Enter');
    await expect(page.getByRole('heading', { level: 2, name: 'Crea da una bozza' })).toBeFocused();
    await page.getByLabel('Nome della gara (facoltativo)').fill('Mezza di prova');
    await page.getByLabel('Data della gara').fill('2027-01-03');
    await page.getByLabel('Ore settimanali disponibili').fill('6');
    await page.getByRole('checkbox', { name: 'lunedì' }).check();
    await page.getByRole('checkbox', { name: 'sabato' }).check();
    await expectNoHorizontalScroll(page);
    await page.getByRole('button', { name: 'Genera la bozza' }).click();

    // Le ipotesi sono mostrate e la bozza non è salvata.
    await expect(page.getByRole('heading', { level: 2, name: 'Bozza da confermare' })).toBeFocused();
    expect(requests.find((r) => r.path === '/plans/draft')?.body).toMatchObject({ raceDate: '2027-01-03', sport: 'run', weeklyHours: 6, availableDays: ['monday', 'saturday'] });
    const assumptions = page.getByRole('list', { name: 'Ipotesi della bozza' });
    await expect(assumptions.getByRole('listitem')).toHaveCount(2);
    await expect(assumptions).toContainText('è una convenzione, non una regola validata');
    await expect(page.getByRole('note', { name: 'Bozza non salvata' })).toContainText('non è ancora salvata');
    expect(requests.some((r) => r.method === 'POST' && r.path === '/plans')).toBe(false);
    await expectNoHorizontalScroll(page);

    // Modifica: la settimana 2 sale a 6 ore (+20%: l'avviso è una convenzione, non un errore), poi conferma e salva.
    await page.getByLabel('Ore obiettivo, settimana 2').fill('6');
    await page.getByRole('button', { name: 'Conferma e salva il piano' }).click();
    await expect(page.getByText('Piano creato.')).toBeVisible();
    expect(requests.find((r) => r.method === 'POST' && r.path === '/plans')?.body).toMatchObject({ name: 'Mezza di prova', sport: 'run' });
    const warnings = page.getByRole('region', { name: 'Avvisi di convenzione' });
    await expect(warnings).toContainText('Settimana 2: il carico sale di oltre il 10%');
    await expect(warnings).toContainText('non una soglia di sicurezza');
    await expect(page.getByRole('heading', { level: 2, name: 'Modifica il piano' })).toBeVisible();
    await expectNoHorizontalScroll(page);

    // Anteprima del carico: grafico e tabella equivalente.
    await expect(page.getByRole('img', { name: 'Carico settimanale obiettivo in ore, per settimana del piano' })).toBeVisible();
    await page.getByRole('button', { name: 'Mostra la tabella dei valori' }).click();
    await expect(page.getByRole('table', { name: 'Carico obiettivo per settimana' }).getByRole('row')).toHaveCount(4);
    await expectNoHorizontalScroll(page);

    // Applica con una data di inizio passata (lunedì 7 dicembre): settimana 1 passata, 2 in corso, 3 futura.
    await page.getByLabel('Data di inizio dell\'applicazione').fill('2026-12-07');
    await page.getByRole('button', { name: 'Applica al calendario' }).focus();
    await page.keyboard.press('Enter');
    const result = page.getByRole('region', { name: 'Esito dell\'applicazione' });
    await expect(result).toBeFocused();
    await expect(result).toContainText('Sostituite: 0');
    expect(requests.find((r) => r.path.endsWith('/apply'))).toMatchObject({ body: { startDate: '2026-12-07' }, ifMatch: '"1"' });

    // Confronto: passata, in corso (parziale), futura (solo pianificato).
    const table = page.getByRole('table', { name: 'Confronto settimanale tra carico pianificato e svolto' });
    await expect(table.getByRole('row', { name: /Settimana 1/ })).toContainText('Passata');
    await expect(table.getByRole('row', { name: /Settimana 1/ })).toContainText('90 %');
    await expect(table.getByRole('row', { name: /Settimana 2/ })).toContainText('In corso: svolto fino a oggi (parziale)');
    await expect(table.getByRole('row', { name: /Settimana 3/ })).toContainText('Futura: solo pianificato');
    await expect(table.getByRole('row', { name: /Settimana 3/ })).not.toContainText('%');
    await expect(page.getByRole('note', { name: 'Come leggere il rapporto' })).toContainText('non misura la qualità dell\'allenamento');
    await expect(page.getByRole('columnheader', { name: /aderenza/i })).toHaveCount(0);
    await expectNoHorizontalScroll(page);

    // Riapplica: conferma esplicita, poi sostituite e preservate con il motivo.
    await page.getByRole('button', { name: 'Riapplica al calendario' }).click();
    await expect(page.getByRole('button', { name: 'Annulla' })).toBeFocused();
    await page.getByRole('button', { name: 'Conferma la riapplicazione' }).click();
    await expect(result).toContainText('Sostituite: 2');
    await expect(result).toContainText('Preservate: 1 (1 modificata a mano)');
    expect(requests.filter((r) => r.path.endsWith('/apply'))).toHaveLength(2);
    expect(requests.filter((r) => r.path.endsWith('/apply'))[1]?.ifMatch).toBe('"2"');
    await expectNoHorizontalScroll(page);

    // Elimina con conferma.
    await page.getByRole('button', { name: 'Elimina il piano' }).click();
    await expect(page.getByRole('button', { name: 'Annulla' })).toBeFocused();
    await page.getByRole('button', { name: 'Conferma l\'eliminazione' }).click();
    const gone = page.getByText('Piano «Mezza di prova» eliminato.');
    await expect(gone).toBeFocused();
    expect(requests.find((r) => r.method === 'DELETE')?.ifMatch).toBe('"3"');
    await expect(page.getByText('Non hai ancora nessun piano: creane uno o parti da una bozza.')).toBeVisible();
  });

  test('errori per campo e di coerenza dai codici del type; mai il testo del server', async ({ page }) => {
    await mockTrainingPlan(page, {
      plans: [existing(1, 'Piano di prova')],
      validationErrors: [
        ['name', 'required'],
        ['document.goal.date', 'taper-not-at-race'],
        ['document.mesocycles[0].microcycles[1].targetHours', 'out-of-range'],
      ],
    });
    await page.goto('/piani');
    await page.getByRole('button', { name: 'Apri il piano: Piano di prova' }).click();
    await expect(page.getByRole('heading', { level: 2, name: 'Modifica il piano' })).toBeFocused();
    await page.getByRole('button', { name: 'Salva il piano' }).click();
    await expect(page.getByText('Il piano non è stato salvato: correggi i 3 campi evidenziati.')).toBeVisible();
    await expect(page.getByLabel('Nome del piano')).toBeFocused();
    await expect(page.getByRole('alert', { name: 'Il piano non è coerente' })).toContainText('Il taper non termina il giorno della gara');
    await expect(page.getByLabel('Ore obiettivo, settimana 2')).toHaveAttribute('aria-invalid', 'true');
    await expect(page.getByText('TITOLO-DEL-SERVER')).toHaveCount(0);
    await expect(page.getByText('DETTAGLIO-DEL-SERVER')).toHaveCount(0);
    await expectNoHorizontalScroll(page);
  });

  test('il conflitto 409 dice che le modifiche non salvate si scartano e ricarica', async ({ page }) => {
    const { requests } = await mockTrainingPlan(page, { plans: [existing(1, 'Piano di prova')], conflictOnce: true });
    await page.goto('/piani');
    await page.getByRole('button', { name: 'Apri il piano: Piano di prova' }).click();
    await page.getByLabel('Ore obiettivo, settimana 1').fill('7');
    await page.getByRole('button', { name: 'Salva il piano' }).click();
    const alert = page.getByRole('alert');
    await expect(alert).toContainText('Il piano è stato modificato altrove');
    await expect(alert).toContainText('le modifiche non salvate vengono scartate');
    await expect(page.getByText('TITOLO-DEL-SERVER')).toHaveCount(0);
    await alert.getByRole('button', { name: 'Ricarica il piano' }).click();
    await expect(page.getByText('Piano ricaricato.')).toBeVisible();
    await expect(page.getByLabel('Ore obiettivo, settimana 1')).toHaveValue('4');
    await page.getByLabel('Ore obiettivo, settimana 1').fill('7');
    await page.getByRole('button', { name: 'Salva il piano' }).click();
    await expect(page.getByText('Piano salvato.')).toBeVisible();
    expect(requests.filter((r) => r.method === 'PUT').map((r) => r.ifMatch)).toEqual(['"1"', '"2"']);
  });

  test('con analytics non disponibile il confronto mostra il solo pianificato e lo dice', async ({ page }) => {
    const applied: PlanDoc = { ...DRAFT_DOC, startDate: '2026-12-07' };
    await mockTrainingPlan(page, { plans: [existing(1, 'Piano applicato', applied)], analytics: { available: false, reason: 'timeout' } });
    await page.goto('/piani');
    await page.getByRole('button', { name: 'Apri il piano: Piano applicato' }).click();
    await expect(page.getByRole('status', { name: 'Stato del carico svolto' })).toContainText('Il carico svolto non è disponibile in questo momento');
    const row = page.getByRole('table', { name: 'Confronto settimanale tra carico pianificato e svolto' }).getByRole('row', { name: /Settimana 1/ });
    await expect(row).toContainText('non disponibile');
    await expect(row).not.toContainText('%');
    await expectNoHorizontalScroll(page);
  });

  test('struttura da tastiera: aggiunge una settimana e un mesociclo, e il focus segue', async ({ page }) => {
    await mockTrainingPlan(page, { plans: [existing(1, 'Piano di prova')] });
    await page.goto('/piani');
    await page.getByRole('button', { name: 'Apri il piano: Piano di prova' }).click();
    await page.getByRole('button', { name: 'Aggiungi una settimana al mesociclo 1' }).focus();
    await page.keyboard.press('Enter');
    await expect(page.getByLabel('Ore obiettivo, settimana 3')).toBeFocused();
    await expect(page.getByText('Settimane totali: 4 su un massimo di 104')).toBeVisible();
    await page.getByLabel('Fase del nuovo mesociclo').selectOption({ label: 'Picco' });
    await page.getByRole('button', { name: 'Aggiungi il mesociclo' }).focus();
    await page.keyboard.press('Enter');
    await expect(page.getByRole('heading', { level: 4, name: 'Mesociclo 3: Picco' })).toBeVisible();
    // Il focus è visibile.
    const outline = await page.getByRole('button', { name: 'Salva il piano' }).evaluate((element) => {
      (element as HTMLElement).focus();
      return getComputedStyle(element).outlineStyle;
    });
    expect(outline).not.toBe('none');
    await expectNoHorizontalScroll(page);
  });
});

test.describe('inglese', () => {
  test.use({ storageState: englishLight });

  test('testi in inglese, avvisi come convenzioni e nessuno scorrimento orizzontale', async ({ page }) => {
    const applied: PlanDoc = { ...DRAFT_DOC, startDate: '2026-12-07', mesocycles: [{ phase: 'base', microcycles: [week(4), week(5)] }, DRAFT_DOC.mesocycles[1]!] };
    await mockTrainingPlan(page, { plans: [existing(1, 'A plan with a rather long name that must wrap without making the page scroll sideways', applied)] });
    await page.goto('/piani');
    await expect(page.getByRole('heading', { level: 1, name: 'Training plans' })).toBeVisible();
    await expect(page.getByText('1 plan out of a maximum of 50')).toBeVisible();
    await expectNoHorizontalScroll(page);
    await page.getByRole('button', { name: /^Open the plan: A plan with/ }).click();
    await expect(page.getByRole('heading', { level: 2, name: 'Edit the plan' })).toBeVisible();
    await expect(page.getByRole('region', { name: 'Convention warnings' })).toContainText('They are training conventions, not safety thresholds or medical advice');
    const row = page.getByRole('table', { name: 'Weekly comparison of planned and performed load' }).getByRole('row', { name: /Week 3/ });
    await expect(row).toContainText('Future: planned only');
    await expect(page.getByRole('note', { name: 'How to read the ratio' })).toBeVisible();
    await expectNoHorizontalScroll(page);
  });
});
