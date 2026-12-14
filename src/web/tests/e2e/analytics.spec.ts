import { expect, test, type Page, type Route } from '@playwright/test';
import { horizontalOverflow, italianLight, mockSession } from './support';

// Pagina Analisi (T17) con l'API simulata: nessun servizio reale (`page.route`). Girano a 375 px e a 1280 px (progetti di
// `playwright.config.ts`), in italiano e in inglese. Tutti i valori sono sintetici.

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

function bands(count: number, limits: (number | null)[], pace: boolean) {
  return Array.from({ length: count }, (_, i) => ({
    number: i + 1,
    name: `zona-${i + 1}`,
    lowerBound: i === 0 ? (pace ? null : 0) : limits[i - 1],
    upperBound: i === count - 1 ? null : limits[i],
  }));
}

const PROFILE = {
  asOf: '2026-12-10',
  kinds: [
    { kind: 'hr_max', unit: 'bpm', inForce: { id: id(1), kind: 'hr_max', validFrom: '2026-01-01', valueNumber: 190, valueText: null }, history: [{ id: id(1), kind: 'hr_max', validFrom: '2026-01-01', valueNumber: 190, valueText: null }] },
    { kind: 'hr_rest', unit: 'bpm', inForce: null, history: [] },
    { kind: 'ftp', unit: 'W', inForce: { id: id(2), kind: 'ftp', validFrom: '2026-03-15', valueNumber: 240, valueText: null }, history: [{ id: id(2), kind: 'ftp', validFrom: '2026-03-15', valueNumber: 240, valueText: null }] },
    { kind: 'run_threshold_pace', unit: 'm/s', inForce: { id: id(3), kind: 'run_threshold_pace', validFrom: '2026-02-01', valueNumber: 4, valueText: null }, history: [{ id: id(3), kind: 'run_threshold_pace', validFrom: '2026-02-01', valueNumber: 4, valueText: null }] },
    { kind: 'css', unit: 'm/s', inForce: null, history: [] },
    { kind: 'weight', unit: 'kg', inForce: { id: id(4), kind: 'weight', validFrom: '2026-03-15', valueNumber: 70.5, valueText: null }, history: [{ id: id(4), kind: 'weight', validFrom: '2026-03-15', valueNumber: 70.5, valueText: null }] },
    { kind: 'height', unit: 'cm', inForce: null, history: [] },
    { kind: 'birth_date', unit: null, inForce: null, history: [] },
    { kind: 'sex', unit: null, inForce: null, history: [] },
  ],
  pendingProposals: [
    {
      id: id(900),
      kind: 'ftp',
      value: 250,
      confidence: 'medium',
      status: 'pending',
      explanation: { method: 'ftp-95pct-20min', best20min: 263, 'best-date': '2026-11-20', 'window-days': 90 },
      createdAt: '2026-12-01T10:00:00+00:00',
      decidedAt: null,
    },
  ],
};

const ZONES = {
  on: '2026-12-10',
  metrics: [
    { metric: 'hr', unit: 'bpm', sports: ['run', 'ride'], source: 'default', method: 'hr-karvonen-5', omittedReason: null, zones: bands(5, [120, 130, 140, 150], false) },
    { metric: 'power', unit: 'W', sports: ['ride'], source: 'custom', method: 'custom', omittedReason: null, zones: bands(7, [110, 150, 180, 210, 240, 300], false) },
    { metric: 'run_pace', unit: 's/km', sports: ['run'], source: 'default', method: 'run-pace-friel-5', omittedReason: null, zones: bands(5, [330, 300, 280, 260], true) },
    { metric: 'swim_pace', unit: 's/100m', sports: ['swim'], source: 'default', method: null, omittedReason: 'missing-threshold', zones: null },
  ],
};

interface Options {
  recomputing?: boolean;
  profileStatus?: number;
}

async function mockAnalytics(page: Page, options: Options = {}) {
  await mockSession(page);
  const puts: string[] = [];
  await page.route('**/api/analytics/**', async (route) => {
    const url = new URL(route.request().url());
    const path = url.pathname.replace('/api/analytics', '');
    const method = route.request().method();
    if (method === 'GET' && path === '/profile') {
      if (options.profileStatus) return json(route, { type: 'urn:metrica:problem:internal-error', title: 'x', status: options.profileStatus }, options.profileStatus);
      return json(route, PROFILE);
    }
    if (method === 'GET' && path === '/zones') return json(route, ZONES);
    if (method === 'GET' && path === '/load/settings') return json(route, { ctlDays: 42, atlDays: 7 });
    if (method === 'GET' && path === '/status') {
      return json(route, { state: options.recomputing ? 'recomputing' : 'idle', openJobs: options.recomputing ? 1 : 0, algorithmVersion: 1 });
    }
    if (method === 'PUT' && path === '/profile/values') {
      puts.push(route.request().postData() ?? '');
      return json(route, { id: id(50), kind: 'weight', validFrom: '2026-12-10', valueNumber: 71.3, valueText: null }, 201);
    }
    return json(route, { type: 'urn:metrica:problem:not-found', title: 'x', status: 404 }, 404);
  });
  return { puts };
}

async function expectNoHorizontalScroll(page: Page) {
  expect(await horizontalOverflow(page)).toBeLessThanOrEqual(0);
}

test.describe('italiano', () => {
  test.use({ storageState: italianLight });

  test('pagina completa: sezioni, valori, proposte, zone e costanti, senza scorrimento orizzontale', async ({ page }) => {
    await mockAnalytics(page);
    await page.goto('/analisi');
    await expect(page.getByRole('heading', { level: 1, name: 'Analisi' })).toBeVisible();
    await expect(page.getByRole('region', { name: 'Profilo fisiologico' })).toBeVisible();
    await expect(page.getByRole('article', { name: 'FTP (soglia di potenza)', exact: true })).toBeVisible();
    await expect(page.getByRole('article', { name: 'Soglia di ritmo in corsa' }).getByText('= 4:10 min/km', { exact: true })).toBeVisible();
    await expect(page.getByRole('region', { name: 'Soglie proposte' })).toBeVisible();
    await expect(page.getByRole('table', { name: 'Zone: Frequenza cardiaca' })).toBeVisible();
    await expect(page.getByText('Mancano le soglie necessarie').first()).toBeVisible();
    await expect(page.getByLabel('Costante CTL (giorni)')).toHaveValue('42');
    await expectNoHorizontalScroll(page);
  });

  test('moduli aperti (valore, limiti) non fanno scorrere in orizzontale', async ({ page }) => {
    await mockAnalytics(page);
    await page.goto('/analisi');
    await page.getByRole('button', { name: 'Aggiungi valore: Soglia di ritmo in corsa' }).click();
    await page.getByLabel('Valore (m/s)').fill('3,2');
    await expect(page.getByText('= 5:13 min/km').last()).toBeVisible();
    await page.getByRole('button', { name: 'Modifica i limiti: Ritmo in corsa' }).click();
    await expect(page.getByRole('group', { name: 'Limiti: Ritmo in corsa' })).toBeVisible();
    await expectNoHorizontalScroll(page);
  });

  test('aggiunta di un valore: errore di validazione sul campo, poi salvataggio con il corpo giusto', async ({ page }) => {
    const { puts } = await mockAnalytics(page);
    await page.goto('/analisi');
    await page.getByRole('button', { name: 'Aggiungi valore: Peso' }).click();
    const form = page.getByRole('group', { name: 'Valore: Peso' });
    await form.getByLabel('Valore (kg)').fill('70000');
    await form.getByRole('button', { name: 'Salva' }).click();
    await expect(form.getByLabel('Valore (kg)')).toHaveAttribute('aria-invalid', 'true');
    await expect(form.getByLabel('Valore (kg)')).toBeFocused();
    expect(puts).toHaveLength(0);
    await form.getByLabel('Valore (kg)').fill('71,3');
    await form.getByRole('button', { name: 'Salva' }).click();
    await expect(page.getByText('Valore salvato.')).toBeVisible();
    expect(puts).toHaveLength(1);
    expect(JSON.parse(puts[0]!)).toMatchObject({ kind: 'weight', value: 71.3 });
    await expectNoHorizontalScroll(page);
  });

  test('dati in aggiornamento: l\'avviso compare', async ({ page }) => {
    await mockAnalytics(page, { recomputing: true });
    await page.goto('/analisi');
    await expect(page.getByText(/Dati in aggiornamento/)).toBeVisible();
    await expectNoHorizontalScroll(page);
  });

  test('errore del profilo: messaggio con «Riprova», le altre sezioni restano', async ({ page }) => {
    await mockAnalytics(page, { profileStatus: 500 });
    await page.goto('/analisi');
    const profile = page.getByRole('region', { name: 'Profilo fisiologico' });
    await expect(profile.getByRole('button', { name: 'Riprova' })).toBeVisible();
    await expect(page.getByRole('table', { name: 'Zone: Frequenza cardiaca' })).toBeVisible();
    await expectNoHorizontalScroll(page);
  });

  test('la voce «Analisi» è nella navigazione e porta alla pagina', async ({ page }) => {
    await mockAnalytics(page);
    // L'elenco delle attivita' e' simulato: senza, la richiesta andrebbe al gateway reale (se acceso) e un 401 riporterebbe al login.
    await page.route('**/api/activities?**', (route) => json(route, { items: [], page: 1, pageSize: 20, total: 0 }));
    await page.goto('/activities');
    await page.getByRole('link', { name: 'Analisi' }).filter({ visible: true }).first().click();
    await expect(page).toHaveURL(/\/analisi$/);
    await expect(page.getByRole('heading', { level: 1, name: 'Analisi' })).toBeVisible();
  });
});

test.describe('inglese', () => {
  test.use({ storageState: englishLight });

  test('testi in inglese e nessuno scorrimento orizzontale', async ({ page }) => {
    await mockAnalytics(page);
    await page.goto('/analisi');
    await expect(page.getByRole('heading', { level: 1, name: 'Analysis' })).toBeVisible();
    await expect(page.getByRole('region', { name: 'Physiological profile' })).toBeVisible();
    await expect(page.getByLabel('CTL constant (days)')).toHaveValue('42');
    await page.getByRole('button', { name: 'Edit limits: Running pace' }).click();
    await expect(page.getByRole('group', { name: 'Limits: Running pace' })).toBeVisible();
    await expectNoHorizontalScroll(page);
  });
});
