import { expect, test } from '@playwright/test';
import { horizontalOverflow, italianLight, mockSession, SESSION_PATH } from './support';

// Intestazione a riga unica con l'ingranaggio delle impostazioni (tema e lingua nel pannello). Gira a 375 px e a
// 1280 px (progetti di `playwright.config.ts`); le chiamate `/api/*` sono intercettate.

test.use({ storageState: italianLight });

test.describe('con la sessione', () => {
  test.beforeEach(async ({ page }) => {
    await page.route(
      (url) => url.pathname.startsWith('/api/') && url.pathname !== SESSION_PATH,
      (route) => route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ items: [], total: 0 }) }),
    );
    await mockSession(page);
  });

  test('una sola barra: titolo, utente, «Esci» e ingranaggio stanno sulla stessa riga', async ({ page }) => {
    await page.goto('/activities');
    const banner = page.getByRole('banner');
    await expect(banner.getByRole('button', { name: 'Impostazioni' })).toBeVisible();
    await expect(page.getByRole('group', { name: 'Tema' })).toHaveCount(0);
    await expect(page.getByRole('group', { name: 'Lingua' })).toHaveCount(0);
    const bounds = await banner.boundingBox();
    expect(bounds?.height ?? 999).toBeLessThanOrEqual(80);
    const centers = await Promise.all(
      [banner.getByText('Metrica'), banner.getByRole('button', { name: 'Esci' }), banner.getByRole('button', { name: 'Impostazioni' })].map(
        async (locator) => {
          const box = await locator.boundingBox();
          return (box?.y ?? 0) + (box?.height ?? 0) / 2;
        },
      ),
    );
    expect(Math.max(...centers) - Math.min(...centers)).toBeLessThanOrEqual(4);
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
  });

  test('il pannello si apre, sta nello schermo sopra la navigazione e non genera scorrimento', async ({ page }) => {
    await page.goto('/activities');
    const button = page.getByRole('button', { name: 'Impostazioni' });
    await button.click();
    await expect(button).toHaveAttribute('aria-expanded', 'true');
    const dialog = page.getByRole('dialog', { name: 'Impostazioni' });
    await expect(dialog).toBeVisible();
    await expect(dialog.getByRole('group', { name: 'Tema' })).toBeVisible();
    await expect(dialog.getByRole('group', { name: 'Lingua' })).toBeVisible();
    await expect(dialog).toHaveCSS('opacity', '1');
    const box = await dialog.boundingBox();
    const width = page.viewportSize()?.width ?? 0;
    expect(box?.x ?? -1).toBeGreaterThanOrEqual(0);
    expect((box?.x ?? 0) + (box?.width ?? 0)).toBeLessThanOrEqual(width);
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
    // Sopra la navigazione: il punto al centro del pannello appartiene al pannello.
    const onTop = await dialog.evaluate((el) => {
      const r = el.getBoundingClientRect();
      const hit = document.elementFromPoint(r.x + r.width / 2, r.y + r.height - 4);
      return el.contains(hit);
    });
    expect(onTop).toBe(true);
  });

  test('lingua e tema si cambiano dal pannello; resta aperto e il tema persiste', async ({ page }) => {
    await page.goto('/activities');
    await page.getByRole('button', { name: 'Impostazioni' }).click();
    const dialog = page.getByRole('dialog');
    await dialog.getByRole('group', { name: 'Lingua' }).getByRole('button', { name: 'English' }).click();
    await expect(page.getByRole('heading', { level: 1, name: 'Activities' })).toBeVisible();
    await dialog.getByRole('group', { name: 'Theme' }).getByRole('button', { name: 'Dark' }).click();
    await expect(page.locator('html')).toHaveClass(/dark/);
    await expect(page.getByRole('dialog', { name: 'Settings' })).toBeVisible();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
    await page.reload();
    await expect(page.locator('html')).toHaveClass(/dark/);
  });

  test('tastiera: focus dentro, Tab non esce, Esc chiude e riporta il focus', async ({ page }) => {
    await page.goto('/activities');
    const button = page.getByRole('button', { name: 'Impostazioni' });
    await button.focus();
    await page.keyboard.press('Enter');
    const dialog = page.getByRole('dialog');
    await expect(dialog).toBeVisible();
    await expect.poll(() => dialog.evaluate((el) => el.contains(document.activeElement))).toBe(true);
    for (let i = 0; i < 12; i += 1) {
      await page.keyboard.press('Tab');
      expect(await dialog.evaluate((el) => el.contains(document.activeElement))).toBe(true);
    }
    await page.keyboard.press('Escape');
    await expect(dialog).toHaveCount(0);
    await expect(button).toBeFocused();
  });

  test('il clic fuori chiude il pannello', async ({ page }) => {
    await page.goto('/activities');
    await page.getByRole('button', { name: 'Impostazioni' }).click();
    await expect(page.getByRole('dialog')).toBeVisible();
    // Fuori dal pannello (a 375 px il titolo della pagina può stare sotto di esso): angolo in basso a sinistra del contenuto.
    await page.mouse.click(8, 400);
    await expect(page.getByRole('dialog')).toHaveCount(0);
  });
});

test.describe('senza sessione (pagine pubbliche)', () => {
  test('Accedi: titolo e ingranaggio sulla stessa riga, con le stesse impostazioni', async ({ page }) => {
    await page.route(
      (url) => url.pathname.startsWith('/api/'),
      (route) => (new URL(route.request().url()).pathname === SESSION_PATH ? route.fulfill({ status: 401 }) : route.fulfill({ status: 200, contentType: 'application/json', body: '[]' })),
    );
    await page.goto('/accedi');
    const banner = page.getByRole('banner');
    await expect(banner.getByRole('button', { name: 'Esci' })).toHaveCount(0);
    await banner.getByRole('button', { name: 'Impostazioni' }).click();
    const dialog = page.getByRole('dialog', { name: 'Impostazioni' });
    await expect(dialog.getByRole('group', { name: 'Tema' })).toBeVisible();
    await expect(dialog.getByRole('group', { name: 'Lingua' })).toBeVisible();
    expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
    await page.keyboard.press('Escape');
    await expect(dialog).toHaveCount(0);
  });
});
