import { screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { pendingUploads } from '@/features/activities';
import { createIdentityClient, createIngestionClient } from '@/shared/api/client';
import { i18n } from '@/shared/i18n';
import { deferred, jsonResponse, listBody } from '@/test/fakeActivitiesApi';
import { installFakeMatchMedia } from '@/test/matchMedia';
import { renderApp } from '@/test/renderApp';
import { resetPersistedPreferences } from '@/test/resetPreferences';

// Guardia delle rotte, 401 a metà, 401 di identity, uscita (T12; REQ-021, REQ-023, DEC-018). Il `fetch` è finto e
// risponde per percorso; la sessione di partenza è quella finta di `renderApp` salvo diversa indicazione.

let disposeTheme: (() => void) | undefined;
const seen: { method: string; path: string; csrf: string | null }[] = [];

function stubApi(handler: (path: string, method: string) => Response | Promise<Response>) {
  seen.length = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (request: Request) => {
      const url = new URL(request.url);
      seen.push({ method: request.method, path: url.pathname, csrf: request.headers.get('X-Metrica-Csrf') });
      return handler(url.pathname, request.method);
    }),
  );
}

const okApi = (path: string) =>
  path === '/api/activities' ? jsonResponse(listBody([])) : new Response(null, { status: 204 });

const unauthorizedSession = (path: string) =>
  path === '/api/bff/session' ? new Response(null, { status: 401 }) : okApi(path);

async function mount(path: string, options?: Parameters<typeof renderApp>[1]) {
  const result = await renderApp(path, options);
  disposeTheme = result.disposeTheme;
  return result;
}

beforeEach(() => {
  resetPersistedPreferences();
  document.documentElement.classList.remove('dark');
  installFakeMatchMedia(false);
  pendingUploads.clear();
  stubApi(okApi);
});

afterEach(async () => {
  disposeTheme?.();
  disposeTheme = undefined;
  pendingUploads.clear();
  await i18n.changeLanguage('it');
});

describe('guardia delle rotte', () => {
  it("senza sessione porta a /accedi?next=<percorso> e non mostra nulla dell'app", async () => {
    stubApi(unauthorizedSession);
    const { router } = await mount('/upload', { session: 'fetch' });
    expect(router.state.location.pathname).toBe('/accedi');
    expect(router.state.location.search).toEqual({ next: '/upload' });
    expect(await screen.findByRole('heading', { level: 1, name: 'Accedi' })).toBeInTheDocument();
    expect(screen.queryByRole('navigation')).not.toBeInTheDocument();
    expect(screen.queryByRole('heading', { name: 'Carica un file' })).not.toBeInTheDocument();
    // Nessuna chiamata ai dati dell'utente: solo la sessione e, dalla pagina di accesso, i provider (T13).
    expect(seen.map((s) => s.path)).toEqual(['/api/bff/session', '/api/identity/external/providers']);
  });

  it('conserva la query di una pagina profonda in `next`', async () => {
    stubApi(unauthorizedSession);
    const { router } = await mount('/activities?sport=run&page=2', { session: 'fetch' });
    expect(router.state.location.pathname).toBe('/accedi');
    expect(router.state.location.search).toEqual({ next: '/activities?sport=run&page=2' });
  });

  it('anche un percorso sconosciuto passa dalla guardia', async () => {
    stubApi(unauthorizedSession);
    const { router } = await mount('/non-esiste', { session: 'fetch' });
    expect(router.state.location.pathname).toBe('/accedi');
  });

  it('con la sessione mostra la pagina (GET /api/bff/session una volta)', async () => {
    stubApi((path) =>
      path === '/api/bff/session' ? jsonResponse({ userId: 'u1', displayName: 'Anna Rossi' }) : okApi(path),
    );
    const { router } = await mount('/upload', { session: 'fetch' });
    expect(router.state.location.pathname).toBe('/upload');
    expect(await screen.findByRole('heading', { level: 1, name: 'Carica un file' })).toBeInTheDocument();
    expect(seen.filter((s) => s.path === '/api/bff/session')).toHaveLength(1);
  });

  it('con la sessione finta di partenza non chiama /api/bff/session', async () => {
    await mount('/upload');
    expect(await screen.findByRole('heading', { level: 1, name: 'Carica un file' })).toBeInTheDocument();
    expect(seen.map((s) => s.path)).not.toContain('/api/bff/session');
  });

  it('/accedi è pubblica: si apre senza sessione e senza chiamare /api/bff/session', async () => {
    const { router } = await mount('/accedi?next=/upload', { session: 'fetch' });
    expect(router.state.location.pathname).toBe('/accedi');
    expect(router.state.location.search).toEqual({ next: '/upload' });
    // Nessuna sessione richiesta: l'unica chiamata è quella dei provider dell'accesso (T13).
    expect(seen.map((s) => s.path)).toEqual(['/api/identity/external/providers']);
  });

  it.each(['//evil.example', '/\\evil.example', 'https://evil.example', 'javascript:alert(1)'])(
    '/accedi scarta un `next` ostile (%s)',
    async (next) => {
      const { router } = await mount(`/accedi?next=${encodeURIComponent(next)}`, { session: 'fetch' });
      expect(router.state.location.pathname).toBe('/accedi');
      expect(router.state.location.search).toEqual({});
    },
  );

  it('un errore del server sulla sessione (non 401) non apre la pagina e non è «non autenticato»', async () => {
    stubApi((path) => (path === '/api/bff/session' ? new Response(null, { status: 500 }) : okApi(path)));
    const { router } = await mount('/upload', { session: 'fetch' });
    expect(router.state.location.pathname).toBe('/upload');
    expect(await screen.findByRole('alert')).toBeInTheDocument();
    expect(screen.queryByRole('heading', { name: 'Carica un file' })).not.toBeInTheDocument();
  });
});

describe('401 a metà', () => {
  it("un 401 su /api/activities riporta all'accesso e svuota la cache e gli upload in sospeso", async () => {
    pendingUploads.add({ externalId: 'a'.repeat(64), uploadId: 'u', acceptedAt: Date.now() });
    stubApi((path) => (path === '/api/activities' ? new Response(null, { status: 401 }) : okApi(path)));
    const { router, queryClient } = await mount('/activities?page=3');
    await waitFor(() => expect(router.state.location.pathname).toBe('/accedi'));
    expect(router.state.location.search).toEqual({ next: '/activities?page=3' });
    expect(await screen.findByRole('heading', { level: 1, name: 'Accedi' })).toBeInTheDocument();
    await waitFor(() => expect(queryClient.getQueryCache().getAll()).toHaveLength(0));
    expect(pendingUploads.getSnapshot()).toEqual([]);
    // Nessun dato dell'utente precedente a schermo.
    expect(screen.queryByText('Anna Rossi')).not.toBeInTheDocument();
  });

  it("un 401 su una richiesta verso ingestion riporta all'accesso", async () => {
    const { router } = await mount('/activities');
    stubApi(() => new Response(null, { status: 401 }));
    await createIngestionClient('http://localhost/api').POST('/uploads', {
      body: new FormData() as never,
      bodySerializer: (b) => b as unknown as FormData,
    });
    await waitFor(() => expect(router.state.location.pathname).toBe('/accedi'));
  });

  it("un 401 sulla sessione (rinnovo) riporta all'accesso", async () => {
    const { router, queryClient } = await mount('/upload');
    stubApi(unauthorizedSession);
    await queryClient.invalidateQueries({ queryKey: ['session'] });
    await waitFor(() => expect(router.state.location.pathname).toBe('/accedi'));
    expect(router.state.location.search).toEqual({ next: '/upload' });
  });

  it('il 401 di un endpoint di identity NON attiva la guardia', async () => {
    const { router } = await mount('/activities');
    expect(await screen.findByRole('heading', { level: 1, name: 'Attività' })).toBeInTheDocument();
    stubApi((path) => (path.startsWith('/api/identity/') ? new Response(null, { status: 401 }) : okApi(path)));
    const result = await createIdentityClient('http://localhost/api').GET('/account/me');
    expect(result.response.status).toBe(401);
    await new Promise((resolve) => setTimeout(resolve, 30));
    expect(router.state.location.pathname).toBe('/activities');
    expect(screen.getByRole('heading', { level: 1, name: 'Attività' })).toBeInTheDocument();
  });
});

describe('guscio con la sessione', () => {
  it("mostra il nome dell'utente e il comando «Esci»", async () => {
    await mount('/activities');
    const banner = await screen.findByRole('banner');
    expect(banner).toHaveTextContent('Anna Rossi');
    expect(await screen.findByRole('button', { name: 'Esci' })).toBeInTheDocument();
  });

  it('il nome è testo (mai HTML)', async () => {
    await mount('/activities', { session: { userId: 'u', displayName: '<img src=x onerror=alert(1)>' } });
    const banner = await screen.findByRole('banner');
    expect(banner).toHaveTextContent('<img src=x onerror=alert(1)>');
    expect(banner.querySelector('img')).toBeNull();
  });
});

describe('Esci (DEC-018)', () => {
  it("chiama l'uscita del gateway e poi quella di identity, svuota la cache e porta a /accedi", async () => {
    const user = userEvent.setup();
    const { router, queryClient } = await mount('/activities');
    await screen.findByRole('heading', { level: 1, name: 'Attività' });
    seen.length = 0;
    await user.click(screen.getByRole('button', { name: 'Esci' }));
    await waitFor(() => expect(router.state.location.pathname).toBe('/accedi'));
    expect(seen.filter((s) => s.method === 'POST').map((s) => [s.path, s.csrf])).toEqual([
      ['/api/bff/logout', '1'],
      ['/api/identity/account/logout', '1'],
    ]);
    expect(router.state.location.search).toEqual({});
    await waitFor(() => expect(queryClient.getQueryCache().getAll()).toHaveLength(0));
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });

  it("se l'uscita di identity fallisce svuota comunque, esce e mostra un avviso", async () => {
    const user = userEvent.setup();
    stubApi((path) => (path === '/api/identity/account/logout' ? new Response(null, { status: 500 }) : okApi(path)));
    const { router, queryClient } = await mount('/activities');
    await screen.findByRole('heading', { level: 1, name: 'Attività' });
    await user.click(screen.getByRole('button', { name: 'Esci' }));
    await waitFor(() => expect(router.state.location.pathname).toBe('/accedi'));
    await waitFor(() => expect(queryClient.getQueryCache().getAll()).toHaveLength(0));
    expect(await screen.findByRole('alert')).toHaveTextContent(/browser/i);
    expect(pendingUploads.getSnapshot()).toEqual([]);
  });

  it("se l'uscita del gateway fallisce resta nella pagina con un errore e si può riprovare", async () => {
    const user = userEvent.setup();
    stubApi((path) => (path === '/api/bff/logout' ? new Response(null, { status: 500 }) : okApi(path)));
    const { router } = await mount('/activities');
    await screen.findByRole('heading', { level: 1, name: 'Attività' });
    await user.click(screen.getByRole('button', { name: 'Esci' }));
    expect(await screen.findByRole('alert')).toBeInTheDocument();
    expect(router.state.location.pathname).toBe('/activities');
    expect(seen.filter((s) => s.path === '/api/identity/account/logout')).toHaveLength(0);
    expect(screen.getByRole('button', { name: 'Esci' })).toBeEnabled();
  });

  it('durante l\'uscita il comando è disattivato (niente doppio invio)', async () => {
    const user = userEvent.setup();
    const gate = deferred<Response>();
    stubApi((path) => (path === '/api/bff/logout' ? gate.promise : okApi(path)));
    await mount('/activities');
    await screen.findByRole('heading', { level: 1, name: 'Attività' });
    await user.click(screen.getByRole('button', { name: 'Esci' }));
    await waitFor(() => expect(screen.getByRole('button', { name: 'Esci' })).toBeDisabled());
    gate.resolve(new Response(null, { status: 204 }));
  });
});
