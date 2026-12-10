import { vi } from 'vitest';
import type { components } from '@/shared/api/analytics';

// API `analytics` (dietro il gateway, `/api/analytics/*`) simulata per i test del web: sostituisce il `fetch` globale, tiene lo
// stato in memoria (profilo, proposte, zone, costanti, stato del ricalcolo) e registra le chiamate. Nessuna rete, nessun server
// vero. TUTTI i valori sono sintetici (nessun dato di salute reale). I problemi portano un `title` e un `detail` riconoscibili,
// per provare che il web non li mostra mai.

export type ProfileValueEntry = components['schemas']['ProfileValueEntry'];
// Il generatore tipa `explanation` come `Record<string, never>`: qui è un oggetto libero.
export type ProposalEntry = Omit<components['schemas']['ProposalEntry'], 'explanation'> & { explanation: Record<string, unknown> };
export type ZoneSet = components['schemas']['ZoneSet'];
export type ZonesResponse = components['schemas']['ZonesResponse'];
export type LoadSettings = components['schemas']['LoadSettingsResponse'];
export type ProfileResponse = components['schemas']['ProfileResponse'];

export interface Call {
  method: string;
  path: string;
  search: string;
  csrf: string | null;
  body: unknown;
}

export const SERVER_TITLE = 'TITOLO-DEL-SERVER';
export const SERVER_DETAIL = 'DETTAGLIO-DEL-SERVER';

const PREFIX = '/api/analytics';

export const NUMERIC_UNITS: Record<string, string | null> = {
  hr_max: 'bpm',
  hr_rest: 'bpm',
  ftp: 'W',
  run_threshold_pace: 'm/s',
  css: 'm/s',
  weight: 'kg',
  height: 'cm',
  birth_date: null,
  sex: null,
};
const KIND_ORDER = Object.keys(NUMERIC_UNITS);

/** UUID deterministico per numero (versione 4, variante RFC). */
export function uuid(n: number): string {
  return `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;
}

export function entry(id: number, kind: string, validFrom: string, value: number | string): ProfileValueEntry {
  return {
    id: uuid(id),
    kind,
    validFrom,
    valueNumber: typeof value === 'number' ? value : null,
    valueText: typeof value === 'string' ? value : null,
  };
}

export function proposal(id: number, overrides: Partial<ProposalEntry> = {}): ProposalEntry {
  return {
    id: uuid(1000 + id),
    kind: 'ftp',
    value: 250,
    confidence: 'medium',
    status: 'pending',
    explanation: {
      method: 'ftp-95pct-20min',
      value: 250,
      best20min: 263,
      'best-date': '2026-11-20',
      'window-days': 90,
      efforts: 4,
      'near-best': 2,
      confidence: 'medium',
      algorithmVersion: 1,
    },
    createdAt: '2026-12-01T10:00:00+00:00',
    decidedAt: null,
    ...overrides,
  };
}

const ZONE_SHAPES: Record<string, { unit: string; sports: string[]; method: string; counts: number; pace: boolean }> = {
  hr: { unit: 'bpm', sports: ['run', 'ride', 'swim', 'other'], method: 'hr-karvonen-5', counts: 5, pace: false },
  power: { unit: 'W', sports: ['ride'], method: 'power-coggan-7', counts: 7, pace: false },
  run_pace: { unit: 's/km', sports: ['run'], method: 'run-pace-friel-5', counts: 5, pace: true },
  swim_pace: { unit: 's/100m', sports: ['swim'], method: 'swim-pace-css-5', counts: 5, pace: true },
};

/** Zone sintetiche di una metrica: limiti interni (uno in meno delle zone) nell'unità dell'API; `null` per «zone mancanti». */
export function zoneSet(metric: string, limits: number[] | null, overrides: Partial<ZoneSet> = {}): ZoneSet {
  const shape = ZONE_SHAPES[metric]!;
  if (limits === null) {
    return {
      metric,
      unit: shape.unit,
      sports: shape.sports,
      source: 'default',
      method: null,
      omittedReason: 'missing-threshold',
      zones: null,
      ...overrides,
    };
  }
  const zones = Array.from({ length: shape.counts }, (_, i) => ({
    number: i + 1,
    name: `NOME-SERVER-${i + 1}`,
    // Per il ritmo la zona 1 è la più lenta: nessun limite inferiore; per gli altri parte da 0.
    lowerBound: i === 0 ? (shape.pace ? null : 0) : (limits[i - 1] ?? null),
    upperBound: i === shape.counts - 1 ? null : (limits[i] ?? null),
  }));
  return { metric, unit: shape.unit, sports: shape.sports, source: 'default', method: shape.method, omittedReason: null, zones, ...overrides };
}

export function defaultZones(): ZonesResponse {
  return {
    on: '2026-12-10',
    metrics: [
      zoneSet('hr', [120, 130, 140, 150]),
      zoneSet('power', [110, 150, 180, 210, 240, 300]),
      zoneSet('run_pace', [330, 300, 280, 260]),
      zoneSet('swim_pace', [130, 120, 110, 100]),
    ],
  };
}

/** Profilo sintetico: una FC massima con due valori, un FTP e il peso (tutti numeri inventati). */
export function defaultValues(): ProfileValueEntry[] {
  return [
    entry(1, 'hr_max', '2026-01-01', 190),
    entry(2, 'hr_max', '2026-07-01', 186),
    entry(3, 'hr_rest', '2026-01-01', 52),
    entry(4, 'ftp', '2026-03-15', 240),
    entry(5, 'weight', '2026-03-15', 70.5),
  ];
}

export interface FakeState {
  values: ProfileValueEntry[];
  proposals: ProposalEntry[];
  zones: ZonesResponse;
  load: LoadSettings;
  status: { state: 'idle' | 'recomputing'; openJobs: number; algorithmVersion: number };
  nextId: number;
}

export function problem(code: string, status: number): Response {
  return new Response(
    JSON.stringify({ type: `urn:metrica:problem:${code}`, title: SERVER_TITLE, status, detail: SERVER_DETAIL }),
    { status, headers: { 'Content-Type': 'application/problem+json' } },
  );
}

/** 400 `validation-failed` con un errore per campo `{ field, type }`. */
export function validationProblem(...errors: [field: string, code: string][]): Response {
  return new Response(
    JSON.stringify({
      type: 'urn:metrica:problem:validation-failed',
      title: SERVER_TITLE,
      status: 400,
      detail: SERVER_DETAIL,
      errors: errors.map(([field, code]) => ({ field, type: `urn:metrica:problem:${code}` })),
    }),
    { status: 400, headers: { 'Content-Type': 'application/problem+json' } },
  );
}

export function json(body: unknown, status = 200): Response {
  return Response.json(body, { status });
}

export const noContent = () => new Response(null, { status: 204 });

export type Handler = (call: Call, state: FakeState) => Response | Promise<Response>;

/** Percorso con gli identificativi e la metrica normalizzati: `PUT /zones/{metric}`, `DELETE /profile/values/{id}`. */
function routeOf(call: Call): string {
  const path = call.path
    .slice(PREFIX.length)
    .replace(/\/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/g, '/{id}')
    .replace(/^\/zones\/[a-z_]+$/, '/zones/{metric}');
  return `${call.method} ${path}`;
}

function profileOf(state: FakeState): ProfileResponse {
  const today = '2026-12-10';
  return {
    asOf: today,
    kinds: KIND_ORDER.map((kind) => {
      const history = state.values.filter((v) => v.kind === kind).sort((a, b) => a.validFrom.localeCompare(b.validFrom));
      const inForce = history.filter((v) => v.validFrom <= today).at(-1) ?? history[0] ?? null;
      return { kind, unit: NUMERIC_UNITS[kind] ?? null, inForce, history };
    }),
    pendingProposals: state.proposals.filter((p) => p.status === 'pending') as unknown as ProfileResponse['pendingProposals'],
  };
}

const defaultHandlers: Record<string, Handler> = {
  'GET /profile': (_call, state) => json(profileOf(state)),
  'PUT /profile/values': (call, state) => {
    const body = call.body as { kind: string; validFrom: string; value: number | string };
    const existing = state.values.find((v) => v.kind === body.kind && v.validFrom === body.validFrom);
    const next = entry(state.nextId, body.kind, body.validFrom, body.value);
    if (existing) {
      Object.assign(existing, { valueNumber: next.valueNumber, valueText: next.valueText });
      return json(existing);
    }
    state.nextId += 1;
    state.values.push(next);
    return json(next, 201);
  },
  'DELETE /profile/values/{id}': (call, state) => {
    const id = call.path.split('/').at(-1);
    const index = state.values.findIndex((v) => v.id === id);
    if (index < 0) return problem('profile-value-not-found', 404);
    state.values.splice(index, 1);
    return noContent();
  },
  'POST /profile/proposals/{id}/confirm': (call, state) => {
    const id = call.path.split('/').at(-2);
    const found = state.proposals.find((p) => p.id === id);
    if (!found) return problem('proposal-not-found', 404);
    if (found.status !== 'pending') return problem('proposal-not-pending', 409);
    found.status = 'confirmed';
    const created = entry(state.nextId, found.kind, '2026-12-10', found.value);
    state.nextId += 1;
    state.values.push(created);
    return json({ proposal: found, value: created });
  },
  'POST /profile/proposals/{id}/reject': (call, state) => {
    const id = call.path.split('/').at(-2);
    const found = state.proposals.find((p) => p.id === id);
    if (!found) return problem('proposal-not-found', 404);
    if (found.status !== 'pending') return problem('proposal-not-pending', 409);
    found.status = 'rejected';
    return json(found);
  },
  'GET /zones': (_call, state) => json(state.zones),
  'PUT /zones/{metric}': (call, state) => {
    const metric = call.path.split('/').at(-1)!;
    const limits = (call.body as { limits: number[] }).limits;
    const index = state.zones.metrics.findIndex((m) => m.metric === metric);
    const updated = zoneSet(metric, limits, { source: 'custom', method: 'custom' });
    state.zones.metrics[index] = updated;
    return json(updated);
  },
  'DELETE /zones/{metric}': (call, state) => {
    const metric = call.path.split('/').at(-1)!;
    const index = state.zones.metrics.findIndex((m) => m.metric === metric);
    state.zones.metrics[index] = defaultZones().metrics[index]!;
    return noContent();
  },
  'GET /load/settings': (_call, state) => json(state.load),
  'PUT /load/settings': (call, state) => {
    state.load = call.body as LoadSettings;
    return json(state.load);
  },
  'GET /status': (_call, state) => json(state.status),
};

export interface StubOptions {
  values?: ProfileValueEntry[];
  proposals?: ProposalEntry[];
  zones?: ZonesResponse;
  load?: LoadSettings;
  recomputing?: boolean;
  /** Sostituisce la risposta a una rotta (`'PUT /profile/values'`, `'GET /zones'`, …); si può modificare anche lo stato. */
  handlers?: Partial<Record<string, Handler>>;
}

/** Sostituisce `fetch` con l'API di `analytics` simulata. Le altre rotte (`/api/activities`, …) rispondono 404. */
export function stubAnalyticsApi(options: StubOptions = {}) {
  const state: FakeState = {
    values: options.values ?? defaultValues(),
    proposals: options.proposals ?? [],
    zones: options.zones ?? defaultZones(),
    load: options.load ?? { ctlDays: 42, atlDays: 7 },
    status: { state: options.recomputing ? 'recomputing' : 'idle', openJobs: options.recomputing ? 1 : 0, algorithmVersion: 1 },
    nextId: 100,
  };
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
      if (!call.path.startsWith(`${PREFIX}/`)) return new Response(null, { status: 404 });
      const route = routeOf(call);
      const handler = options.handlers?.[route] ?? defaultHandlers[route];
      return handler ? handler(call, state) : new Response(null, { status: 404 });
    }),
  );
  return {
    state,
    calls,
    /** Le chiamate a una rotta normalizzata (`'PUT /zones/{metric}'`). */
    to: (route: string) => calls.filter((call) => routeOf(call) === route),
  };
}
