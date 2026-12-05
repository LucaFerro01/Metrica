import { expect, test, type Page, type Route } from '@playwright/test';
import { fulfillSession, horizontalOverflow, italianLight, SESSION_PATH } from './support';

// Pagine Accedi, Registrati e Profilo (T13) con tutte le chiamate `/api/*` intercettate: nessun servizio reale. Girano
// a 375 px e a 1280 px (progetti di `playwright.config.ts`); ogni pagina non deve scorrere in orizzontale.

test.use({ storageState: italianLight });

const darkTheme = {
  ...italianLight,
  origins: [
    {
      origin: 'http://localhost:5173',
      localStorage: [
        { name: 'metrica.language', value: 'it' },
        { name: 'metrica.theme', value: 'dark' },
      ],
    },
  ],
};

const ACCOUNT = {
  id: '11111111-1111-4111-8111-111111111111',
  displayName: 'Anna Rossi',
  email: 'anna@example.com',
  hasPassword: true,
  stravaLinked: false,
  stravaStatus: 'none',
};

interface Call {
  method: string;
  path: string;
  search: string;
  csrf: string | undefined;
  body: unknown;
}

interface MockOptions {
  authenticated?: boolean;
  strava?: boolean;
  login?: { status: number; code?: string };
  register?: { status: number; code?: string };
  account?: typeof ACCOUNT;
  unlink?: { status: number; code?: string };
}

function problem(route: Route, status: number, code: string) {
  return route.fulfill({
    status,
    contentType: 'application/problem+json',
    body: JSON.stringify({ type: `urn:metrica:problem:${code}`, title: 'TESTO-DEL-SERVER', status }),
  });
}

function json(route: Route, body: unknown, status = 200) {
  return route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
}

/**
 * Intercetta `/api/*` (solo percorsi che iniziano con `/api/`). Con `GET /api/bff/login` (navigazione a pagina intera
 * dopo l'accesso) la sessione diventa valida e il browser è reindirizzato a `next`, come farebbe il gateway.
 */
async function mockApi(page: Page, options: MockOptions = {}) {
  const calls: Call[] = [];
  let authenticated = options.authenticated ?? false;
  let account = options.account ?? ACCOUNT;
  await page.route(
    (url) => url.pathname.startsWith('/api/'),
    async (route) => {
      const request = route.request();
      const url = new URL(request.url());
      const body = request.postData() ? (JSON.parse(request.postData()!) as unknown) : undefined;
      calls.push({ method: request.method(), path: url.pathname, search: url.search, csrf: request.headers()['x-metrica-csrf'], body });
      const key = `${request.method()} ${url.pathname}`;
      switch (key) {
        case `GET ${SESSION_PATH}`:
          return authenticated ? fulfillSession(route) : route.fulfill({ status: 401 });
        case 'GET /api/bff/login':
          authenticated = true;
          return route.fulfill({ status: 302, headers: { location: url.searchParams.get('next') ?? '/' } });
        case 'POST /api/bff/logout':
          authenticated = false;
          return route.fulfill({ status: 204 });
        case 'GET /api/identity/external/providers':
          return json(route, { strava: options.strava ?? false });
        case 'POST /api/identity/account/login':
          return options.login && options.login.status >= 400
            ? problem(route, options.login.status, options.login.code ?? 'invalid-credentials')
            : route.fulfill({ status: 204 });
        case 'POST /api/identity/account/register':
          return options.register && options.register.status >= 400
            ? problem(route, options.register.status, options.register.code ?? 'email-in-use')
            : json(route, ACCOUNT, 201);
        case 'GET /api/identity/account/me':
          return json(route, account);
        case 'PUT /api/identity/account/profile':
          account = { ...account, displayName: (body as { displayName: string }).displayName };
          return json(route, account);
        case 'POST /api/identity/account/password':
        case 'POST /api/identity/account/logout':
          return route.fulfill({ status: 204 });
        case 'DELETE /api/identity/external/strava':
          if (options.unlink && options.unlink.status >= 400) return problem(route, options.unlink.status, options.unlink.code ?? 'strava-last-login');
          account = { ...account, stravaLinked: false, stravaStatus: 'none' };
          return route.fulfill({ status: 204 });
        case 'GET /api/ingestion/strava/sync':
          return json(route, { status: 'not_started', foundCount: 0, importedCount: 0, failedCount: 0, errorCode: null, lastSyncedAt: null, pausedUntil: null });
        case 'GET /api/activities':
          return json(route, { items: [], page: 1, pageSize: 20, total: 0 });
        default:
          if (url.pathname.startsWith('/api/identity/external/strava/')) {
            return route.fulfill({ status: 200, contentType: 'text/html', body: '<!doctype html><title>Strava</title><h1>Strava finto</h1>' });
          }
          return route.fulfill({ status: 404 });
      }
    },
  );
  return calls;
}

const posts = (calls: Call[]) => calls.filter((call) => call.method !== 'GET').map((call) => `${call.method} ${call.path}`);

test.describe('Registrati', () => {
  test('registrazione riuscita: dati inviati con l\'intestazione anti-CSRF, poi il login del gateway e la pagina richiesta', async ({ page }) => {
    const calls = await mockApi(page);
    await page.goto('/registrati?next=%2Factivities');
    await expect(page.getByRole('heading', { level: 1, name: 'Registrati' })).toBeVisible();
    await expect(page.getByRole('navigation')).toHaveCount(0);
    await expect(page.getByLabel('Password')).toHaveAccessibleDescription('Almeno 12 caratteri.');
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);

    await page.getByLabel('Email').fill('anna@example.com');
    await page.getByLabel('Nome').fill('Anna Rossi');
    await page.getByLabel('Password').fill('una password lunga');
    await page.getByRole('button', { name: 'Crea account' }).click();

    await expect(page).toHaveURL(/\/activities$/);
    await expect(page.getByRole('heading', { level: 1, name: 'Attività' })).toBeVisible();
    const register = calls.find((call) => call.path === '/api/identity/account/register');
    expect(register?.csrf).toBe('1');
    expect(register?.body).toEqual({ email: 'anna@example.com', displayName: 'Anna Rossi', password: 'una password lunga' });
    expect(calls.some((call) => call.path === '/api/bff/login' && call.search.includes('next=%2Factivities'))).toBe(true);
  });

  test('email già in uso: errore sul campo, senza il testo del server e senza scorrimento orizzontale', async ({ page }) => {
    await mockApi(page, { register: { status: 409, code: 'email-in-use' } });
    await page.goto('/registrati');
    await page.getByLabel('Email').fill('anna@example.com');
    await page.getByLabel('Nome').fill('Anna Rossi');
    await page.getByLabel('Password').fill('una password lunga');
    await page.getByRole('button', { name: 'Crea account' }).click();
    await expect(page.getByLabel('Email')).toHaveAccessibleDescription('Esiste già un account con questa email.');
    await expect(page.getByText('TESTO-DEL-SERVER')).toHaveCount(0);
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });
});

test.describe('Accedi', () => {
  test('accesso riuscito: login di identity, poi il login del gateway con `next`, poi la pagina richiesta', async ({ page }) => {
    const calls = await mockApi(page);
    await page.goto('/upload');
    await expect(page).toHaveURL(/\/accedi\?next=%2Fupload$/);
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
    await page.getByLabel('Email').fill('anna@example.com');
    await page.getByLabel('Password').fill('una password lunga');
    await page.getByRole('button', { name: 'Accedi' }).click();
    await expect(page).toHaveURL(/\/upload$/);
    await expect(page.getByRole('heading', { level: 1, name: 'Carica un file' })).toBeVisible();
    expect(posts(calls)).toEqual(['POST /api/identity/account/login']);
    expect(calls.find((call) => call.path === '/api/identity/account/login')?.csrf).toBe('1');
  });

  test('credenziali errate: errore generico, nessun testo del server, la password non resta nel campo', async ({ page }) => {
    await mockApi(page, { login: { status: 400, code: 'invalid-credentials' } });
    await page.goto('/accedi');
    await page.getByLabel('Email').fill('anna@example.com');
    await page.getByLabel('Password').fill('sbagliata sbagliata');
    await page.getByRole('button', { name: 'Accedi' }).click();
    await expect(page.getByRole('alert')).toHaveText('Email o password non corretti.');
    await expect(page.getByText('TESTO-DEL-SERVER')).toHaveCount(0);
    await expect(page.getByLabel('Password')).toHaveValue('');
    await expect(page).toHaveURL(/\/accedi$/);
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });

  test('troppi tentativi: messaggio dedicato', async ({ page }) => {
    await mockApi(page, { login: { status: 429, code: 'rate-limited' } });
    await page.goto('/accedi');
    await page.getByLabel('Email').fill('anna@example.com');
    await page.getByLabel('Password').fill('una password lunga');
    await page.getByRole('button', { name: 'Accedi' }).click();
    await expect(page.getByRole('alert')).toHaveText('Troppi tentativi. Riprova tra qualche minuto.');
  });

  test('un returnUrl ostile non porta fuori dal sito: si passa dal login del gateway', async ({ page }) => {
    const calls = await mockApi(page);
    await page.goto('/accedi?returnUrl=%2F%2Fevil.example');
    await page.getByLabel('Email').fill('anna@example.com');
    await page.getByLabel('Password').fill('una password lunga');
    await page.getByRole('button', { name: 'Accedi' }).click();
    await expect(page).toHaveURL(/localhost:5173\/activities$/);
    expect(calls.some((call) => call.path === '/api/bff/login')).toBe(true);
  });

  test('un returnUrl di identity valido riporta al punto di autorizzazione', async ({ page }) => {
    const calls = await mockApi(page);
    const authorize = '/api/identity/connect/authorize?client_id=metrica-gateway&state=abc';
    await page.route(
      (url) => url.pathname === '/api/identity/connect/authorize',
      (route) => route.fulfill({ status: 200, contentType: 'text/html', body: '<!doctype html><title>x</title><h1>Autorizzazione</h1>' }),
    );
    await page.goto(`/accedi?returnUrl=${encodeURIComponent(authorize)}`);
    await page.getByLabel('Email').fill('anna@example.com');
    await page.getByLabel('Password').fill('una password lunga');
    await page.getByRole('button', { name: 'Accedi' }).click();
    await expect(page.getByRole('heading', { name: 'Autorizzazione' })).toBeVisible();
    expect(new URL(page.url()).pathname + new URL(page.url()).search).toBe(authorize);
    expect(calls.some((call) => call.path === '/api/bff/login')).toBe(false);
  });

  test('«Accedi con Strava» compare solo se identity lo offre', async ({ page }) => {
    await mockApi(page, { strava: true });
    await page.goto('/accedi?next=%2Fupload');
    const link = page.getByRole('link', { name: 'Accedi con Strava' });
    await expect(link).toBeVisible();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
    await link.click();
    await expect(page.getByRole('heading', { name: 'Strava finto' })).toBeVisible();
    const url = new URL(page.url());
    expect(url.pathname).toBe('/api/identity/external/strava/start');
    expect(url.searchParams.get('returnUrl')).toBe('/api/bff/login?next=%2Fupload');
  });

  test('senza Strava il pulsante non c\'è', async ({ page }) => {
    const calls = await mockApi(page, { strava: false });
    await page.goto('/accedi');
    await expect.poll(() => calls.some((call) => call.path === '/api/identity/external/providers')).toBe(true);
    await expect(page.getByRole('heading', { level: 1, name: 'Accedi' })).toBeVisible();
    await expect(page.getByRole('link', { name: /Strava/ })).toHaveCount(0);
  });

  test('errori di Strava dall\'indirizzo', async ({ page }) => {
    await mockApi(page, { strava: true });
    await page.goto('/accedi?error=strava-unavailable');
    await expect(page.getByRole('alert')).toHaveText('Strava non è raggiungibile in questo momento. Riprova più tardi.');
    await page.goto('/accedi?error=strava-denied');
    await expect(page.getByRole('alert')).toHaveText("L'accesso con Strava non è stato completato.");
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });
});

test.describe('Profilo', () => {
  test('mostra il nome, è nella navigazione e non scorre in orizzontale', async ({ page }) => {
    await mockApi(page, { authenticated: true });
    await page.goto('/profilo');
    await expect(page.getByRole('heading', { level: 1, name: 'Profilo' })).toBeVisible();
    await expect(page.getByLabel('Nome visualizzato')).toHaveValue('Anna Rossi');
    await expect(page.getByText('anna@example.com')).toBeVisible();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
    const nav = page.getByRole('navigation', { name: page.viewportSize()!.width < 768 ? 'Navigazione in basso' : 'Barra laterale' });
    await expect(nav.getByRole('link', { name: 'Profilo' })).toHaveAttribute('aria-current', 'page');
  });

  test('collegamento Strava non riuscito: ?error= mostra il messaggio e ripulisce l’indirizzo', async ({ page }) => {
    await mockApi(page, { authenticated: true, strava: true });
    await page.goto('/profilo?error=strava-already-linked&x=evil');
    await expect(page.getByRole('alert')).toContainText('già in uso');
    await expect(page).toHaveURL(/\/profilo$/);
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });

  test('dati molto lunghi non allargano la pagina', async ({ page }) => {
    await mockApi(page, {
      authenticated: true,
      account: { ...ACCOUNT, displayName: 'N'.repeat(60), email: `${'a'.repeat(60)}@${'b'.repeat(60)}.example.com` },
    });
    await page.goto('/profilo');
    await expect(page.getByRole('heading', { level: 2, name: 'Account' })).toBeVisible();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });

  test('cambio password: a successo esce (gateway, poi identity) e riporta a /accedi con il messaggio', async ({ page }) => {
    const calls = await mockApi(page, { authenticated: true });
    await page.goto('/profilo');
    await page.getByLabel('Password attuale').fill('vecchia password lunga');
    await page.getByLabel('Nuova password').fill('nuova password lunga');
    await page.getByRole('button', { name: 'Cambia password' }).click();
    await expect(page).toHaveURL(/\/accedi\?notice=password-changed$/);
    await expect(page.getByText('Password cambiata. Accedi di nuovo con la nuova password.')).toBeVisible();
    expect(posts(calls)).toEqual([
      'POST /api/identity/account/password',
      'POST /api/bff/logout',
      'POST /api/identity/account/logout',
    ]);
    expect(calls.filter((call) => call.method === 'POST').every((call) => call.csrf === '1')).toBe(true);
    expect(page.url()).not.toContain('password lunga');
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });

  test('password attuale errata: errore sul campo', async ({ page }) => {
    await mockApi(page, { authenticated: true });
    await page.route(
      (url) => url.pathname === '/api/identity/account/password',
      (route) => problem(route, 400, 'current-password-wrong'),
    );
    await page.goto('/profilo');
    await page.getByLabel('Password attuale').fill('vecchia password lunga');
    await page.getByLabel('Nuova password').fill('nuova password lunga');
    await page.getByRole('button', { name: 'Cambia password' }).click();
    await expect(page.getByLabel('Password attuale')).toHaveAccessibleDescription('La password attuale non è corretta.');
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });

  test('cookie di identity scaduto (401 unauthenticated): porta a /accedi?next=%2Fprofilo', async ({ page }) => {
    await mockApi(page, { authenticated: true });
    await page.route(
      (url) => url.pathname === '/api/identity/account/me',
      (route) => problem(route, 401, 'unauthenticated'),
    );
    await page.goto('/profilo');
    await expect(page).toHaveURL(/\/accedi\?next=%2Fprofilo$/);
    await expect(page.getByRole('heading', { level: 1, name: 'Accedi' })).toBeVisible();
  });

  test('Strava disponibile e non collegato: «Collega Strava» è una navigazione verso link con ritorno al profilo', async ({ page }) => {
    await mockApi(page, { authenticated: true, strava: true });
    await page.goto('/profilo');
    await expect(page.getByText('Strava non è collegato.')).toBeVisible();
    await page.getByRole('link', { name: 'Collega Strava' }).click();
    await expect(page.getByRole('heading', { name: 'Strava finto' })).toBeVisible();
    const url = new URL(page.url());
    expect(url.pathname).toBe('/api/identity/external/strava/link');
    expect(url.searchParams.get('returnUrl')).toBe('/profilo');
  });

  test('Strava non disponibile: nessun pulsante di collegamento', async ({ page }) => {
    await mockApi(page, { authenticated: true, strava: false });
    await page.goto('/profilo');
    await expect(page.getByText(/non è disponibile al momento/)).toBeVisible();
    await expect(page.getByRole('link', { name: 'Collega Strava' })).toHaveCount(0);
  });

  test('Strava collegato: «Scollega» con l\'errore chiaro se è l\'unico accesso', async ({ page }) => {
    await mockApi(page, {
      authenticated: true,
      strava: true,
      account: { ...ACCOUNT, stravaLinked: true, stravaStatus: 'active', hasPassword: false, email: null as unknown as string },
      unlink: { status: 409, code: 'strava-last-login' },
    });
    await page.goto('/profilo');
    await expect(page.getByRole('heading', { level: 2, name: 'Aggiungi email e password' })).toBeVisible();
    await page.getByRole('button', { name: 'Scollega Strava' }).click();
    await expect(page.getByRole('alert')).toHaveText(
      'Strava è il tuo unico modo di accedere: aggiungi prima email e password.',
    );
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });
});

test.describe('tema scuro', () => {
  test.use({ storageState: darkTheme });

  test('Accedi, Registrati e Profilo non scorrono in orizzontale e usano il tema scuro', async ({ page }) => {
    await mockApi(page, { authenticated: true, strava: true });
    await page.goto('/profilo');
    await expect(page.getByRole('heading', { level: 1, name: 'Profilo' })).toBeVisible();
    await expect(page.locator('html')).toHaveClass(/dark/);
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
    await page.goto('/registrati');
    await expect(page.getByRole('heading', { level: 1, name: 'Registrati' })).toBeVisible();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
    await page.goto('/accedi');
    await expect(page.getByRole('link', { name: 'Accedi con Strava' })).toBeVisible();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });
});
