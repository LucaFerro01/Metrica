import { expect, test, type Page, type Route } from '@playwright/test';
import { horizontalOverflow, italianLight, mockSession } from './support';

// Libreria allenamenti (T21) con l'API di `training-plan` simulata (`page.route`): nessun servizio reale. Gira a 375 px e a 1280 px
// (progetti di `playwright.config.ts`). Il percorso principale si fa da tastiera: crea, modifica, esporta, pianifica. Valori sintetici.

const englishLight = {
  cookies: [],
  origins: [{ origin: 'http://localhost:5173', localStorage: [{ name: 'metrica.language', value: 'en' }, { name: 'metrica.theme', value: 'light' }] }],
};

const id = (n: number) => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;
const now = '2026-12-01T10:00:00+00:00';

interface Doc {
  schemaVersion: number;
  sport: string;
  nodes?: Node[];
  segments?: { type: string; sport?: string; nodes?: Node[]; durationSeconds?: number }[];
}
interface Node {
  type: string;
  kind?: string;
  duration?: { kind: string; value?: number };
  repetitions?: number;
  children?: Node[];
}
interface Stored {
  id: string;
  name: string;
  sport: string;
  description: string | null;
  version: number;
  document: Doc;
}

const RUN_DOC: Doc = {
  schemaVersion: 1,
  sport: 'run',
  nodes: [
    { type: 'step', kind: 'warmup', duration: { kind: 'time', value: 900 } },
    { type: 'repeat', repetitions: 5, children: [{ type: 'step', kind: 'work', duration: { kind: 'distance', value: 1000 } }, { type: 'step', kind: 'recovery', duration: { kind: 'time', value: 120 } }] },
    { type: 'step', kind: 'cooldown', duration: { kind: 'open' } },
  ],
};

const TRI_DOC: Doc = {
  schemaVersion: 1,
  sport: 'multisport',
  segments: [
    { type: 'sport', sport: 'swim', nodes: [{ type: 'step', kind: 'work', duration: { kind: 'distance', value: 750 } }] },
    { type: 'transition', durationSeconds: 120 },
    { type: 'sport', sport: 'ride', nodes: [{ type: 'step', kind: 'work', duration: { kind: 'time', value: 3600 } }] },
    { type: 'transition', durationSeconds: 90 },
    { type: 'sport', sport: 'run', nodes: [{ type: 'step', kind: 'work', duration: { kind: 'distance', value: 5000 } }] },
  ],
};

/** Step risolti sintetici nell'ordine del documento (un'esecuzione ciascuno): durata nota, intensità 0,6–1,1. */
function resolveSteps(nodes: Node[] | undefined, path: string, out: unknown[]) {
  (nodes ?? []).forEach((node, index) => {
    const here = `${path}[${index}]`;
    if (node.type === 'repeat') {
      resolveSteps(node.children, `${here}.children`, out);
      return;
    }
    const seconds = node.duration?.kind === 'time' ? (node.duration.value ?? null) : node.duration?.kind === 'distance' ? ((node.duration.value ?? 0) * 0.3) : null;
    out.push({
      path: here,
      kind: node.kind ?? 'work',
      durationKind: node.duration?.kind ?? 'open',
      durationSeconds: seconds,
      distanceMeters: node.duration?.kind === 'distance' ? (node.duration.value ?? null) : null,
      durationUnknownReason: seconds === null ? 'open-step' : null,
      distanceUnknownReason: null,
      repetitions: 1,
      status: 'resolved',
      unresolvedReason: null,
      origin: 'relative',
      basis: 'zone',
      relativeUnresolvedReason: null,
      target: { unit: 's/km', min: 290, max: 310 },
      load: { tss: 5, totalTss: 5, intensityFactor: 0.6 + (index % 3) * 0.25, method: 'pace-run-rtss', omissionReason: null, primaryOmittedReason: null },
    });
  });
}

function resolved(doc: Doc) {
  const segments: unknown[] = [];
  if (doc.sport === 'multisport') {
    (doc.segments ?? []).forEach((segment, index) => {
      if (segment.type === 'transition') segments.push({ path: `segments[${index}]`, sport: null, transitionSeconds: segment.durationSeconds ?? 0, steps: [] });
      else {
        const steps: unknown[] = [];
        resolveSteps(segment.nodes, `segments[${index}].nodes`, steps);
        segments.push({ path: `segments[${index}].nodes`, sport: segment.sport ?? null, transitionSeconds: null, steps });
      }
    });
  } else {
    const steps: unknown[] = [];
    resolveSteps(doc.nodes, 'nodes', steps);
    segments.push({ path: 'nodes', sport: doc.sport, transitionSeconds: null, steps });
  }
  return {
    segments,
    totals: {
      durationSeconds: 5400,
      durationPartial: true,
      durationPartialReasons: [{ path: 'nodes[2]', reason: 'open-step' }],
      distanceMeters: 5000,
      distancePartial: false,
      distancePartialReasons: [],
      loadTss: 42,
      loadPartial: false,
      loadPartialReasons: [],
      loadMethods: ['pace-run-rtss'],
      loadMethodNote: 'x',
    },
  };
}

interface Options {
  templates?: Stored[];
  warnings?: string;
  /** 409 al primo salvataggio di una modifica. */
  conflictOnce?: boolean;
  /** 400 `validation-failed` al primo salvataggio. */
  invalidOnce?: boolean;
}

async function mockTrainingPlan(page: Page, options: Options = {}) {
  await mockSession(page);
  const store = new Map((options.templates ?? []).map((t) => [t.id, t]));
  const requests: { method: string; path: string; search: string; ifMatch: string | null; body: unknown }[] = [];
  let conflict = options.conflictOnce ?? false;
  let invalid = options.invalidOnce ?? false;
  let nextId = 700;
  const json = (route: Route, body: unknown, status = 200, headers: Record<string, string> = {}) =>
    route.fulfill({ status, contentType: 'application/json', headers, body: JSON.stringify(body) });
  const problem = (route: Route, code: string, status: number, errors?: { field: string; type: string }[]) =>
    route.fulfill({
      status,
      contentType: 'application/problem+json',
      body: JSON.stringify({ type: `urn:metrica:problem:${code}`, title: 'TITOLO-DEL-SERVER', status, detail: 'DETTAGLIO-DEL-SERVER', errors }),
    });
  const summary = (t: Stored) => ({
    id: t.id,
    name: t.name,
    sport: t.sport,
    description: t.description,
    schemaVersion: 1,
    version: t.version,
    createdAt: now,
    updatedAt: now,
    durationSeconds: 5400,
    durationPartial: true,
    distanceMeters: 5000,
    distancePartial: false,
  });
  const full = (t: Stored) => ({ ...summary(t), document: t.document });

  await page.route('**/api/training-plan/**', async (route) => {
    const request = route.request();
    const url = new URL(request.url());
    const path = url.pathname.replace('/api/training-plan', '');
    const method = request.method();
    const body: unknown = request.postData() ? JSON.parse(request.postData() ?? 'null') : undefined;
    requests.push({ method, path, search: url.search, ifMatch: request.headers()['if-match'] ?? null, body });

    if (method === 'GET' && path === '/templates') {
      const sport = url.searchParams.get('sport');
      return json(route, { items: [...store.values()].filter((t) => !sport || t.sport === sport).map(summary), limit: 500 });
    }
    if (method === 'POST' && path === '/templates') {
      const request_ = body as { name: string; sport: string; description: string | null; document: Doc };
      if (invalid) {
        invalid = false;
        return problem(route, 'validation-failed', 400, [{ field: 'name', type: 'urn:metrica:problem:required' }, { field: 'document.nodes[0].duration.value', type: 'urn:metrica:problem:out-of-range' }]);
      }
      const created: Stored = { id: id(++nextId), version: 1, ...request_ };
      store.set(created.id, created);
      return json(route, full(created), 201, { ETag: '"1"' });
    }
    const match = /^\/templates\/([^/]+)(\/export\.fit)?$/.exec(path);
    if (match) {
      const current = store.get(match[1] ?? '');
      if (!current) return problem(route, 'template-not-found', 404);
      if (match[2]) {
        const multisport = current.sport === 'multisport';
        const segment = url.searchParams.get('segment');
        if (multisport !== (segment !== null)) return problem(route, 'invalid-segment', 400);
        return route.fulfill({
          status: 200,
          headers: {
            'content-type': 'application/octet-stream',
            'content-disposition': `attachment; filename="allenamento${segment === null ? '' : `-${Number(segment) + 1}`}.fit"`,
            ...(options.warnings ? { 'x-metrica-export-warnings': options.warnings } : {}),
          },
          body: Buffer.from([0x0e, 0x10, 0, 0]),
        });
      }
      if (method === 'GET') return json(route, { ...full(current), analytics: { available: true, reason: null }, resolved: resolved(current.document) }, 200, { ETag: `"${current.version}"` });
      if (method === 'PUT') {
        if (conflict) {
          conflict = false;
          return problem(route, 'version-conflict', 409);
        }
        if (request.headers()['if-match'] !== `"${current.version}"`) return problem(route, 'version-conflict', 409);
        const updated: Stored = { ...current, ...(body as Partial<Stored>), version: current.version + 1 };
        store.set(updated.id, updated);
        return json(route, full(updated), 200, { ETag: `"${updated.version}"` });
      }
    }
    if (method === 'POST' && path === '/calendar/entries') {
      const request_ = body as { day: string; templateId: string };
      const source = store.get(request_.templateId);
      if (!source) return problem(route, 'template-not-found', 404);
      return json(route, { id: id(900), day: request_.day, sport: source.sport, title: source.name, schemaVersion: 1, version: 1, planId: null, phase: null, editedByUser: false, createdAt: now, updatedAt: now, document: source.document }, 201, { ETag: '"1"' });
    }
    return problem(route, 'not-found', 404);
  });
  return { requests, store };
}

const run = (n: number, name: string): Stored => ({ id: id(n), name, sport: 'run', description: null, version: 1, document: RUN_DOC });
const tri = (n: number, name: string): Stored => ({ id: id(n), name, sport: 'multisport', description: null, version: 1, document: TRI_DOC });

async function expectNoHorizontalScroll(page: Page) {
  expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
}

test.describe('italiano', () => {
  test.use({ storageState: italianLight });

  test('elenco con filtro per sport, senza scorrimento orizzontale', async ({ page }) => {
    await mockTrainingPlan(page, { templates: [run(1, 'Corsa a ripetute'), tri(2, 'Triathlon sprint')] });
    await page.goto('/libreria');
    await expect(page.getByRole('heading', { level: 1, name: 'Libreria allenamenti' })).toBeVisible();
    const list = page.getByRole('list', { name: 'Elenco dei template' });
    await expect(list.getByRole('listitem')).toHaveCount(2);
    await expect(list.getByRole('listitem').first()).toContainText('almeno 1:30:00 (parziale)');
    await expectNoHorizontalScroll(page);
    await page.getByLabel('Filtra per sport').selectOption('multisport');
    await expect(list.getByRole('listitem')).toHaveCount(1);
    await expect(list.getByRole('heading', { level: 3, name: 'Triathlon sprint' })).toBeVisible();
    await expectNoHorizontalScroll(page);
  });

  test('crea, modifica, esporta e pianifica un template solo da tastiera', async ({ page }) => {
    const { requests } = await mockTrainingPlan(page);
    await page.goto('/libreria');
    await expect(page.getByText('Non hai ancora nessun template')).toBeVisible();

    // Apertura dell'editor: Invio sul pulsante, il focus va al titolo.
    await page.getByRole('button', { name: 'Nuovo template' }).focus();
    await page.keyboard.press('Enter');
    await expect(page.getByRole('heading', { level: 2, name: 'Nuovo template' })).toBeFocused();

    // Tab porta ai campi nell'ordine della pagina: nome, sport, descrizione.
    await page.keyboard.press('Tab');
    await expect(page.getByLabel('Nome')).toBeFocused();
    await page.keyboard.type('Ripetute da tastiera');
    await page.keyboard.press('Tab');
    await expect(page.getByLabel('Sport', { exact: true })).toBeFocused();
    await page.keyboard.press('Tab');
    await expect(page.getByLabel('Descrizione (facoltativa)')).toBeFocused();

    // Un secondo step e un blocco di ripetizioni; poi «su/giù» da tastiera.
    await page.getByRole('button', { name: 'Aggiungi step' }).focus();
    await page.keyboard.press('Enter');
    await page.getByRole('button', { name: 'Aggiungi ripetizione' }).focus();
    await page.keyboard.press('Enter');
    await expect(page.getByRole('region', { name: 'Ripetizione 3' })).toBeVisible();
    await page.getByRole('button', { name: 'Sposta su: Ripetizione 3' }).focus();
    await page.keyboard.press('Enter');
    await expect(page.getByRole('region', { name: 'Ripetizione 2' })).toBeFocused();

    // Target relativo scelto con la tastiera sul select.
    const first = page.getByRole('region', { name: 'Step 1' });
    await first.getByLabel('Target relativo').focus();
    await page.keyboard.press('ArrowDown');
    await expect(first.getByLabel('Zona')).toBeVisible();

    await page.getByRole('button', { name: 'Salva' }).focus();
    await page.keyboard.press('Enter');
    await expect(page.getByText('Template creato.')).toBeVisible();
    const post = requests.find((r) => r.method === 'POST' && r.path === '/templates');
    expect(post?.body).toMatchObject({ name: 'Ripetute da tastiera', sport: 'run', description: null });
    expect((post?.body as { document: Doc }).document.nodes?.map((n) => n.type)).toEqual(['step', 'repeat', 'step']);

    // Versione salvata: anteprima con tabella, totali parziali dichiarati.
    await expect(page.getByRole('region', { name: 'Anteprima del profilo di intensità' })).toBeVisible();
    await expect(page.getByRole('region', { name: 'Totali' })).toContainText('almeno 1:30:00');
    await page.getByRole('button', { name: 'Mostra la tabella dei valori' }).focus();
    await page.keyboard.press('Enter');
    await expect(page.getByRole('table', { name: 'Step del template con durata, target e intensità' })).toBeVisible();
    await expectNoHorizontalScroll(page);

    // Modifica e nuovo salvataggio con If-Match.
    await page.getByRole('button', { name: 'Sposta giù: Step 1' }).focus();
    await page.keyboard.press('Enter');
    await page.getByRole('button', { name: 'Salva' }).focus();
    await page.keyboard.press('Enter');
    await expect(page.getByText('Template salvato.')).toBeVisible();
    expect(requests.find((r) => r.method === 'PUT')?.ifMatch).toBe('"1"');

    // Esportazione: il download parte dal client autenticato.
    const downloading = page.waitForEvent('download');
    await page.getByRole('button', { name: 'Scarica FIT' }).focus();
    await page.keyboard.press('Enter');
    expect((await downloading).suggestedFilename()).toBe('allenamento.fit');
    await expect(page.getByText('File scaricato: allenamento.fit.')).toBeVisible();

    // Pianifica con il selettore di data.
    await page.getByLabel('Giorno').fill('2026-12-24');
    await page.getByRole('button', { name: 'Pianifica' }).focus();
    await page.keyboard.press('Enter');
    await expect(page.getByText('Allenamento pianificato per il 2026-12-24.')).toBeVisible();
    expect(requests.find((r) => r.path === '/calendar/entries')?.body).toMatchObject({ day: '2026-12-24' });
    await expectNoHorizontalScroll(page);

    // Ritorno all'elenco: il focus va a «Nuovo template».
    await page.getByRole('button', { name: "Torna all'elenco" }).focus();
    await page.keyboard.press('Enter');
    await expect(page.getByRole('button', { name: 'Nuovo template' })).toBeFocused();
    await expect(page.getByRole('heading', { level: 3, name: 'Ripetute da tastiera' })).toBeVisible();
  });

  test('l\'editor con ripetizioni annidate, target e multisport non fa scorrere in orizzontale', async ({ page }) => {
    await mockTrainingPlan(page, { templates: [tri(2, 'Triathlon sprint'), run(1, 'Corsa a ripetute')] });
    await page.goto('/libreria');
    await page.getByRole('button', { name: 'Apri il template: Triathlon sprint' }).click();
    await expect(page.getByRole('region', { name: 'Segmento 2: transizione' })).toBeVisible();
    await expectNoHorizontalScroll(page);
    await page.getByRole('button', { name: "Torna all'elenco" }).click();

    await page.getByRole('button', { name: 'Apri il template: Corsa a ripetute' }).click();
    const step = page.getByRole('region', { name: 'Step 2.1' });
    await step.getByLabel('Target relativo').selectOption('percent');
    await step.getByLabel('Target assoluto').selectOption('range');
    await page.getByRole('button', { name: 'Aggiungi ripetizione a: Ripetizione 2' }).click();
    await expect(page.getByRole('region', { name: 'Ripetizione 2.3' })).toBeVisible();
    await expectNoHorizontalScroll(page);
    await page.getByRole('button', { name: 'Mostra la tabella dei valori' }).click();
    await expectNoHorizontalScroll(page);
  });

  test('multisport: un file FIT per segmento di sport e avvisi a parole', async ({ page }) => {
    const { requests } = await mockTrainingPlan(page, { templates: [tri(2, 'Triathlon sprint')], warnings: 'thresholds-missing,unresolved-target' });
    await page.goto('/libreria');
    await page.getByRole('button', { name: 'Apri il template: Triathlon sprint' }).click();
    const names: string[] = [];
    for (const label of ['Scarica FIT: segmento 1 (Nuoto)', 'Scarica FIT: segmento 3 (Bici)', 'Scarica FIT: segmento 5 (Corsa)']) {
      const downloading = page.waitForEvent('download');
      await page.getByRole('button', { name: label }).click();
      names.push((await downloading).suggestedFilename());
    }
    expect(names).toEqual(['allenamento-1.fit', 'allenamento-2.fit', 'allenamento-3.fit']);
    expect(requests.filter((r) => r.path.endsWith('/export.fit')).map((r) => r.search)).toEqual(['?segment=0', '?segment=1', '?segment=2']);
    await expect(page.getByText('Manca una soglia o una zona dell\'atleta, necessaria a convertire i target relativi.')).toBeVisible();
    await expect(page.getByText('Alcuni step hanno un target che non è stato possibile convertire')).toBeVisible();
    await expectNoHorizontalScroll(page);
  });

  test('errori per campo sul salvataggio e conflitto 409 con ricarica', async ({ page }) => {
    await mockTrainingPlan(page, { templates: [run(1, 'Corsa a ripetute')], invalidOnce: true, conflictOnce: true });
    await page.goto('/libreria');
    await page.getByRole('button', { name: 'Nuovo template' }).click();
    await page.getByRole('button', { name: 'Salva' }).click();
    await expect(page.getByLabel('Nome')).toHaveAttribute('aria-invalid', 'true');
    await expect(page.getByLabel('Nome')).toBeFocused();
    await expect(page.getByText('Questo campo è obbligatorio.')).toBeVisible();
    await expect(page.getByText('Il valore è fuori dai limiti ammessi.')).toBeVisible();
    await expect(page.getByText('TITOLO-DEL-SERVER')).toHaveCount(0);
    await expectNoHorizontalScroll(page);

    await page.getByRole('button', { name: "Torna all'elenco" }).click();
    await page.getByRole('button', { name: 'Apri il template: Corsa a ripetute' }).click();
    await page.getByLabel('Nome').fill('Corsa modificata');
    await page.getByRole('button', { name: 'Salva' }).click();
    await expect(page.getByText('è stato modificato altrove')).toBeVisible();
    await page.getByRole('button', { name: 'Ricarica la versione salvata' }).click();
    await expect(page.getByText('Versione salvata ricaricata.')).toBeVisible();
    await expect(page.getByLabel('Nome')).toHaveValue('Corsa a ripetute');
    await expectNoHorizontalScroll(page);
  });

  test('la barra in basso a 375 px mostra tutte le voci con le etichette per intero', async ({ page }, testInfo) => {
    test.skip(testInfo.project.name !== 'telefono-375', 'La barra in basso c\'è solo sotto i 768 px.');
    await mockTrainingPlan(page);
    await page.goto('/libreria');
    const nav = page.getByRole('navigation', { name: 'Navigazione in basso' });
    await expect(nav.getByRole('link')).toHaveCount(8);
    const truncated = await nav.getByRole('link').evaluateAll((links) =>
      links.flatMap((link) => {
        const label = link.querySelector('span');
        return label && label.scrollWidth > label.clientWidth ? [label.textContent ?? ''] : [];
      }),
    );
    expect(truncated).toEqual([]);
    await expectNoHorizontalScroll(page);
  });
});

test.describe('inglese', () => {
  test.use({ storageState: englishLight });

  test('testi in inglese e nessuno scorrimento orizzontale', async ({ page }) => {
    await mockTrainingPlan(page, { templates: [run(1, 'Intervals')] });
    await page.goto('/libreria');
    await expect(page.getByRole('heading', { level: 1, name: 'Workout library' })).toBeVisible();
    await page.getByRole('button', { name: 'Open the template: Intervals' }).click();
    await expect(page.getByRole('heading', { level: 3, name: 'Intensity profile preview' })).toBeVisible();
    await expect(page.getByRole('region', { name: 'Totals' })).toContainText('at least 1:30:00');
    await expect(page.getByRole('button', { name: 'Download FIT' })).toBeVisible();
    await expectNoHorizontalScroll(page);
  });

  test('la barra in basso a 375 px non tronca le etichette nemmeno in inglese', async ({ page }, testInfo) => {
    test.skip(testInfo.project.name !== 'telefono-375', 'La barra in basso c\'è solo sotto i 768 px.');
    await mockTrainingPlan(page);
    await page.goto('/libreria');
    const nav = page.getByRole('navigation', { name: 'Bottom navigation' });
    await expect(nav.getByRole('link')).toHaveCount(8);
    const truncated = await nav.getByRole('link').evaluateAll((links) =>
      links.flatMap((link) => {
        const label = link.querySelector('span');
        return label && label.scrollWidth > label.clientWidth ? [label.textContent ?? ''] : [];
      }),
    );
    expect(truncated).toEqual([]);
  });
});
