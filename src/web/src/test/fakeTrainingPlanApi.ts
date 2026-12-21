import { vi } from 'vitest';
import type { components } from '@/shared/api/training-plan';

// API `training-plan` (dietro il gateway, `/api/training-plan/*`) simulata per i test del web: sostituisce il `fetch` globale, tiene
// in memoria template e voci di calendario con la loro versione e applica le regole di concorrenza del servizio (`If-Match` con un solo
// ETag forte: 428 se manca, 400 se malformato, 409 se superato). Nessuna rete, nessun server vero. Le forme sono quelle degli schemi
// generati; TUTTI i valori sono sintetici (nessun dato di salute reale). I problemi portano un `title` e un `detail` riconoscibili,
// per provare che il web non li mostra mai.

export type TemplateSummary = components['schemas']['TemplateSummary'];
export type TemplateResponse = components['schemas']['TemplateResponse'];
export type TemplateDetailResponse = components['schemas']['TemplateDetailResponse'];
export type TemplateRequest = components['schemas']['TemplateRequest'];
export type CalendarEntryItem = components['schemas']['CalendarEntryItem'];
export type CalendarEntryResponse = components['schemas']['CalendarEntryResponse'];
export type CalendarListResponse = components['schemas']['CalendarListResponse'];
export type DashboardResponse = components['schemas']['DashboardResponse'];
export type PlanSummary = components['schemas']['PlanSummary'];
export type PlanListResponse = components['schemas']['PlanListResponse'];
export type PlanResponse = components['schemas']['PlanResponse'];
export type PlanWarning = components['schemas']['PlanWarning'];
export type PlanDraftResponse = components['schemas']['PlanDraftResponse'];
export type PlanApplyResponse = components['schemas']['PlanApplyResponse'];
export type PlanComparisonResponse = components['schemas']['PlanComparisonResponse'];
export type PlanWeekComparison = components['schemas']['PlanWeekComparison'];
export type PlannedLoad = components['schemas']['PlannedLoad'];
export type ResolvedTemplate = components['schemas']['ResolvedTemplate'];
export type ResolvedStepEntry = components['schemas']['ResolvedStepEntry'];

export const SERVER_TITLE = 'TITOLO-DEL-SERVER';
export const SERVER_DETAIL = 'DETTAGLIO-DEL-SERVER';

const PREFIX = '/api/training-plan';

/** UUID deterministico per numero (versione 4, variante RFC). */
export function uuid(n: number): string {
  return `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;
}

export function plannedLoad(overrides: Partial<PlannedLoad> = {}): PlannedLoad {
  return {
    durationSeconds: 3600,
    durationPartial: false,
    distanceMeters: 10000,
    distancePartial: false,
    loadTss: 55,
    loadPartial: false,
    ...overrides,
  };
}

export function templateSummary(n: number, overrides: Partial<TemplateSummary> = {}): TemplateSummary {
  return {
    id: uuid(n),
    name: `Template sintetico ${n}`,
    sport: 'run',
    description: null,
    schemaVersion: 1,
    version: 1,
    createdAt: '2026-12-01T10:00:00+00:00',
    updatedAt: '2026-12-01T10:00:00+00:00',
    durationSeconds: 3600,
    durationPartial: false,
    distanceMeters: 10000,
    distancePartial: false,
    ...overrides,
  };
}

export function templateResponse(n: number, overrides: Partial<TemplateResponse> = {}): TemplateResponse {
  const { id, name, sport, description, schemaVersion, version, createdAt, updatedAt } = templateSummary(n);
  return { id, name, sport, description, schemaVersion, version, createdAt, updatedAt, document: {}, ...overrides };
}

/** Totali risolti sintetici: tutto noto e completo, salvo quanto si sovrascrive. */
export function resolvedTotals(overrides: Partial<ResolvedTemplate['totals']> = {}): ResolvedTemplate['totals'] {
  return {
    durationSeconds: 3600,
    durationPartial: false,
    durationPartialReasons: [],
    distanceMeters: 10000,
    distancePartial: false,
    distancePartialReasons: [],
    loadTss: 55,
    loadPartial: false,
    loadPartialReasons: [],
    loadMethods: ['pace-run-rtss'],
    loadMethodNote: 'NOTA-DEL-SERVER',
    ...overrides,
  };
}

/** Step risolto sintetico (una corsa a tempo con intensità nota), sovrascrivibile. */
export function resolvedStep(path: string, overrides: Partial<ResolvedStepEntry> = {}): ResolvedStepEntry {
  return {
    path,
    kind: 'work',
    durationKind: 'time',
    durationSeconds: 600,
    distanceMeters: 2000,
    durationUnknownReason: null,
    distanceUnknownReason: null,
    repetitions: 1,
    status: 'resolved',
    unresolvedReason: null,
    origin: 'relative',
    basis: 'zone',
    relativeUnresolvedReason: null,
    target: { unit: 's/km', min: 290, max: 310 },
    load: { tss: 10, totalTss: 10, intensityFactor: 0.9, method: 'pace-run-rtss', omissionReason: null, primaryOmittedReason: null },
    ...overrides,
  };
}

export function resolvedTemplate(steps: ResolvedStepEntry[] = [resolvedStep('nodes[0]')], totals: Partial<ResolvedTemplate['totals']> = {}): ResolvedTemplate {
  return { segments: [{ path: 'nodes', sport: 'run', transitionSeconds: null, steps }], totals: resolvedTotals(totals) };
}

export function calendarEntryItem(n: number, overrides: Partial<CalendarEntryItem> = {}): CalendarEntryItem {
  return {
    id: uuid(500 + n),
    day: '2026-12-14',
    sport: 'run',
    title: `Voce sintetica ${n}`,
    version: 1,
    planId: null,
    phase: null,
    editedByUser: false,
    state: 'planned',
    notMatchableReason: null,
    match: null,
    planned: plannedLoad(),
    segments: [],
    createdAt: '2026-12-01T10:00:00+00:00',
    updatedAt: '2026-12-01T10:00:00+00:00',
    matchState: 'none',
    dissolvedReason: null,
    adherence: null,
    ...overrides,
  };
}

export function planSummary(n: number, overrides: Partial<PlanSummary> = {}): PlanSummary {
  return {
    id: uuid(900 + n),
    name: `Piano sintetico ${n}`,
    sport: 'run',
    goalName: null,
    goalDate: null,
    startDate: null,
    weeks: 8,
    version: 1,
    createdAt: '2026-12-01T10:00:00+00:00',
    updatedAt: '2026-12-01T10:00:00+00:00',
    ...overrides,
  };
}

export function planWarning(code: string, location: string, message = 'Avviso di prova: convenzione, non soglia di sicurezza.'): PlanWarning {
  return { code, message, location };
}

/** Documento di piano sintetico minimo (una base di `weeks` settimane da 5 ore), nella forma del JSON del servizio. */
export function simplePlanDocument(weeks = 4, sport = 'run'): Record<string, unknown> {
  return {
    schemaVersion: 1,
    sport,
    mesocycles: [{ phase: 'base', microcycles: Array.from({ length: weeks }, () => ({ targetHours: 5, isRecovery: false, workouts: [] })) }],
  };
}

/** Una settimana del confronto: pianificata (obiettivo in ore e TSS), futura e senza svolto, salvo quanto si sovrascrive. */
export function planWeek(index: number, start: string, overrides: Partial<PlanWeekComparison> = {}): PlanWeekComparison {
  return {
    weekIndex: index,
    start,
    end: dayOf(dayMs(start) + 6 * 86_400_000),
    state: 'future',
    isPartial: false,
    phase: 'base',
    isRecovery: false,
    plannedTargetTss: 300,
    plannedTargetHours: 5,
    plannedEntryCount: 0,
    plannedEntriesTss: null,
    plannedEntriesTssPartial: false,
    plannedEntriesHours: null,
    plannedEntriesHoursPartial: false,
    plannedTss: 300,
    plannedTssSource: 'target',
    plannedHours: 5,
    plannedHoursSource: 'target',
    performedTss: null,
    performedHours: null,
    tssDeviation: null,
    tssDeviationPercent: null,
    hoursDeviation: null,
    hoursDeviationPercent: null,
    tssAdherence: null,
    hoursAdherence: null,
    ...overrides,
  };
}

export function planComparison(planId: string, weeks: PlanWeekComparison[], overrides: Partial<PlanComparisonResponse> = {}): PlanComparisonResponse {
  return {
    planId,
    startDate: weeks[0]?.start ?? '2026-12-21',
    endDate: weeks.at(-1)?.end ?? '2026-12-27',
    today: '2026-12-16',
    analytics: { available: true, reason: null },
    weeks,
    ...overrides,
  };
}

export function dashboardResponse(overrides: Partial<DashboardResponse> = {}): DashboardResponse {
  return {
    today: '2026-12-16',
    week: { from: '2026-12-14', to: '2026-12-20' },
    analytics: { available: true, reason: null },
    entries: [],
    plannedLoad: { entryCount: 0, week: plannedLoad({ durationSeconds: 0, distanceMeters: 0, loadTss: 0 }), days: [] },
    performedLoad: null,
    performedLoadUnavailableReason: null,
    adherence: {
      matchedEntryCount: 0,
      volume: { durationRatio: null, distanceRatio: null } as DashboardResponse['adherence']['volume'],
      load: null,
      loadUnavailableReason: null,
    },
    upcoming: [],
    activePlan: null,
    ...overrides,
  };
}

const MS_PER_DAY = 86_400_000;
const dayMs = (day: string) => Date.parse(`${day}T00:00:00Z`);
const dayOf = (ms: number) => new Date(ms).toISOString().slice(0, 10);
const isRealDay = (day: string) => /^\d{4}-\d{2}-\d{2}$/.test(day) && !Number.isNaN(dayMs(day)) && dayOf(dayMs(day)) === day;
/** Lunedì della settimana ISO del giorno (aritmetica UTC, senza fuso). */
const mondayOf = (day: string) => dayOf(dayMs(day) - ((new Date(dayMs(day)).getUTCDay() + 6) % 7) * MS_PER_DAY);

/** Somma di un campo pianificato come il servizio: i valori noti si sommano; `null` e `partial` rendono il totale parziale; nessun valore noto = `null`. */
function sumPlanned(items: PlannedLoad[], value: 'durationSeconds' | 'distanceMeters' | 'loadTss', partial: 'durationPartial' | 'distancePartial' | 'loadPartial') {
  const known = items.map((item) => item[value]).filter((x): x is number => x !== null);
  return {
    [value]: known.length === 0 ? null : known.reduce((a, b) => a + b, 0),
    [partial]: items.some((item) => item[partial] || item[value] === null),
  };
}

export function sumPlannedLoad(items: PlannedLoad[]): PlannedLoad {
  return {
    ...sumPlanned(items, 'durationSeconds', 'durationPartial'),
    ...sumPlanned(items, 'distanceMeters', 'distancePartial'),
    ...sumPlanned(items, 'loadTss', 'loadPartial'),
  } as PlannedLoad;
}

/**
 * Risposta di `GET /calendar`: le sole voci dell'intervallo (estremi inclusi, per giorno e poi per id), i totali dei giorni con voci e
 * quelli delle settimane lunedì-domenica che le contengono (sommano solo le voci dell'intervallo).
 */
export function calendarList(range: { from: string; to: string }, entries: CalendarEntryItem[] = [], today = '2026-12-16'): CalendarListResponse {
  const inRange = entries.filter((entry) => entry.day >= range.from && entry.day <= range.to).sort((a, b) => a.day.localeCompare(b.day) || a.id.localeCompare(b.id));
  const byKey = (key: (entry: CalendarEntryItem) => string) => {
    const groups = new Map<string, CalendarEntryItem[]>();
    for (const entry of inRange) groups.set(key(entry), [...(groups.get(key(entry)) ?? []), entry]);
    return [...groups.entries()].sort(([a], [b]) => a.localeCompare(b));
  };
  return {
    from: range.from,
    to: range.to,
    today,
    analytics: { available: true, reason: null },
    entries: inRange,
    days: byKey((entry) => entry.day).map(([day, items]) => ({ day, entryCount: items.length, planned: sumPlannedLoad(items.map((item) => item.planned)) })),
    weeks: byKey((entry) => mondayOf(entry.day)).map(([start, items]) => ({
      start,
      end: dayOf(dayMs(start) + 6 * MS_PER_DAY),
      entryCount: items.length,
      planned: sumPlannedLoad(items.map((item) => item.planned)),
    })),
  };
}

/** Risposta JSON (200 di predefinito). */
export function json(body: unknown, status = 200, headers: Record<string, string> = {}): Response {
  return Response.json(body, { status, headers });
}

export const noContent = () => new Response(null, { status: 204 });

/** Problema con `type` `urn:metrica:problem:<codice>` e testi del server riconoscibili (che il web non deve mai mostrare). */
export function problem(code: string, status: number): Response {
  return new Response(JSON.stringify({ type: `urn:metrica:problem:${code}`, title: SERVER_TITLE, status, detail: SERVER_DETAIL }), {
    status,
    headers: { 'content-type': 'application/problem+json' },
  });
}

/** 400 `validation-failed` con un errore per campo `[campo, codice]`. */
export function validationProblem(...errors: [field: string, code: string][]): Response {
  return new Response(
    JSON.stringify({
      type: 'urn:metrica:problem:validation-failed',
      title: SERVER_TITLE,
      status: 400,
      detail: SERVER_DETAIL,
      errors: errors.map(([field, code]) => ({ field, type: `urn:metrica:problem:${code}` })),
    }),
    { status: 400, headers: { 'content-type': 'application/problem+json' } },
  );
}

/** Controlli di `from`/`to` come il servizio: date reali (invalid-query), `from` non dopo `to` (invalid-range), al massimo 366 giorni (range-too-large). */
function readRange(url: URL): { from: string; to: string } | Response {
  const from = url.searchParams.get('from') ?? '';
  const to = url.searchParams.get('to') ?? '';
  if (!isRealDay(from) || !isRealDay(to)) return problem('invalid-query', 400);
  if (from > to) return problem('invalid-range', 400);
  if ((dayMs(to) - dayMs(from)) / MS_PER_DAY + 1 > 366) return problem('range-too-large', 400);
  return { from, to };
}

export interface Call {
  method: string;
  /** Percorso senza il prefisso `/api/training-plan`. */
  path: string;
  search: string;
  csrf: string | null;
  ifMatch: string | null;
  body: unknown;
}

export interface StubOptions {
  templates?: TemplateResponse[];
  /** Dati risolti per template (`GET /templates/{id}`); di predefinito nessuno step e totali completi. */
  resolved?: Record<string, ResolvedTemplate>;
  /** Cifre dell'elenco per template (durata, distanza, parzialità). */
  summaries?: Record<string, Partial<TemplateSummary>>;
  /** Stato di analytics nella lettura di un template. */
  analytics?: { available: boolean; reason: string | null };
  /** Corpo e intestazioni del FIT (`GET /templates/{id}/export.fit`). */
  fit?: { warnings?: string; disposition?: string };
  /** Intestazione dell'ICS (`GET /calendar/export.ics`). */
  ics?: { disposition?: string };
  entries?: CalendarEntryItem[];
  plans?: PlanSummary[];
  /** Documento di ogni piano (per id); di predefinito una base sintetica con le settimane del riepilogo. */
  planDocuments?: Record<string, unknown>;
  /** Avvisi di ogni piano (per id), restituiti da lettura e salvataggio. */
  planWarnings?: Record<string, PlanWarning[]>;
  /** Massimo di piani per utente (di predefinito 50, come il servizio). */
  planLimit?: number;
  /** Risposta della bozza (`POST /plans/draft`), anche in funzione della richiesta. */
  draft?: PlanDraftResponse | ((body: unknown) => PlanDraftResponse);
  /** Confronto di ogni piano (per id); di predefinito tutte le settimane future, solo pianificate. */
  comparison?: Record<string, PlanComparisonResponse>;
  /** Esiti successivi di `apply` (uno per chiamata, in ordine): conteggi e voci preservate; `startDate` e `version` li mette il finto servizio. */
  applyResults?: Partial<PlanApplyResponse>[];
  /** Errori per campo del salvataggio (`POST`/`PUT /plans`): se restituisce un elenco, il corpo non è valido. */
  planValidate?: (body: unknown) => [field: string, code: string][] | undefined;
  dashboard?: DashboardResponse;
  /** Sostituisce la risposta di un percorso (es. `GET /calendar`): per provare errori e stati. */
  override?: (call: Call) => Response | undefined;
}

/**
 * Esito del controllo di `If-Match` come lo fa il servizio sulla versione corrente della risorsa: assente → 428,
 * non un solo ETag forte con un intero positivo tra virgolette (compresi `*`, `"0"` e gli zeri iniziali) → 400, diverso dalla versione → 409; `undefined` se va bene.
 */
export function checkIfMatch(header: string | null, version: number): Response | undefined {
  if (header === null) return problem('precondition-required', 428);
  if (!/^"[1-9]\d*"$/.test(header)) return problem('invalid-if-match', 400);
  if (header !== `"${version}"`) return problem('version-conflict', 409);
  return undefined;
}

function idOf(path: string, prefix: string): string | undefined {
  const rest = path.slice(prefix.length);
  return rest.startsWith('/') ? rest.slice(1).split('/')[0] : undefined;
}

export function stubTrainingPlanApi(options: StubOptions = {}) {
  const templates = new Map((options.templates ?? []).map((t) => [t.id, t]));
  const entries = new Map((options.entries ?? []).map((e) => [e.id, e]));
  /** Documento di ogni voce creata dal finto servizio (copia di quello del template, snapshot). */
  const documents = new Map<string, unknown>();
  const plans = new Map((options.plans ?? []).map((p) => [p.id, p]));
  /** Documento di ogni piano: quello indicato nelle opzioni o una base sintetica. */
  const planDocs = new Map<string, Record<string, unknown>>(
    (options.plans ?? []).map((p) => [p.id, (options.planDocuments?.[p.id] as Record<string, unknown> | undefined) ?? simplePlanDocument(p.weeks, p.sport)]),
  );
  const applyResults = [...(options.applyResults ?? [])];
  const calls: Call[] = [];
  let nextId = 5000;

  /** Registra un piano con il suo documento e ne ricalcola le colonne derivate (obiettivo, data di inizio, settimane) come il servizio. */
  function storePlan(summary: PlanSummary, document: Record<string, unknown>): PlanSummary {
    const goal = document.goal as { name?: string; date?: string } | undefined;
    const mesocycles = (document.mesocycles as { microcycles?: unknown[] }[] | undefined) ?? [];
    const stored: PlanSummary = {
      ...summary,
      goalName: goal?.name ?? null,
      goalDate: goal?.date ?? null,
      startDate: (document.startDate as string | undefined) ?? null,
      weeks: mesocycles.reduce((total, meso) => total + (meso.microcycles?.length ?? 0), 0),
    };
    plans.set(stored.id, stored);
    planDocs.set(stored.id, document);
    return stored;
  }

  function planResponse(summary: PlanSummary, document: Record<string, unknown> = planDocs.get(summary.id) ?? {}): PlanResponse {
    return { ...summary, schemaVersion: 1, document: document as PlanResponse['document'], warnings: options.planWarnings?.[summary.id] ?? [] };
  }

  async function handle(request: Request): Promise<Response> {
    const url = new URL(request.url);
    const body: unknown = ['POST', 'PUT', 'PATCH'].includes(request.method) ? await request.json().catch(() => undefined) : undefined;
    const path = url.pathname.startsWith(PREFIX) ? url.pathname.slice(PREFIX.length) : url.pathname;
    const call: Call = {
      method: request.method,
      path,
      search: url.search,
      csrf: request.headers.get('X-Metrica-Csrf'),
      ifMatch: request.headers.get('If-Match'),
      body,
    };
    calls.push(call);
    const overridden = options.override?.(call);
    if (overridden) return overridden;
    const key = `${request.method} ${path}`;

    if (key === 'GET /templates') {
      const sport = url.searchParams.get('sport');
      const items = [...templates.values()]
        .filter((t) => !sport || t.sport === sport)
        .map((t) => ({ ...templateSummary(0, { ...t, ...options.summaries?.[t.id] }) }));
      return json({ items, limit: 500 });
    }
    if (key === 'POST /templates') {
      const created = templateResponse(0, { ...(body as TemplateRequest), id: uuid(++nextId), version: 1 });
      templates.set(created.id, created);
      return json(created, 201, { ETag: '"1"', Location: `/templates/${created.id}` });
    }
    if (path.startsWith('/templates/')) {
      const current = templates.get(idOf(path, '/templates') ?? '');
      if (!current) return problem('template-not-found', 404);
      if (path.endsWith('/export.fit')) {
        const document = current.document as { segments?: unknown[] } | undefined;
        const multisport = Array.isArray(document?.segments);
        const segment = url.searchParams.get('segment');
        if (!multisport && segment !== null) return problem('segment-not-applicable', 400);
        if (multisport && segment === null) return problem('segment-required', 400);
        const headers: Record<string, string> = {
          'content-type': 'application/octet-stream',
          'content-disposition': options.fit?.disposition ?? `attachment; filename="workout${segment === null ? '' : `-${Number(segment) + 1}`}.fit"`,
        };
        if (options.fit?.warnings) headers['x-metrica-export-warnings'] = options.fit.warnings;
        return new Response(new Uint8Array([0x0e, 0x10, 0x00, 0x00]), { status: 200, headers });
      }
      if (request.method === 'GET') {
        return json(
          { ...current, analytics: options.analytics ?? { available: true, reason: null }, resolved: options.resolved?.[current.id] ?? resolvedTemplate([], {}) },
          200,
          { ETag: `"${current.version}"` },
        );
      }
      const failed = checkIfMatch(call.ifMatch, current.version);
      if (failed) return failed;
      if (request.method === 'PUT') {
        const updated = { ...current, ...(body as TemplateRequest), version: current.version + 1 };
        templates.set(current.id, updated);
        return json(updated, 200, { ETag: `"${updated.version}"` });
      }
      if (request.method === 'DELETE') {
        templates.delete(current.id);
        return noContent();
      }
    }

    if (key === 'POST /calendar/entries') {
      const request_ = body as { day?: string; templateId?: string | null } | undefined;
      if (!request_?.day) return validationProblem(['day', 'required']);
      if (!/^\d{4}-\d{2}-\d{2}$/.test(request_.day)) return validationProblem(['day', 'invalid-format']);
      const source = request_.templateId ? templates.get(request_.templateId) : undefined;
      if (!source) return problem('template-not-found', 404);
      const created = calendarEntryItem(0, { id: uuid(++nextId), day: request_.day, sport: source.sport, title: source.name });
      entries.set(created.id, created);
      documents.set(created.id, source.document);
      return json({ ...created, schemaVersion: 1, document: source.document }, 201, { ETag: '"1"', Location: `/calendar/entries/${created.id}` });
    }

    if (key === 'GET /calendar') {
      const range = readRange(url);
      if (range instanceof Response) return range;
      return json(calendarList(range, [...entries.values()]));
    }
    if (key === 'GET /calendar/export.ics') {
      const range = readRange(url);
      if (range instanceof Response) return range;
      return new Response('BEGIN:VCALENDAR\r\nVERSION:2.0\r\nEND:VCALENDAR\r\n', {
        status: 200,
        headers: {
          'content-type': 'text/calendar; charset=utf-8',
          'content-disposition': options.ics?.disposition ?? 'attachment; filename="metrica-calendario.ics"',
        },
      });
    }
    if (path.startsWith('/calendar/entries/')) {
      const current = entries.get(idOf(path, '/calendar/entries') ?? '');
      if (!current) return problem('entry-not-found', 404);
      if (request.method === 'GET') {
        return json(
          { ...current, schemaVersion: 1, document: documents.get(current.id) ?? {}, analytics: { available: true, reason: null }, resolved: resolvedTemplate([], {}) },
          200,
          { ETag: `"${current.version}"` },
        );
      }
      const failed = checkIfMatch(call.ifMatch, current.version);
      if (failed) return failed;
      if (request.method === 'DELETE') {
        entries.delete(current.id);
        return noContent();
      }
      if (request.method === 'PUT') {
        const replacement = body as { title?: string; sport?: string; document?: unknown } | undefined;
        if (!replacement?.title?.trim()) return validationProblem(['title', 'required']);
        const replaced = { ...current, title: replacement.title, sport: replacement.sport ?? current.sport, version: current.version + 1, editedByUser: true };
        entries.set(current.id, replaced);
        documents.set(current.id, replacement.document);
        return json({ ...replaced, schemaVersion: 1, document: replacement.document }, 200, { ETag: `"${replaced.version}"` });
      }
      if (request.method === 'POST' && (path.endsWith('/move') || path.endsWith('/copy'))) {
        const day = (body as { day?: string } | undefined)?.day;
        if (day === undefined || day === '') return validationProblem(['day', 'required']);
        if (!isRealDay(day)) return validationProblem(['day', 'invalid-format']);
        if (path.endsWith('/move')) {
          // Lo stesso giorno è un successo senza scrittura: stessa versione, stesso ETag.
          if (day === current.day) return json(current, 200, { ETag: `"${current.version}"` });
          const moved = { ...current, day, version: current.version + 1, editedByUser: true };
          entries.set(current.id, moved);
          return json(moved, 200, { ETag: `"${moved.version}"` });
        }
        const copy = {
          ...current,
          id: uuid(++nextId),
          day,
          version: 1,
          editedByUser: false,
          planId: null,
          phase: null,
          state: 'planned',
          match: null,
          matchState: 'none',
          dissolvedReason: null,
          adherence: null,
        };
        entries.set(copy.id, copy);
        documents.set(copy.id, documents.get(current.id) ?? {});
        return json(copy, 201, { ETag: '"1"', Location: `/calendar/entries/${copy.id}` });
      }
    }


    if (key === 'GET /plans') return json({ items: [...plans.values()], limit: options.planLimit ?? 50 });
    if (key === 'POST /plans') {
      const invalid = options.planValidate?.(body);
      if (invalid && invalid.length > 0) return validationProblem(...invalid);
      if (plans.size >= (options.planLimit ?? 50)) return problem('limit-exceeded', 409);
      const request_ = body as { name: string; sport: string; document: Record<string, unknown> };
      const created = planSummary(0, { id: uuid(++nextId), name: request_.name, sport: request_.sport, version: 1 });
      const stored = storePlan(created, request_.document);
      return json(planResponse(stored), 201, { ETag: '"1"', Location: `/plans/${created.id}` });
    }
    if (key === 'POST /plans/draft') {
      const draft_ = body as { raceDate?: string; weeklyHours?: number; availableDays?: unknown[] } | undefined;
      if (!draft_?.raceDate) return validationProblem(['raceDate', 'required']);
      if (typeof draft_.weeklyHours !== 'number' || draft_.weeklyHours < 1 || draft_.weeklyHours > 100) return validationProblem(['weeklyHours', 'out-of-range']);
      if (!Array.isArray(draft_.availableDays) || draft_.availableDays.length === 0) return validationProblem(['availableDays', 'required']);
      const response = typeof options.draft === 'function' ? options.draft(body) : options.draft;
      return json(response ?? { plan: simplePlanDocument(8), assumptions: [{ id: 'convention', text: 'Ipotesi di prova.' }], warnings: [] });
    }
    if (path.startsWith('/plans/')) {
      const current = plans.get(idOf(path, '/plans') ?? '');
      if (!current) return problem('plan-not-found', 404);
      const document = planDocs.get(current.id) ?? simplePlanDocument(current.weeks, current.sport);
      if (path.endsWith('/comparison')) {
        if (current.startDate === null) return problem('plan-not-applied', 400);
        const fixed = options.comparison?.[current.id];
        if (fixed) return json(fixed);
        const start = current.startDate;
        return json(planComparison(current.id, Array.from({ length: current.weeks }, (_, week) => planWeek(week, dayOf(dayMs(start) + week * 7 * 86_400_000), { weekIndex: week }))));
      }
      if (request.method === 'GET') return json(planResponse(current, document), 200, { ETag: `"${current.version}"` });
      const failed = checkIfMatch(call.ifMatch, current.version);
      if (failed) return failed;
      if (request.method === 'DELETE') {
        plans.delete(current.id);
        planDocs.delete(current.id);
        return noContent();
      }
      if (request.method === 'PUT') {
        const invalid = options.planValidate?.(body);
        if (invalid && invalid.length > 0) return validationProblem(...invalid);
        const request_ = body as { name: string; sport: string; document: Record<string, unknown> };
        const stored = storePlan({ ...current, name: request_.name, sport: request_.sport, version: current.version + 1 }, request_.document);
        return json(planResponse(stored), 200, { ETag: `"${stored.version}"` });
      }
      if (request.method === 'POST' && path.endsWith('/apply')) {
        const startDate = (body as { startDate?: string } | undefined)?.startDate;
        if (startDate === undefined || startDate === '') return validationProblem(['startDate', 'required']);
        if (!isRealDay(startDate)) return validationProblem(['startDate', 'invalid-format']);
        const applied = storePlan({ ...current, version: current.version + 1 }, { ...document, startDate });
        return json(
          { replaced: 0, preserved: 0, preservedEntries: [], added: 0, unchanged: 0, ...applyResults.shift(), startDate, version: applied.version } satisfies PlanApplyResponse,
          200,
          { ETag: `"${applied.version}"` },
        );
      }
    }
    if (key === 'GET /dashboard') return json(options.dashboard ?? dashboardResponse());
    return problem('not-found', 404);
  }

  const fetchMock = vi.fn(handle);
  vi.stubGlobal('fetch', fetchMock);
  return { fetch: fetchMock, calls, templates, entries, plans, planDocuments: planDocs, lastCall: () => calls.at(-1) };
}
