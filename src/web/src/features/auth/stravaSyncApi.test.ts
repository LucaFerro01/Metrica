import { afterEach, describe, expect, it, vi } from 'vitest';
import { fetchSync, parseSync, startSync, syncProblemCode } from './stravaSyncApi';

// Chiamate e validazione di `GET`/`POST /strava/sync` (REQ-013, REQ-014): solo codici, mai testo del server.

afterEach(() => {
  vi.unstubAllGlobals();
});

const valid = {
  status: 'running',
  foundCount: 3,
  importedCount: 1,
  failedCount: 0,
  errorCode: null,
  lastSyncedAt: null,
  pausedUntil: null,
};

describe('parseSync', () => {
  it('accetta uno stato valido e normalizza i null in undefined', () => {
    expect(parseSync(valid)).toEqual({
      status: 'running',
      foundCount: 3,
      importedCount: 1,
      failedCount: 0,
      errorCode: undefined,
      lastSyncedAt: undefined,
      pausedUntil: undefined,
    });
  });

  it.each(['not_started', 'running', 'completed', 'error', 'revoked'])('accetta lo stato %s', (status) => {
    expect(parseSync({ ...valid, status })?.status).toBe(status);
  });

  it.each([
    ['stato sconosciuto', { ...valid, status: 'paused' }],
    ['stato assente', { ...valid, status: undefined }],
    ['conteggio negativo', { ...valid, foundCount: -1 }],
    ['conteggio non numerico', { ...valid, importedCount: '1' }],
    ['conteggio infinito', { ...valid, failedCount: Number.POSITIVE_INFINITY }],
    ['null', null],
    ['stringa', 'running'],
  ])('scarta %s', (_name, data) => {
    expect(parseSync(data)).toBeUndefined();
  });

  it('un codice di errore sconosciuto e una data non valida diventano assenti', () => {
    const parsed = parseSync({ ...valid, status: 'error', errorCode: 'nuovo', lastSyncedAt: 'ieri', pausedUntil: 5 });
    expect(parsed?.errorCode).toBeUndefined();
    expect(parsed?.lastSyncedAt).toBeUndefined();
    expect(parsed?.pausedUntil).toBeUndefined();
  });

  it.each(['reauth-required', 'missing-scope', 'backfill-failed'])('riconosce il codice %s', (errorCode) => {
    expect(parseSync({ ...valid, status: 'error', errorCode })?.errorCode).toBe(errorCode);
  });
});

describe('syncProblemCode', () => {
  it.each(['sync-in-progress', 'not-linked', 'service-unavailable'])('legge %s dal type', (code) => {
    expect(syncProblemCode({ type: `urn:metrica:problem:${code}`, title: 'T', detail: 'D' })).toBe(code);
  });

  it.each([[{ type: 'urn:metrica:problem:nuovo' }], [{ type: 'https://x/not-linked' }], [{}], [null], ['not-linked']])(
    'ignora %j',
    (body) => {
      expect(syncProblemCode(body)).toBeUndefined();
    },
  );
});

describe('richieste', () => {
  it('GET e POST vanno a /api/ingestion/strava/sync; il POST porta l\'intestazione anti-CSRF e nessun corpo', async () => {
    const fetchMock = vi.fn<(request: Request) => Promise<Response>>(async () => Response.json(valid, { status: 200 }));
    vi.stubGlobal('fetch', fetchMock);
    await fetchSync();
    await startSync();
    const [get, post] = fetchMock.mock.calls.map(([request]) => request);
    expect(get?.method).toBe('GET');
    expect(new URL(get!.url).pathname).toBe('/api/ingestion/strava/sync');
    expect(post?.method).toBe('POST');
    expect(new URL(post!.url).pathname).toBe('/api/ingestion/strava/sync');
    expect(post?.headers.get('X-Metrica-Csrf')).toBe('1');
    expect(await post?.text()).toBe('');
  });

  it('un errore porta solo stato e codice, mai il testo del server', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async () =>
        Response.json(
          { type: 'urn:metrica:problem:sync-in-progress', title: 'TITOLO', detail: 'DETTAGLIO', status: 409 },
          { status: 409 },
        ),
      ),
    );
    const result = await startSync();
    expect(result).toEqual({ ok: false, failure: { kind: 'problem', status: 409, code: 'sync-in-progress' } });
    expect(JSON.stringify(result)).not.toMatch(/TITOLO|DETTAGLIO/);
  });

  it('rete assente e corpo inatteso sono errori senza codice', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => Promise.reject(new TypeError('Failed to fetch'))));
    expect(await fetchSync()).toEqual({ ok: false, failure: { kind: 'network' } });
    vi.stubGlobal('fetch', vi.fn(async () => Response.json({ status: 'boh' })));
    expect(await fetchSync()).toEqual({ ok: false, failure: { kind: 'problem', status: 200, code: undefined } });
  });
});
