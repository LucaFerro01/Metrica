import { randomBytes, randomUUID } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { expect, test, type APIRequestContext, type BrowserContext, type Page } from '@playwright/test';
import { italianLight, reachActivityLink } from './support';

// Prova sullo STACK VERO: Vite (5173) → gateway (5080) → ingestion (5081) → NATS → activities (5082) → PostgreSQL.
// Nessuna intercettazione di rete. Si salta salvo `E2E_REAL=1` e richiede lo stack già avviato (vedi README di `web`):
//   $env:E2E_REAL = '1'; pnpm -C src/web test:e2e real-stack
// Gira solo nel progetto desktop (una sola volta): ogni esecuzione carica file diversi (UUID nel creator),
// quindi non confligge con i dati già presenti nel database di sviluppo, ma ne aggiunge TRE a ogni esecuzione
// (il GPX del test «accepted/duplicate», quello dell'AC-001 e quello con data del 2020), più uno per il test di
// uscita e isolamento (T15: AC-001, AC-003, AC-004 con email vera).
//
// L'accesso è quello VERO (T15): un utente di prova nasce dalla pagina /registrati con un'email unica
// `…@example.com` e una password generata a runtime (mai scritta nel repository); le chiamate dirette all'API
// passano dal contesto del browser (`page.request`), quindi con il suo cookie di sessione. Il limite di
// registrazione/accesso è di 10 richieste al minuto per IP (REQ-025): i test sono in serie e ne usano pochissime.

const SAMPLE = fileURLToPath(
  new URL('../../../services/ingestion/tests/Metrica.Ingestion.Tests/Samples/run.gpx', import.meta.url),
);
const SAMPLE_CREATOR = 'creator="Metrica test sample"';

test.skip(process.env.E2E_REAL !== '1', 'prova sullo stack reale: impostare E2E_REAL=1 con lo stack avviato');
test.use({ storageState: italianLight });
test.describe.configure({ mode: 'serial' });

// Una sola esecuzione: nel progetto desktop (1280 px), non in quello a 375 px.
test.skip(({ viewport }) => (viewport?.width ?? 0) < 768, 'una sola esecuzione: nel progetto desktop');

interface TestUser {
  email: string;
  name: string;
  password: string;
}

/** Utente di prova unico: email `@example.com` casuale, password generata a runtime (non sta nel repository). */
function newUser(label: string): TestUser {
  const id = randomUUID().slice(0, 8);
  return {
    email: `e2e-${label}-${id}-${Date.now()}@example.com`,
    name: `Prova ${label} ${id}`,
    password: randomBytes(18).toString('base64url'), // 24 caratteri: sopra il minimo di 12 (REQ-003)
  };
}

/** Registrazione dalla pagina vera /registrati: la sessione si apre da sola e si torna a una pagina dell'app. */
async function registerFromUi(page: Page, user: TestUser): Promise<void> {
  await page.goto('/registrati');
  await page.getByLabel('Email', { exact: true }).fill(user.email);
  await page.getByLabel('Nome', { exact: true }).fill(user.name);
  await page.getByLabel('Password', { exact: true }).fill(user.password);
  await page.getByRole('button', { name: 'Crea account' }).click();
  await expect(page.getByTitle(user.name)).toBeVisible({ timeout: 20_000 }); // il nome sta nel menu (con un prefisso nascosto)
}

/** Accesso dalla pagina vera /accedi (si può arrivare con `?next=`: dopo l'accesso si torna lì). */
async function signInFromUi(page: Page, user: TestUser): Promise<void> {
  await page.getByLabel('Email', { exact: true }).fill(user.email);
  await page.getByLabel('Password', { exact: true }).fill(user.password);
  await page.getByRole('button', { name: 'Accedi', exact: true }).click();
}

/**
 * AC-003 / REQ-018: nessun token raggiunge il JavaScript. `document.cookie`, `localStorage` e `sessionStorage`
 * non contengono JWT (`eyJ`), né access/refresh token, né la password; i cookie del contesto sono tutti `HttpOnly`
 * e ce n'è almeno uno (la sessione del gateway).
 */
async function expectNoTokensInBrowser(page: Page, context: BrowserContext, user: TestUser): Promise<void> {
  /* eslint-disable no-restricted-properties -- qui si LEGGE lo storage del browser per provare che è privo di token (non è codice dell'app) */
  const visible = await page.evaluate(() => ({
    cookie: document.cookie,
    local: JSON.stringify(Object.fromEntries(Object.entries(window.localStorage))),
    session: JSON.stringify(Object.fromEntries(Object.entries(window.sessionStorage))),
  }));
  expect(visible.cookie).toBe(''); // la sessione è HttpOnly: JavaScript non vede alcun cookie
  for (const [where, text] of Object.entries(visible)) {
    expect(text, `${where} non deve contenere token`).not.toMatch(/eyJ/);
    expect(text, `${where} non deve contenere token`).not.toMatch(/access[_-]?token|refresh[_-]?token|id[_-]?token/i);
    expect(text, `${where} non deve contenere la password`).not.toContain(user.password);
  }
  const cookies = await context.cookies();
  expect(cookies.length).toBeGreaterThan(0);
  for (const cookie of cookies) {
    expect(cookie.httpOnly, `il cookie ${cookie.name} deve essere HttpOnly`).toBe(true);
    expect(cookie.value).not.toMatch(/^eyJ/);
  }
}

let context: BrowserContext;
let page: Page;
let userA: TestUser;

test.beforeAll(async ({ browser }) => {
  context = await browser.newContext({ storageState: italianLight, baseURL: 'http://localhost:5173' });
  page = await context.newPage();
  userA = newUser('a');
  await registerFromUi(page, userA);
});

test.afterAll(async () => {
  await context.close();
});

async function activitiesTotal(request: APIRequestContext): Promise<number> {
  const response = await request.get('/api/activities?pageSize=1');
  expect(response.status()).toBe(200);
  const body = (await response.json()) as { total: number };
  return body.total;
}

/**
 * Il GPX di esempio con un `creator` unico: contenuto (e quindi SHA-256) diverso a ogni esecuzione.
 * `year`: se indicato, le date della traccia (nel campione 2024-05-01) si spostano a quell'anno (es. 2020).
 */
function uniqueGpx(year?: number): Buffer {
  let text = readFileSync(SAMPLE, 'utf8');
  expect(text).toContain(SAMPLE_CREATOR);
  text = text.replace(SAMPLE_CREATOR, `creator="Metrica e2e ${randomUUID()}"`);
  if (year !== undefined) {
    expect(text).toContain('2024-05-01');
    text = text.replaceAll('2024-05-01', `${year}-03-01`);
  }
  return Buffer.from(text, 'utf8');
}

interface ListedActivity {
  id: string;
  externalId: string;
  sport: string;
  startTime: string;
  distanceMeters: number;
  elapsedSeconds: number;
}

/** Carica un file dalla pagina Carica e restituisce l'esito vero del server (202 con l'externalId). */
async function uploadFromUi(page: Page, name: string, buffer: Buffer): Promise<string> {
  await page.goto('/upload');
  await page.getByLabel('Scegli un file').setInputFiles({ name, mimeType: 'application/gpx+xml', buffer });
  const uploadResponse = page.waitForResponse(
    (response) => response.url().endsWith('/api/ingestion/uploads') && response.request().method() === 'POST',
  );
  await page.getByRole('button', { name: 'Invia file' }).click();
  const response = await uploadResponse;
  expect(response.status()).toBe(202);
  const body = (await response.json()) as { externalId: string };
  expect(body.externalId).toMatch(/^[0-9a-f]{64}$/);
  await expect(page.getByRole('status')).toContainText('File caricato: è in elaborazione.', { timeout: 15_000 });
  return body.externalId;
}

/** L'attività importata con questo externalId, cercata con il filtro esatto (DEC-017); `null` se non c'è ancora. */
async function findByExternalId(request: APIRequestContext, externalId: string): Promise<ListedActivity | null> {
  const response = await request.get(`/api/activities?externalId=${externalId}&pageSize=1`);
  expect(response.status()).toBe(200);
  const body = (await response.json()) as { items: ListedActivity[] };
  return body.items[0] ?? null;
}

test("AC-001 (identity): dopo la registrazione c'è l'elenco vuoto, il nome nel menu e nessun token nel browser", async () => {
  await page.goto('/activities');
  await expect(page.getByTitle(userA.name)).toBeVisible();
  await expect(page.getByText('Nessuna attività: carica un file')).toBeVisible({ timeout: 15_000 });
  expect(await activitiesTotal(page.request)).toBe(0);
  const session = await page.request.get('/api/bff/session');
  expect(session.status()).toBe(200);
  expect(((await session.json()) as { displayName: string }).displayName).toBe(userA.name);
  await expectNoTokensInBrowser(page, context, userA); // AC-003 (parte «dopo l'accesso»)
});

test('GPX valido: accepted, l\'attività arriva in activities; di nuovo: duplicate', async () => {
  const request = page.request;
  const before = await activitiesTotal(request);
  const buffer = uniqueGpx();
  const file = { name: 'corsa-reale.gpx', mimeType: 'application/gpx+xml', buffer };

  await page.goto('/upload');
  await page.getByLabel('Scegli un file').setInputFiles(file);
  // L'externalId lo restituisce il server (SHA-256 minuscolo del contenuto): lo si legge dalla risposta vera.
  const uploadResponse = page.waitForResponse(
    (response) => response.url().endsWith('/api/ingestion/uploads') && response.request().method() === 'POST',
  );
  await page.getByRole('button', { name: 'Invia file' }).click();
  const response = await uploadResponse;
  expect(response.status()).toBe(202);
  const body = (await response.json()) as { externalId: string; uploadId: string; status: string };
  expect(body.status).toBe('accepted');
  expect(body.externalId).toMatch(/^[0-9a-f]{64}$/);
  await expect(page.getByRole('status')).toContainText('File caricato: è in elaborazione.', { timeout: 15_000 });
  await expect(page.getByRole('alert')).toHaveCount(0);

  // Catena fino a activities (NATS): il totale cresce. Nessuna attesa fissa: polling con scadenza.
  await expect.poll(() => activitiesTotal(request), { timeout: 30_000 }).toBeGreaterThan(before);

  // Stesso file di nuovo: duplicato, nessuna nuova attività.
  await page.getByLabel('Scegli un file').setInputFiles(file);
  await page.getByRole('button', { name: 'Invia file' }).click();
  await expect(page.getByRole('status')).toContainText('Questo file era già stato caricato.', { timeout: 15_000 });
  // `>= before + 1`: il duplicato non aggiunge nulla, ma un altro caricamento concorrente (anche di un altro
  // utente di sviluppo sullo stesso database) potrebbe far crescere il totale; l'unicità del file è già provata
  // dal messaggio «duplicate». Il controllo esatto (`=== before + 1`) sarebbe fragile.
  expect(await activitiesTotal(request)).toBeGreaterThanOrEqual(before + 1);
});

test('GPX non ben formato: 422 con messaggio tradotto', async () => {
  await page.goto('/upload');
  await page.getByLabel('Scegli un file').setInputFiles({
    name: 'rotto.gpx',
    mimeType: 'application/gpx+xml',
    buffer: Buffer.from('<gpx version="1.1"><trk><trkseg><trkpt lat="45.0" lon="7.5"', 'utf8'),
  });
  await page.getByRole('button', { name: 'Invia file' }).click();
  await expect(page.getByRole('alert')).toHaveText("Il file non contiene un'attività GPX o FIT valida.", {
    timeout: 15_000,
  });
  await expect(page.getByRole('status')).not.toContainText('caricato');
});

test("Caricamento (AC-001 dell'import): dopo l'upload l'attività compare in elenco entro pochi secondi, con i suoi dati, e il dettaglio si apre", async () => {
  const request = page.request;
  const externalId = await uploadFromUi(page, 'corsa-ac001.gpx', uniqueGpx());
  await page.getByRole('link', { name: 'Vai alle attività' }).click();
  await expect(page).toHaveURL(/\/activities$/);
  const table = page.getByRole('table', { name: 'Elenco delle attività' });
  await expect(table).toBeVisible({ timeout: 15_000 });

  // La riga «in elaborazione» (se l'importazione non è già finita) lascia il posto all'attività vera.
  await expect.poll(async () => (await findByExternalId(request, externalId)) !== null, { timeout: 15_000 }).toBe(true);
  const activity = await findByExternalId(request, externalId);
  expect(activity).not.toBeNull();
  await expect(page.getByText('In elaborazione…')).toHaveCount(0, { timeout: 20_000 }); // l'upload esce dallo store
  const link = await reachActivityLink(page, activity?.id ?? 'mancante');

  // Data, sport, distanza e durata nella riga (valori reali del campione: corsa del 2024, un minuto).
  const row = table.getByRole('row').filter({ has: page.locator(`a[href^="/activities/${activity?.id}"]`) });
  await expect(row).toContainText('Corsa');
  await expect(row).toContainText('2024');
  await expect(row).toContainText(/\d+(?:[.,]\d+)?\s(?:m|km)/);
  await expect(row).toContainText('1:00');

  // Il dettaglio si apre dal link e mostra il riepilogo.
  await link.click();
  await expect(page.getByRole('heading', { level: 1, name: 'Corsa' })).toBeVisible();
  await expect(page.getByText('Distanza', { exact: true })).toBeVisible();
  await expect(page.getByText('FC media', { exact: true })).toBeVisible();
  await expect(page.getByRole('alert')).toHaveCount(0);
  expect(await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(0);
});

test('un file con data vecchia (2020) compare comunque: la riga «in elaborazione» si risolve con externalId', async () => {
  const request = page.request;
  const externalId = await uploadFromUi(page, 'corsa-2020.gpx', uniqueGpx(2020));
  await page.getByRole('link', { name: 'Vai alle attività' }).click();
  await expect(page.getByRole('table', { name: 'Elenco delle attività' })).toBeVisible({ timeout: 15_000 });

  // La riga «in elaborazione» scompare (l'upload esce dallo store) quando il server ha importato il file.
  await expect(page.getByText('In elaborazione…')).toHaveCount(0, { timeout: 20_000 });
  await expect(page.getByText('Ancora in elaborazione.')).toHaveCount(0);

  // L'attività esiste, con la data del 2020 (ordinata per data di inizio, non per momento di caricamento).
  const activity = await findByExternalId(request, externalId);
  expect(activity?.startTime).toMatch(/^2020-03-01/);

  // E si raggiunge dall'elenco (con pochi dati è nella prima pagina, altrimenti si scorrono le pagine).
  const link = await reachActivityLink(page, activity?.id ?? 'mancante');
  await link.click();
  await expect(page.getByRole('heading', { level: 1, name: 'Corsa' })).toBeVisible();
});

test("uscita (AC-011/AC-003): /api/* risponde 401, le pagine portano all'accesso e dopo l'accesso si torna alla pagina richiesta", async () => {
  await page.goto('/activities');
  await page.getByRole('button', { name: 'Esci' }).click();
  await expect(page).toHaveURL(/\/accedi/, { timeout: 15_000 });
  expect((await page.request.get('/api/activities')).status()).toBe(401);
  expect((await page.request.get('/api/bff/session')).status()).toBe(401);

  // Qualsiasi pagina protetta porta all'accesso, con `next` per tornarci.
  await page.goto('/activities');
  await expect(page).toHaveURL(/\/accedi\?.*next=/, { timeout: 15_000 });
  await signInFromUi(page, userA);
  await expect(page).toHaveURL(/\/activities$/, { timeout: 20_000 });
  await expect(page.getByTitle(userA.name)).toBeVisible();
  expect((await page.request.get('/api/activities?pageSize=1')).status()).toBe(200);
  await expectNoTokensInBrowser(page, context, userA);
});

test('isolamento (AC-004): un secondo utente non vede i dati del primo, nemmeno con userId o intestazioni ostili', async ({ browser }) => {
  const mine = await page.request.get('/api/activities?pageSize=1');
  const first = ((await mine.json()) as { items: ListedActivity[]; total: number });
  expect(first.total).toBeGreaterThan(0);
  const activity = first.items[0];
  const userId = ((await (await page.request.get('/api/bff/session')).json()) as { userId: string }).userId;
  expect((await page.request.get(`/api/activities/${activity.id}`)).status()).toBe(200);

  const otherContext = await browser.newContext({ storageState: italianLight, baseURL: 'http://localhost:5173' });
  try {
    const other = await otherContext.newPage();
    const userB = newUser('b');
    await registerFromUi(other, userB);
    await other.goto('/activities');
    await expect(other.getByText('Nessuna attività: carica un file')).toBeVisible({ timeout: 15_000 });

    const list = await other.request.get('/api/activities?pageSize=50');
    expect(list.status()).toBe(200);
    expect(((await list.json()) as { total: number }).total).toBe(0);
    expect((await other.request.get(`/api/activities/${activity.id}`)).status()).toBe(404);

    // `userId` e intestazioni di identità ostili non cambiano nulla (il gateway le scarta).
    const hostile = await other.request.get(`/api/activities?userId=${userId}&pageSize=50`, {
      headers: { 'X-User-Id': userId },
    });
    expect(((await hostile.json()) as { total: number }).total).toBe(0);
    expect((await other.request.get(`/api/activities/${activity.id}?userId=${userId}`, { headers: { 'X-User-Id': userId } })).status()).toBe(404);

    // E il dettaglio dell'altro utente, aperto dal browser, non mostra i dati del primo.
    await other.goto(`/activities/${activity.id}`);
    await expect(other.getByRole('heading', { level: 1, name: 'Corsa' })).toHaveCount(0);
    await expectNoTokensInBrowser(other, otherContext, userB);
  } finally {
    await otherContext.close();
  }

  // Il primo utente ha ancora tutto.
  expect(await activitiesTotal(page.request)).toBe(first.total);
});
