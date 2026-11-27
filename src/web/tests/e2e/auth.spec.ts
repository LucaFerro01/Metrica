import { expect, test, type Page } from '@playwright/test';
import { fulfillSession, horizontalOverflow, italianLight, SESSION_PATH } from './support';

// Sessione, guardia delle rotte e uscita (T12) con tutte le chiamate `/api/*` intercettate: nessun servizio
// reale. Girano a 375 px e a 1280 px (progetti di `playwright.config.ts`). Le pagine di accesso, registrazione e profilo sono in `identity-pages.spec.ts` (T13).

test.use({ storageState: italianLight });

interface Call {
  method: string;
  path: string;
  csrf: string | undefined;
}

/** Intercetta `/api/*` (solo percorsi che iniziano con `/api/`): sessione secondo `authenticated`, resto 204 o JSON. */
async function mockApi(page: Page, { authenticated, activitiesStatus = 200 }: { authenticated: boolean; activitiesStatus?: number }) {
  const calls: Call[] = [];
  await page.route(
    (url) => url.pathname.startsWith('/api/'),
    async (route) => {
      const request = route.request();
      const path = new URL(request.url()).pathname;
      calls.push({ method: request.method(), path, csrf: request.headers()['x-metrica-csrf'] });
      if (path === SESSION_PATH) {
        return authenticated ? fulfillSession(route) : route.fulfill({ status: 401 });
      }
      if (path === '/api/activities') {
        return activitiesStatus === 200
          ? route.fulfill({
              status: 200,
              contentType: 'application/json',
              body: JSON.stringify({ items: [], page: 1, pageSize: 20, total: 0 }),
            })
          : route.fulfill({ status: activitiesStatus });
      }
      if (path === '/api/ingestion/uploads') {
        return route.fulfill({
          status: 202,
          contentType: 'application/json',
          body: JSON.stringify({ uploadId: '11111111-2222-3333-4444-555555555555', externalId: 'f'.repeat(64), status: 'accepted' }),
        });
      }
      return route.fulfill({ status: 204 });
    },
  );
  return calls;
}

test.describe('senza sessione', () => {
  test('una pagina protetta porta a /accedi?next=<percorso> senza scorrimento orizzontale', async ({ page }) => {
    const calls = await mockApi(page, { authenticated: false });
    await page.goto('/activities?page=2');
    await expect(page).toHaveURL(/\/accedi\?next=%2Factivities%3Fpage%3D2$/);
    await expect(page.getByRole('heading', { level: 1, name: 'Accedi' })).toBeVisible();
    await expect(page.getByRole('navigation')).toHaveCount(0);
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
    // Dei dati dell'utente non si è chiesto nulla: solo la sessione e, dalla pagina di accesso, i provider (T13).
    expect(calls.map((call) => call.path).sort()).toEqual(['/api/identity/external/providers', SESSION_PATH].sort());
  });

  test('un percorso sconosciuto porta comunque all\'accesso', async ({ page }) => {
    await mockApi(page, { authenticated: false });
    await page.goto('/non-esiste');
    await expect(page).toHaveURL(/\/accedi\?next=%2Fnon-esiste$/);
  });

  test('un `next` ostile viene scartato', async ({ page }) => {
    await mockApi(page, { authenticated: false });
    await page.goto('/accedi?next=%2F%2Fevil.example');
    await expect(page).toHaveURL(/\/accedi$/);
    await expect(page.getByRole('heading', { level: 1, name: 'Accedi' })).toBeVisible();
  });
});

test.describe('con la sessione', () => {
  test('mostra il nome dell\'utente e «Esci» senza scorrimento orizzontale', async ({ page }) => {
    await mockApi(page, { authenticated: true });
    await page.goto('/activities');
    await expect(page.getByRole('heading', { level: 1, name: 'Attività' })).toBeVisible();
    await expect(page.getByRole('banner')).toContainText('Anna Rossi');
    await expect(page.getByRole('button', { name: 'Esci' })).toBeVisible();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });

  test('un 401 a metà riporta all\'accesso', async ({ page }) => {
    await mockApi(page, { authenticated: true, activitiesStatus: 401 });
    await page.goto('/activities');
    await expect(page).toHaveURL(/\/accedi\?next=%2Factivities$/);
    await expect(page.getByRole('heading', { level: 1, name: 'Accedi' })).toBeVisible();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });

  test('«Esci» chiama le due uscite in ordine, con l\'intestazione anti-CSRF, e porta a /accedi', async ({ page }) => {
    const calls = await mockApi(page, { authenticated: true });
    await page.goto('/activities');
    await page.getByRole('button', { name: 'Esci' }).click();
    await expect(page).toHaveURL(/\/accedi$/);
    const posts = calls.filter((call) => call.method === 'POST');
    expect(posts.map((call) => [call.path, call.csrf])).toEqual([
      ['/api/bff/logout', '1'],
      ['/api/identity/account/logout', '1'],
    ]);
    expect(calls.filter((call) => call.method === 'GET').every((call) => call.csrf === undefined)).toBe(true);
  });

  test('l\'upload invia l\'intestazione anti-CSRF', async ({ page }) => {
    const calls = await mockApi(page, { authenticated: true });
    await page.goto('/upload');
    await page
      .getByLabel('Scegli un file')
      .setInputFiles({ name: 'corsa.gpx', mimeType: 'application/gpx+xml', buffer: Buffer.from('<gpx version="1.1"></gpx>') });
    await page.getByRole('button', { name: 'Invia file' }).click();
    await expect.poll(() => calls.find((call) => call.path === '/api/ingestion/uploads')?.csrf).toBe('1');
  });
});
