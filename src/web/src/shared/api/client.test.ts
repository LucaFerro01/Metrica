import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  createActivitiesClient,
  createAnalyticsClient,
  createIdentityClient,
  createIngestionClient,
  createTrainingPlanClient,
  resolveApiBase,
} from './client';
import { CSRF_HEADER, CSRF_VALUE, csrfMiddleware } from './csrf';
import { onUnauthorized } from './sessionEvents';

// In jsdom (Node) `Request` richiede un URL assoluto: i test usano una base assoluta finta.
// Nel browser la base relativa `/api` si risolve rispetto all'origine della pagina.
const BASE = 'http://gateway.test/api';

function fakeFetch(body: unknown = {}, status = 200) {
  return vi.fn<(request: Request) => Promise<Response>>(async () => Response.json(body, { status }));
}

function lastUrl(fetchMock: ReturnType<typeof fakeFetch>): string {
  const request = fetchMock.mock.calls.at(-1)?.[0];
  if (!request) throw new Error('nessuna richiesta inviata');
  return request.url;
}

describe('client activities', () => {
  it('elenco: GET <base>/activities', async () => {
    const fetchMock = fakeFetch({ items: [], total: 0 });
    const client = createActivitiesClient(BASE);
    await client.GET('/activities', { fetch: fetchMock });
    expect(lastUrl(fetchMock)).toBe('http://gateway.test/api/activities');
  });

  it('dettaglio: GET <base>/activities/{id}', async () => {
    const fetchMock = fakeFetch({});
    const client = createActivitiesClient(BASE);
    await client.GET('/activities/{id}', {
      params: { path: { id: '3f2504e0-4f89-41d3-9a0c-0305e82c3301' } },
      fetch: fetchMock,
    });
    expect(lastUrl(fetchMock)).toBe('http://gateway.test/api/activities/3f2504e0-4f89-41d3-9a0c-0305e82c3301');
  });

  it('il filtro per sport finisce nella query', async () => {
    const fetchMock = fakeFetch({ items: [], total: 0 });
    const client = createActivitiesClient(BASE);
    await client.GET('/activities', { params: { query: { sport: 'run' } }, fetch: fetchMock });
    expect(new URL(lastUrl(fetchMock)).searchParams.get('sport')).toBe('run');
  });
});

describe('client ingestion', () => {
  it('upload: POST <base>/ingestion/uploads', async () => {
    const fetchMock = fakeFetch({}, 202);
    const client = createIngestionClient(BASE);
    const body = new FormData();
    body.append('file', new Blob(['<gpx/>']), 'run.gpx');
    await client.POST('/uploads', {
      body: body as never,
      bodySerializer: (b) => b as unknown as FormData,
      fetch: fetchMock,
    });
    expect(lastUrl(fetchMock)).toBe('http://gateway.test/api/ingestion/uploads');
    expect(fetchMock.mock.calls.at(-1)?.[0].method).toBe('POST');
  });
});

describe('resolveApiBase', () => {
  it("rende assoluta una base relativa rispetto all'origine della pagina", () => {
    expect(resolveApiBase('/api', 'http://localhost:5173')).toBe('http://localhost:5173/api');
    expect(resolveApiBase('', 'http://localhost:5173')).toBe('http://localhost:5173');
  });

  it("lascia com'è una base già assoluta o un'origine non utilizzabile", () => {
    expect(resolveApiBase('https://gateway.test/api', 'http://localhost:5173')).toBe('https://gateway.test/api');
    expect(resolveApiBase('/api', 'null')).toBe('/api');
    expect(resolveApiBase('/api', '')).toBe('/api');
  });
});

describe('fetch del client activities', () => {
  it('senza fetch esplicito usa il fetch globale corrente (sostituibile dopo la creazione del client)', async () => {
    const client = createActivitiesClient('/api');
    const fetchMock = fakeFetch({ items: [], total: 0 });
    vi.stubGlobal('fetch', fetchMock);
    await client.GET('/activities');
    expect(new URL(lastUrl(fetchMock)).pathname).toBe('/api/activities');
  });
});

describe('client analytics', () => {
  it('profilo: GET <base>/analytics/profile', async () => {
    const fetchMock = fakeFetch({ asOf: '2026-12-10', kinds: [], pendingProposals: [] });
    await createAnalyticsClient(BASE).GET('/profile', { fetch: fetchMock });
    expect(lastUrl(fetchMock)).toBe('http://gateway.test/api/analytics/profile');
  });

  it('valori del profilo: PUT <base>/analytics/profile/values con l\'intestazione anti-CSRF', async () => {
    const fetchMock = fakeFetch({});
    await createAnalyticsClient(BASE).PUT('/profile/values', {
      body: { kind: 'ftp', validFrom: '2026-12-10', value: 250 },
      fetch: fetchMock,
    });
    const request = fetchMock.mock.calls.at(-1)?.[0];
    expect(request?.url).toBe('http://gateway.test/api/analytics/profile/values');
    expect(request?.method).toBe('PUT');
    expect(request?.headers.get('X-Metrica-Csrf')).toBe('1');
  });

  it('DELETE e POST portano l\'intestazione, GET no', async () => {
    const fetchMock = fakeFetch({});
    const client = createAnalyticsClient(BASE);
    const id = '3f2504e0-4f89-41d3-9a0c-0305e82c3301';
    await client.DELETE('/zones/{metric}', { params: { path: { metric: 'hr' } }, fetch: fetchMock });
    expect(fetchMock.mock.calls.at(-1)?.[0].headers.get('X-Metrica-Csrf')).toBe('1');
    await client.POST('/profile/proposals/{id}/confirm', { params: { path: { id } }, fetch: fetchMock });
    expect(fetchMock.mock.calls.at(-1)?.[0].headers.get('X-Metrica-Csrf')).toBe('1');
    await client.GET('/status', { fetch: fetchMock });
    expect(fetchMock.mock.calls.at(-1)?.[0].headers.has('X-Metrica-Csrf')).toBe(false);
  });
});

describe('client training-plan', () => {
  it('calendario: GET <base>/training-plan/calendar con from e to', async () => {
    const fetchMock = fakeFetch({ entries: [] });
    await createTrainingPlanClient(BASE).GET('/calendar', { params: { query: { from: '2026-12-14', to: '2026-12-20' } }, fetch: fetchMock });
    const url = new URL(lastUrl(fetchMock));
    expect(url.origin + url.pathname).toBe('http://gateway.test/api/training-plan/calendar');
    expect(url.searchParams.get('from')).toBe('2026-12-14');
  });

  it('sostituzione di un template: PUT con If-Match e intestazione anti-CSRF', async () => {
    const fetchMock = fakeFetch({});
    const id = '3f2504e0-4f89-41d3-9a0c-0305e82c3301';
    await createTrainingPlanClient(BASE).PUT('/templates/{id}', {
      params: { path: { id }, header: { 'If-Match': '"3"' } },
      body: { name: 'Fondo', sport: 'run', description: null, document: {} },
      fetch: fetchMock,
    });
    const request = fetchMock.mock.calls.at(-1)?.[0];
    expect(request?.url).toBe(`http://gateway.test/api/training-plan/templates/${id}`);
    expect(request?.method).toBe('PUT');
    expect(request?.headers.get('If-Match')).toBe('"3"');
    expect(request?.headers.get('X-Metrica-Csrf')).toBe('1');
  });

  it('GET non porta l\'intestazione anti-CSRF', async () => {
    const fetchMock = fakeFetch({});
    await createTrainingPlanClient(BASE).GET('/dashboard', { fetch: fetchMock });
    expect(fetchMock.mock.calls.at(-1)?.[0].headers.has('X-Metrica-Csrf')).toBe(false);
  });

  it('un 401 segnala la sessione non più valida (REQ-023)', async () => {
    const unauthorized = vi.fn();
    const stop = onUnauthorized(unauthorized);
    try {
      await createTrainingPlanClient(BASE).GET('/dashboard', { fetch: fakeFetch({}, 401) });
      expect(unauthorized).toHaveBeenCalledTimes(1);
    } finally {
      stop();
    }
  });
});

describe('client identity', () => {
  it('login: POST <base>/identity/account/login', async () => {
    const fetchMock = fakeFetch({}, 200);
    const client = createIdentityClient(BASE);
    await client.POST('/account/login', { body: { email: 'a@b.it', password: 'x' }, fetch: fetchMock });
    expect(lastUrl(fetchMock)).toBe('http://gateway.test/api/identity/account/login');
  });
});

describe('intestazione anti-CSRF (DEC-011, REQ-021)', () => {
  function lastRequest(fetchMock: ReturnType<typeof fakeFetch>): Request {
    const request = fetchMock.mock.calls.at(-1)?.[0];
    if (!request) throw new Error('nessuna richiesta inviata');
    return request;
  }

  it('il nome e il valore sono quelli del gateway', () => {
    expect(CSRF_HEADER).toBe('X-Metrica-Csrf');
    expect(CSRF_VALUE).toBe('1');
  });

  it('identity: presente su POST, PUT e DELETE, assente su GET', async () => {
    const fetchMock = fakeFetch({}, 200);
    const client = createIdentityClient(BASE);
    await client.POST('/account/logout', { fetch: fetchMock });
    expect(lastRequest(fetchMock).headers.get('X-Metrica-Csrf')).toBe('1');
    await client.PUT('/account/profile', { body: { displayName: 'Anna' }, fetch: fetchMock });
    expect(lastRequest(fetchMock).method).toBe('PUT');
    expect(lastRequest(fetchMock).headers.get('X-Metrica-Csrf')).toBe('1');
    await client.DELETE('/external/strava', { fetch: fetchMock });
    expect(lastRequest(fetchMock).method).toBe('DELETE');
    expect(lastRequest(fetchMock).headers.get('X-Metrica-Csrf')).toBe('1');
    await client.GET('/account/me', { fetch: fetchMock });
    expect(lastRequest(fetchMock).method).toBe('GET');
    expect(lastRequest(fetchMock).headers.has('X-Metrica-Csrf')).toBe(false);
  });

  it("ingestion: presente sul POST dell'upload", async () => {
    const fetchMock = fakeFetch({}, 202);
    const client = createIngestionClient(BASE);
    await client.POST('/uploads', {
      body: new FormData() as never,
      bodySerializer: (b) => b as unknown as FormData,
      fetch: fetchMock,
    });
    expect(lastRequest(fetchMock).headers.get('X-Metrica-Csrf')).toBe('1');
  });

  it('activities: presente sui metodi non sicuri (anche PATCH), assente su GET', async () => {
    const fetchMock = fakeFetch({ items: [], total: 0 });
    const client = createActivitiesClient(BASE);
    // L'API di activities ha solo GET: gli altri metodi si provano forzando i tipi.
    const loose = client as unknown as {
      request: (method: string, path: string, init: { fetch: typeof fetchMock }) => Promise<unknown>;
    };
    for (const method of ['POST', 'PUT', 'PATCH', 'DELETE']) {
      await loose.request(method, '/activities', { fetch: fetchMock });
      expect(lastRequest(fetchMock).method).toBe(method);
      expect(lastRequest(fetchMock).headers.get('X-Metrica-Csrf'), method).toBe('1');
    }
    await client.GET('/activities', { fetch: fetchMock });
    expect(lastRequest(fetchMock).headers.has('X-Metrica-Csrf')).toBe(false);
  });

  it("il middleware non tocca GET, HEAD e OPTIONS e imposta l'intestazione sugli altri metodi", async () => {
    const run = async (method: string) => {
      const request = new Request('http://gateway.test/api/x', { method });
      const out = await csrfMiddleware.onRequest?.({ request } as never);
      return (out instanceof Request ? out : request).headers.get('X-Metrica-Csrf');
    };
    for (const method of ['GET', 'HEAD', 'OPTIONS', 'get']) expect(await run(method), method).toBeNull();
    for (const method of ['POST', 'PUT', 'PATCH', 'DELETE']) expect(await run(method), method).toBe('1');
  });
});

describe('401 dei client (REQ-023)', () => {
  const unauthorized = vi.fn();
  let stop: () => void;
  beforeEach(() => {
    unauthorized.mockReset();
    stop = onUnauthorized(unauthorized);
  });
  afterEach(() => stop());

  it('un 401 di analytics si segnala', async () => {
    await createAnalyticsClient(BASE).GET('/status', { fetch: fakeFetch({}, 401) });
    expect(unauthorized).toHaveBeenCalledTimes(1);
  });

  it('un 401 di activities e di ingestion si segnala', async () => {
    await createActivitiesClient(BASE).GET('/activities', { fetch: fakeFetch({}, 401) });
    expect(unauthorized).toHaveBeenCalledTimes(1);
    await createIngestionClient(BASE).POST('/uploads', {
      body: new FormData() as never,
      bodySerializer: (b) => b as unknown as FormData,
      fetch: fakeFetch({}, 401),
    });
    expect(unauthorized).toHaveBeenCalledTimes(2);
  });

  it('gli altri stati di activities non si segnalano', async () => {
    for (const status of [200, 403, 404, 500]) {
      await createActivitiesClient(BASE).GET('/activities', { fetch: fakeFetch({}, status) });
    }
    expect(unauthorized).not.toHaveBeenCalled();
  });

  it('il 401 degli endpoint di identity NON si segnala (lo gestisce ogni pagina)', async () => {
    await createIdentityClient(BASE).GET('/account/me', { fetch: fakeFetch({}, 401) });
    expect(unauthorized).not.toHaveBeenCalled();
  });
});
