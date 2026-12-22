import { defineConfig, devices } from '@playwright/test';

// Test end-to-end. NON vengono eseguiti da `pnpm test` (Vitest li esclude).
// Prerequisito umano, una tantum: scaricare il browser (centinaia di MB):
//   pnpm -C src/web exec playwright install chromium
// Poi: `pnpm -C src/web test:e2e`. Le chiamate a /api/* sono intercettate con `page.route` (smoke e upload),
// quindi non servono né gateway né servizi. Unica eccezione: `real-stack.spec.ts` non intercetta nulla, si
// salta salvo `E2E_REAL=1` e richiede lo stack avviato (infrastruttura, ingestion, activities, gateway).

const BASE_URL = 'http://localhost:5173';

export default defineConfig({
  testDir: 'tests/e2e',
  fullyParallel: true,
  forbidOnly: !!process.env.CI,
  retries: 1,
  reporter: [['list']],
  // I test girano sulla build di produzione (vite preview), non sul dev server: questo compila a freddo i moduli al primo
  // accesso (grafici e sezioni lazy) e, con molti worker in parallelo, faceva scadere asserzioni di test altrimenti corretti.
  // Un tentativo in più (retries: 1) resta come rete di sicurezza.
  expect: { timeout: 10_000 },
  use: {
    baseURL: BASE_URL,
    trace: 'retain-on-failure',
  },
  // Compila e serve la build di produzione sulla porta 5173. Senza `--host`: non si espone sulla rete (DEC-015).
  // Se un server e' gia' acceso su 5173 viene riusato (fuori dalla CI): spegnere un eventuale `pnpm dev` prima di lanciare i test.
  webServer: {
    command: 'pnpm build && pnpm preview --port 5173 --strictPort',
    url: BASE_URL,
    reuseExistingServer: !process.env.CI,
    timeout: 180_000,
  },
  projects: [
    {
      name: 'telefono-375',
      use: { ...devices['Desktop Chrome'], viewport: { width: 375, height: 812 } },
    },
    {
      name: 'desktop-1280',
      use: { ...devices['Desktop Chrome'], viewport: { width: 1280, height: 800 } },
    },
  ],
});
