import { vi } from 'vitest';
import type { components } from '@/shared/api/identity';

// API `identity` (dietro il gateway) simulata per i test delle pagine di accesso: sostituisce il `fetch` globale e
// registra le chiamate. I problemi portano un `title` e un `detail` riconoscibili, per provare che il web non li mostra mai.

export type Account = components['schemas']['AccountResponse'];

export interface Call {
  method: string;
  path: string;
  search: string;
  csrf: string | null;
  body: unknown;
}

export const SERVER_TITLE = 'TITOLO-DEL-SERVER';
export const SERVER_DETAIL = 'DETTAGLIO-DEL-SERVER';

export function problem(code: string, status: number): Response {
  return new Response(
    JSON.stringify({ type: `urn:metrica:problem:${code}`, title: SERVER_TITLE, status, detail: SERVER_DETAIL }),
    { status, headers: { 'Content-Type': 'application/problem+json' } },
  );
}

export function account(overrides: Partial<Account> = {}): Account {
  return {
    id: '11111111-1111-4111-8111-111111111111',
    displayName: 'Anna Rossi',
    email: 'anna@example.com',
    hasPassword: true,
    stravaLinked: false,
    // Coerente con `stravaLinked` salvo che il test lo indichi (`none`, `active` o `reauth_required`).
    stravaStatus: overrides.stravaLinked ? 'active' : 'none',
    ...overrides,
  };
}

export function json(body: unknown, status = 200): Response {
  return Response.json(body, { status });
}

export const noContent = () => new Response(null, { status: 204 });

export function stubIdentityApi(handler: (call: Call) => Response | Promise<Response>) {
  const calls: Call[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (request: Request) => {
      const url = new URL(request.url);
      const text = request.method === 'GET' || request.method === 'HEAD' ? '' : await request.clone().text();
      const call: Call = {
        method: request.method,
        path: url.pathname,
        search: url.search,
        csrf: request.headers.get('X-Metrica-Csrf'),
        body: text === '' ? undefined : (JSON.parse(text) as unknown),
      };
      calls.push(call);
      return handler(call);
    }),
  );
  return {
    calls,
    to: (method: string, path: string) => calls.filter((call) => call.method === method && call.path === path),
  };
}
