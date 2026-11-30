import { afterEach, describe, expect, it, vi } from 'vitest';
import { deferred } from '@/test/fakeActivitiesApi';
import { fetchSession, signOut, SignOutError } from './authApi';

const API = 'http://gateway.test/api';

interface Seen {
  method: string;
  path: string;
  csrf: string | null;
}

/** `fetch` finto: registra le richieste e risponde per percorso. */
function stubFetch(handler: (path: string) => Response | Promise<Response>) {
  const seen: Seen[] = [];
  const fetchMock = vi.fn(async (request: Request) => {
    const path = new URL(request.url).pathname;
    seen.push({ method: request.method, path, csrf: request.headers.get('X-Metrica-Csrf') });
    return handler(path);
  });
  vi.stubGlobal('fetch', fetchMock);
  return seen;
}

const noContent = () => new Response(null, { status: 204 });

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('fetchSession', () => {
  it('200 → la sessione (solo userId e displayName)', async () => {
    const seen = stubFetch(() => Response.json({ userId: 'u1', displayName: 'Anna', extra: 'x' }));
    await expect(fetchSession(API)).resolves.toEqual({ userId: 'u1', displayName: 'Anna' });
    expect(seen).toEqual([{ method: 'GET', path: '/api/bff/session', csrf: null }]);
  });

  it('401 → null (non autenticato), non è un errore', async () => {
    stubFetch(() => new Response(null, { status: 401 }));
    await expect(fetchSession(API)).resolves.toBeNull();
  });

  it.each([500, 502, 403])('%i → errore', async (status) => {
    stubFetch(() => new Response(null, { status }));
    await expect(fetchSession(API)).rejects.toThrow();
  });

  it('corpo di forma inattesa → errore', async () => {
    stubFetch(() => Response.json({ userId: 1 }));
    await expect(fetchSession(API)).rejects.toThrow();
  });
});

describe('signOut (DEC-018)', () => {
  it("chiama prima l'uscita del gateway e solo dopo quella di identity, entrambe con l'intestazione anti-CSRF", async () => {
    const first = deferred<Response>();
    const seen = stubFetch((path) => (path === '/api/bff/logout' ? first.promise : noContent()));
    const promise = signOut(API);
    await vi.waitFor(() => expect(seen).toHaveLength(1));
    expect(seen[0]).toEqual({ method: 'POST', path: '/api/bff/logout', csrf: '1' });
    // La seconda non parte finché la prima non ha risposto.
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(seen).toHaveLength(1);
    first.resolve(noContent());
    await expect(promise).resolves.toEqual({ identityLogoutFailed: false });
    expect(seen.map(({ method, path, csrf }) => [method, path, csrf])).toEqual([
      ['POST', '/api/bff/logout', '1'],
      ['POST', '/api/identity/account/logout', '1'],
    ]);
  });

  it("l'errore HTTP della seconda non blocca: esito con l'avviso", async () => {
    stubFetch((path) => (path === '/api/bff/logout' ? noContent() : new Response(null, { status: 500 })));
    await expect(signOut(API)).resolves.toEqual({ identityLogoutFailed: true });
  });

  it("l'errore di rete della seconda non blocca: esito con l'avviso", async () => {
    stubFetch((path) => {
      if (path === '/api/bff/logout') return noContent();
      throw new TypeError('Failed to fetch');
    });
    await expect(signOut(API)).resolves.toEqual({ identityLogoutFailed: true });
  });

  it("un 401 del gateway vuol dire sessione già chiusa: si procede con l'uscita di identity", async () => {
    const seen = stubFetch((path) => (path === '/api/bff/logout' ? new Response(null, { status: 401 }) : noContent()));
    await expect(signOut(API)).resolves.toEqual({ identityLogoutFailed: false });
    expect(seen).toHaveLength(2);
  });

  it("se l'uscita del gateway fallisce non si prosegue (la sessione potrebbe essere ancora viva)", async () => {
    const seen = stubFetch(() => new Response(null, { status: 500 }));
    await expect(signOut(API)).rejects.toBeInstanceOf(SignOutError);
    expect(seen).toHaveLength(1);
  });

  it("errore di rete sull'uscita del gateway → SignOutError", async () => {
    stubFetch(() => {
      throw new TypeError('Failed to fetch');
    });
    await expect(signOut(API)).rejects.toBeInstanceOf(SignOutError);
  });
});
