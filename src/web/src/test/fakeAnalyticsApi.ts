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
export type LoadResponse = components['schemas']['LoadResponse'];
export type SummariesResponse = components['schemas']['SummariesResponse'];
export type PeriodSummaryEntry = components['schemas']['PeriodSummaryEntry'];
export type SummaryTotalsEntry = components['schemas']['SummaryTotalsEntry'];
export type RecordsResponse = components['schemas']['RecordsResponse'];
export type RecordEntry = components['schemas']['RecordEntry'];
export type EstimatesResponse = components['schemas']['EstimatesResponse'];
export type CompareResponse = components['schemas']['CompareResponse'];
export type TotalsComparisonEntry = components['schemas']['TotalsComparisonEntry'];
export type MetricComparisonEntry = components['schemas']['MetricComparisonEntry'];
export type ActivityMetricsResponse = components['schemas']['ActivityMetricsResponse'];
export type ActivityZoneEntry = components['schemas']['ActivityZoneEntry'];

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
  /** Metriche per attività (chiave: id dell'attività); un'attività senza voce dà 404, come il servizio. */
  activityMetrics: Record<string, ActivityMetricsResponse>;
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
  // Il «oggi» del servizio è il giorno UTC corrente: un valore con data di oggi (predefinita nel modulo) è subito in vigore.
  const today = new Date().toISOString().slice(0, 10);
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

// ------------------------------------------------------------------ Letture di analisi (curva, riepiloghi, record, stime, confronto)

/** Parametri di query di una chiamata come oggetto semplice (`?from=…&to=…`). */
export function queryOf(call: Call): Record<string, string> {
  return Object.fromEntries(new URLSearchParams(call.search));
}

const isoDay = (date: Date) => date.toISOString().slice(0, 10);
const utcDate = (iso: string) => new Date(`${iso}T00:00:00Z`);
const addDays = (iso: string, days: number) => isoDay(new Date(utcDate(iso).getTime() + days * 86_400_000));

/** I giorni di `[from, to]`, estremi inclusi. */
export function daysBetween(from: string, to: string): string[] {
  const days: string[] = [];
  for (let day = from; day <= to; day = addDays(day, 1)) days.push(day);
  return days;
}

/**
 * Curva sintetica: ogni terzo giorno un carico di 60, medie esponenziali con fattore 1/N come il servizio (i valori NON sono quelli
 * di un utente vero). `seriesStart` è il primo giorno con carico. Per valori esatti, i test passano i propri `days`.
 */
export function loadResponse(range: { from: string; to: string }, overrides: Partial<LoadResponse> = {}): LoadResponse {
  const ctlDays = 42;
  const atlDays = 7;
  let ctl = 0;
  let atl = 0;
  let seriesStart: string | null = null;
  const days = daysBetween(range.from, range.to).map((day, index) => {
    const load = index % 3 === 1 ? 60 : 0;
    if (load > 0) seriesStart ??= day;
    const tsb = ctl - atl;
    ctl += (load - ctl) / ctlDays;
    atl += (load - atl) / atlDays;
    return { day, load, ctl, atl, tsb };
  });
  return {
    from: range.from,
    to: range.to,
    sport: null,
    method: 'ctl-atl-ema-1-over-n',
    ctlDays,
    atlDays,
    seriesStart,
    days,
    algorithmVersion: 1,
    recomputing: false,
    ...overrides,
  };
}

export function totals(overrides: Partial<SummaryTotalsEntry> = {}): SummaryTotalsEntry {
  return { distanceMeters: 0, movingSeconds: 0, elevationGainMeters: 0, tss: 0, activityCount: 0, ...overrides };
}

const sumTotals = (items: SummaryTotalsEntry[]): SummaryTotalsEntry =>
  totals({
    distanceMeters: items.reduce((n, t) => n + t.distanceMeters, 0),
    movingSeconds: items.reduce((n, t) => n + t.movingSeconds, 0),
    elevationGainMeters: items.reduce((n, t) => n + t.elevationGainMeters, 0),
    tss: items.reduce((n, t) => n + t.tss, 0),
    activityCount: items.reduce((n, t) => n + t.activityCount, 0),
  });

/** Riepiloghi sintetici: tutti i periodi che intersecano `[from, to]`, ciascuno con una corsa e una uscita in bici. */
export function summariesResponse(
  period: 'week' | 'month',
  range: { from: string; to: string },
  overrides: Partial<SummariesResponse> = {},
): SummariesResponse {
  const periods: PeriodSummaryEntry[] = [];
  const first = utcDate(range.from);
  let start: string;
  if (period === 'week') start = addDays(range.from, -((first.getUTCDay() + 6) % 7));
  else start = `${range.from.slice(0, 8)}01`;
  for (let index = 0; start <= range.to; index += 1) {
    let end: string;
    let next: string;
    if (period === 'week') {
      end = addDays(start, 6);
      next = addDays(start, 7);
    } else {
      const date = utcDate(start);
      next = isoDay(new Date(Date.UTC(date.getUTCFullYear(), date.getUTCMonth() + 1, 1)));
      end = addDays(next, -1);
    }
    const run = totals({ distanceMeters: 10_000 + index * 500, movingSeconds: 3000 + index * 60, elevationGainMeters: 50, tss: 60 + index, activityCount: 1 });
    const ride = totals({ distanceMeters: 40_000, movingSeconds: 5400, elevationGainMeters: 300, tss: 80, activityCount: 1 });
    periods.push({
      start,
      end,
      total: sumTotals([run, ride]),
      bySport: [
        { sport: 'run', totals: run },
        { sport: 'ride', totals: ride },
      ],
    });
    start = next;
  }
  const run = sumTotals(periods.map((p) => p.bySport[0]!.totals));
  const ride = sumTotals(periods.map((p) => p.bySport[1]!.totals));
  return {
    period,
    from: range.from,
    to: range.to,
    method: 'calendar-summaries-utc',
    periods,
    total: sumTotals([run, ride]),
    bySport: [
      { sport: 'run', totals: run },
      { sport: 'ride', totals: ride },
    ],
    algorithmVersion: 1,
    recomputing: false,
    ...overrides,
  };
}

const RECORD_WINDOWS: [sport: string, kind: string, key: string, unit: string][] = [
  ['run', 'time', '1km', 's'],
  ['run', 'time', '5km', 's'],
  ['run', 'time', '10km', 's'],
  ['run', 'time', 'half', 's'],
  ['run', 'time', 'marathon', 's'],
  ['ride', 'power', '5s', 'W'],
  ['ride', 'power', '1min', 'W'],
  ['ride', 'power', '5min', 'W'],
  ['ride', 'power', '20min', 'W'],
  ['ride', 'power', '60min', 'W'],
  ['swim', 'time', '100m', 's'],
  ['swim', 'time', '400m', 's'],
  ['swim', 'time', '1500m', 's'],
];

/** Le 13 voci dei record; `values` associa `sport:finestra` a `[valore, giorno, id attività]`, le altre sono assenti. */
export function recordsResponse(
  values: Record<string, [value: number, day: string, activityId: string]> = {},
  overrides: Partial<RecordsResponse> = {},
): RecordsResponse {
  return {
    items: RECORD_WINDOWS.map(([sport, kind, windowKey, unit]) => {
      const found = values[`${sport}:${windowKey}`];
      return {
        sport: sport as RecordEntry['sport'],
        kind,
        windowKey,
        unit,
        value: found?.[0] ?? null,
        activityId: found?.[2] ?? null,
        day: found?.[1] ?? null,
        omittedReason: found ? null : 'insufficient-data',
      };
    }),
    algorithmVersion: 1,
    recomputing: false,
    ...overrides,
  };
}

export const DEFAULT_RECORDS: Record<string, [number, string, string]> = {
  'run:1km': [215, '2026-10-04', uuid(501)],
  'run:5km': [1180, '2026-10-04', uuid(501)],
  'ride:5s': [910, '2026-09-12', uuid(502)],
  'ride:20min': [301, '2026-11-02', uuid(503)],
};

/** Stime sintetiche complete (FTP, VO2max con tre punti e TDEE di due giorni); i test sostituiscono le parti che li riguardano. */
export function estimatesResponse(range: { from: string; to: string }, overrides: Partial<EstimatesResponse> = {}): EstimatesResponse {
  return {
    from: range.from,
    to: range.to,
    vo2max: {
      method: 'vo2max-trend-sma-28d',
      unit: 'ml/kg/min',
      indicative: true,
      omittedReason: null,
      latest: 52.3,
      confidence: 'medium',
      points: [
        { day: addDays(range.to, -10), value: 51.2, method: 'vo2max-acsm-run-hrr', smoothed: 51.2, windowCount: 1 },
        { day: addDays(range.to, -5), value: 53.1, method: 'vo2max-acsm-run-hrr', smoothed: 52.15, windowCount: 2 },
        { day: addDays(range.to, -1), value: 52.6, method: 'vo2max-acsm-run-hrr', smoothed: 52.3, windowCount: 3 },
      ],
      dataUsed: ['samples=3', 'window-days=28', 'latest-window-samples=3'],
      limits: ['indicative', 'no-lab-test', 'no-grade', 'hr-reserve-scaling'],
      algorithmVersion: 1,
    },
    ftp: {
      method: 'ftp-95pct-20min',
      unit: 'W',
      indicative: true,
      omittedReason: null,
      watts: 286,
      best20MinWatts: 301,
      sourceActivityId: uuid(503),
      sourceDay: '2026-11-02',
      effortCount: 4,
      nearBestCount: 3,
      confidence: 'high',
      dataUsed: ['window=20min', 'window-days=90', 'efforts=4', 'near-best=3', 'best-age-days=12'],
      limits: ['indicative', '20min-may-not-be-maximal', 'no-lab-test'],
      algorithmVersion: 1,
    },
    tdee: {
      method: 'tdee-mifflin-plus-activities',
      unit: 'kJ',
      indicative: true,
      omittedReason: null,
      omittedDays: 1,
      days: [
        { day: addDays(range.to, -2), totalKj: 9000, basalKj: 7500, activityKj: 1500, confidence: 'medium', dataUsed: ['bmr=mifflin-st-jeor', 'activities=1'], limits: ['indicative', 'mifflin-population-average', 'net-energy-approximation'] },
        { day: addDays(range.to, -1), totalKj: 8000, basalKj: 7500, activityKj: 500, confidence: 'low', dataUsed: ['bmr=mifflin-st-jeor', 'activities=1'], limits: ['indicative', 'keytel-wide-error', 'net-energy-approximation'] },
      ],
      algorithmVersion: 1,
    },
    algorithmVersion: 1,
    recomputing: false,
    ...overrides,
  };
}

export function metricComparison(a: number, b: number): MetricComparisonEntry {
  return { a, b, difference: b - a, percentChange: a === 0 ? null : ((b - a) / a) * 100 };
}

export function totalsComparison(a: SummaryTotalsEntry, b: SummaryTotalsEntry): TotalsComparisonEntry {
  return {
    distance: metricComparison(a.distanceMeters, b.distanceMeters),
    movingTime: metricComparison(a.movingSeconds, b.movingSeconds),
    elevation: metricComparison(a.elevationGainMeters, b.elevationGainMeters),
    tss: metricComparison(a.tss, b.tss),
  };
}

export function compareResponse(
  a: { from: string; to: string },
  b: { from: string; to: string },
  overrides: Partial<CompareResponse> = {},
): CompareResponse {
  const aRun = totals({ distanceMeters: 40_000, movingSeconds: 14_400, elevationGainMeters: 0, tss: 200, activityCount: 4 });
  const bRun = totals({ distanceMeters: 50_000, movingSeconds: 16_200, elevationGainMeters: 120, tss: 250, activityCount: 5 });
  const bSwim = totals({ distanceMeters: 2000, movingSeconds: 2400, elevationGainMeters: 0, tss: 30, activityCount: 1 });
  return {
    a,
    b,
    method: 'period-comparison',
    total: totalsComparison(aRun, sumTotals([bRun, bSwim])),
    bySport: [
      { sport: 'run', comparison: totalsComparison(aRun, bRun) },
      { sport: 'swim', comparison: totalsComparison(totals(), bSwim) },
    ],
    algorithmVersion: 1,
    recomputing: false,
    ...overrides,
  };
}

// ------------------------------------------------------------------ Metriche di un'attività (dettaglio)

/** Tempo nelle zone di una metrica: `limits` sono i limiti interni (uno in meno delle zone), in bpm, W o m/s. */
export function activityZone(metric: string, limits: number[], seconds: number[], overrides: Partial<ActivityZoneEntry> = {}): ActivityZoneEntry {
  const methods: Record<string, string> = { hr: 'hr-karvonen-5', power: 'power-coggan-7', run_pace: 'run-pace-friel-5', swim_pace: 'swim-pace-css-5' };
  const units: Record<string, string> = { hr: 'bpm', power: 'W', run_pace: 'm/s', swim_pace: 'm/s' };
  return {
    metric,
    unit: units[metric] ?? 'm/s',
    method: methods[metric] ?? 'custom',
    limits,
    seconds,
    totalSeconds: seconds.reduce((sum, value) => sum + value, 0),
    ...overrides,
  };
}

/**
 * Metriche sintetiche di un'uscita in bici con potenza e frequenza cardiaca (giorno e istante di calcolo FISSI: i test non dipendono
 * dalla data odierna). I valori NON sono quelli di un utente vero. I test sostituiscono le parti che li riguardano.
 */
export function activityMetrics(activityId: string, overrides: Partial<ActivityMetricsResponse> = {}): ActivityMetricsResponse {
  return {
    activityId,
    sport: 'ride',
    day: '2026-11-18',
    load: { tss: 85.4, method: 'power-np-coggan' },
    normalizedPower: 212.4,
    intensityFactor: 0.853,
    pacePer100m: null,
    zones: [
      activityZone('hr', [120, 130, 140, 150], [600, 1200, 1800, 900, 300]),
      activityZone('power', [110, 150, 180, 210, 240, 300], [300, 600, 1500, 1200, 600, 300, 300]),
    ],
    records: [],
    vo2maxSample: null,
    energySample: null,
    omitted: [],
    anomalies: [],
    algorithmVersion: 1,
    computedAt: '2026-11-18T10:00:00+00:00',
    recomputing: false,
    ...overrides,
  };
}

/** Il giorno UTC corrente: gli intervalli predefiniti delle sezioni sono relativi a oggi. */
export const todayUtc = () => isoDay(new Date());
export { addDays as addDaysIso };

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
  'GET /activities/{id}/metrics': (call, state) => {
    const found = state.activityMetrics[call.path.split('/').at(-2)!];
    return found ? json(found) : problem('activity-not-found', 404);
  },
  'GET /load': (call) => {
    const { from = todayUtc(), to = todayUtc() } = queryOf(call);
    return json(loadResponse({ from, to }));
  },
  'GET /summaries': (call) => {
    const { period = 'week', from = todayUtc(), to = todayUtc() } = queryOf(call);
    return json(summariesResponse(period === 'month' ? 'month' : 'week', { from, to }));
  },
  'GET /records': () => json(recordsResponse(DEFAULT_RECORDS)),
  'GET /estimates': (call) => {
    const today = todayUtc();
    const { from = addDays(today, -29), to = today } = queryOf(call);
    return json(estimatesResponse({ from, to }));
  },
  'GET /compare': (call) => {
    const q = queryOf(call);
    const today = todayUtc();
    return json(
      compareResponse(
        { from: q.aFrom ?? today, to: q.aTo ?? today },
        { from: q.bFrom ?? today, to: q.bTo ?? today },
      ),
    );
  },
};

export interface StubOptions {
  values?: ProfileValueEntry[];
  proposals?: ProposalEntry[];
  zones?: ZonesResponse;
  load?: LoadSettings;
  recomputing?: boolean;
  /** Metriche per attività, per chiave (id dell'attività). */
  activityMetrics?: Record<string, ActivityMetricsResponse>;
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
    activityMetrics: options.activityMetrics ?? {},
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
