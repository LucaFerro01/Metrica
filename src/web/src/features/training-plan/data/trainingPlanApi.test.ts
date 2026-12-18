import { describe, expect, it, vi } from 'vitest';
import {
  json,
  problem,
  SERVER_DETAIL,
  SERVER_TITLE,
  stubTrainingPlanApi,
  templateResponse,
  uuid,
  validationProblem,
  calendarEntryItem,
  dashboardResponse,
  planSummary,
} from '@/test/fakeTrainingPlanApi';
import {
  copyCalendarEntry,
  createTemplate,
  deleteCalendarEntry,
  deleteTemplate,
  fetchCalendar,
  fetchDashboard,
  fetchPlans,
  fetchTemplate,
  fetchTemplates,
  ifMatch,
  moveCalendarEntry,
  replaceTemplate,
  TrainingPlanRequestError,
  trainingPlanKeys,
} from './trainingPlanApi';

// Livello dati di `training-plan`: le letture restituiscono i dati o lanciano un errore tipizzato (`kind`, stato, codice del `type`);
// le scritture non lanciano mai e restituiscono un `Result`; le modifiche di una risorsa esistente portano `If-Match` con la versione
// letta (un solo ETag forte tra virgolette). Del server si usa solo il codice del `type`, mai `title` o `detail`.

const document = {};
const request = { name: 'Fondo', sport: 'run', description: null, document };

describe('ifMatch', () => {
  it('scrive la versione come ETag forte tra virgolette', () => {
    expect(ifMatch(3)).toBe('"3"');
  });
});

describe('letture', () => {
  it('elenco dei template: GET /templates con il filtro per sport nella query', async () => {
    const api = stubTrainingPlanApi({ templates: [templateResponse(1)] });
    const result = await fetchTemplates('run');
    expect(result.items).toHaveLength(1);
    expect(api.lastCall()).toMatchObject({ method: 'GET', path: '/templates', search: '?sport=run' });
  });

  it('senza filtro non c\'è la query', async () => {
    const api = stubTrainingPlanApi();
    await fetchTemplates();
    expect(api.lastCall()?.search).toBe('');
  });

  it('calendario: GET /calendar con from e to (giorni UTC)', async () => {
    const api = stubTrainingPlanApi({ entries: [calendarEntryItem(1)] });
    const result = await fetchCalendar({ from: '2026-12-14', to: '2026-12-20' });
    expect(result.entries).toHaveLength(1);
    expect(api.lastCall()).toMatchObject({ path: '/calendar', search: '?from=2026-12-14&to=2026-12-20' });
  });

  it('Dashboard e piani', async () => {
    stubTrainingPlanApi({ dashboard: dashboardResponse({ today: '2026-12-17' }), plans: [planSummary(1)] });
    expect((await fetchDashboard()).today).toBe('2026-12-17');
    expect((await fetchPlans()).items).toHaveLength(1);
  });

  it('una lettura non lancia per i dati ma per gli errori, con un tipo che la UI sa tradurre', async () => {
    stubTrainingPlanApi({ override: (call) => (call.path === '/templates/' + uuid(9) ? problem('template-not-found', 404) : undefined) });
    const error = await fetchTemplate(uuid(9)).catch((e: unknown) => e);
    expect(error).toBeInstanceOf(TrainingPlanRequestError);
    expect(error).toMatchObject({ kind: 'not-found', status: 404, code: 'template-not-found' });
  });

  it.each([
    [400, 'bad-request'],
    [404, 'not-found'],
    [500, 'server'],
    [502, 'server'],
    [418, 'unexpected'],
  ])('lo stato %i diventa il tipo %s', async (status, kind) => {
    stubTrainingPlanApi({ override: () => new Response(null, { status }) });
    await expect(fetchDashboard()).rejects.toMatchObject({ kind, status });
  });

  it('errore di rete → kind network', async () => {
    vi.stubGlobal('fetch', vi.fn().mockRejectedValue(new TypeError('Failed to fetch')));
    await expect(fetchDashboard()).rejects.toMatchObject({ kind: 'network' });
  });

  it('una risposta 200 con una forma inattesa è un errore unexpected', async () => {
    stubTrainingPlanApi({ override: () => json({ no: 'dashboard' }) });
    await expect(fetchDashboard()).rejects.toMatchObject({ kind: 'unexpected', status: 200 });
  });

  it('non mette mai title o detail del server nell\'errore', async () => {
    stubTrainingPlanApi({ override: () => problem('internal-error', 500) });
    const error = (await fetchDashboard().catch((e: unknown) => e)) as Error;
    expect(error.message).not.toContain(SERVER_TITLE);
    expect(error.message).not.toContain(SERVER_DETAIL);
  });
});

describe('scritture e If-Match', () => {
  it('crea un template (senza If-Match) e restituisce un Result ok con la versione', async () => {
    const api = stubTrainingPlanApi();
    const result = await createTemplate(request);
    expect(result).toMatchObject({ ok: true, data: { name: 'Fondo', version: 1 } });
    expect(api.lastCall()).toMatchObject({ method: 'POST', path: '/templates', ifMatch: null, csrf: '1' });
  });

  it('sostituire un template invia If-Match con la versione letta', async () => {
    const api = stubTrainingPlanApi({ templates: [templateResponse(1, { version: 3 })] });
    const result = await replaceTemplate(uuid(1), 3, request);
    expect(result).toMatchObject({ ok: true, data: { version: 4 } });
    expect(api.lastCall()).toMatchObject({ method: 'PUT', path: `/templates/${uuid(1)}`, ifMatch: '"3"', csrf: '1' });
  });

  it('con una versione superata il Result è un problema 409 version-conflict (si ricarica)', async () => {
    stubTrainingPlanApi({ templates: [templateResponse(1, { version: 4 })] });
    const result = await replaceTemplate(uuid(1), 3, request);
    expect(result).toEqual({ ok: false, failure: { kind: 'problem', status: 409, code: 'version-conflict', fields: [] } });
  });

  it('cancellare invia If-Match e restituisce un Result senza dati', async () => {
    const api = stubTrainingPlanApi({ templates: [templateResponse(1, { version: 2 })], entries: [calendarEntryItem(1, { version: 5 })] });
    expect(await deleteTemplate(uuid(1), 2)).toEqual({ ok: true, data: undefined });
    expect(api.lastCall()).toMatchObject({ method: 'DELETE', ifMatch: '"2"' });
    expect(await deleteCalendarEntry(uuid(501), 5)).toEqual({ ok: true, data: undefined });
    expect(api.lastCall()).toMatchObject({ method: 'DELETE', path: `/calendar/entries/${uuid(501)}`, ifMatch: '"5"' });
  });

  it('sposta e copia una voce con If-Match e il giorno UTC nel corpo', async () => {
    const api = stubTrainingPlanApi({ entries: [calendarEntryItem(1, { version: 2 })] });
    const moved = await moveCalendarEntry(uuid(501), 2, '2026-12-18');
    expect(moved).toMatchObject({ ok: true, data: { day: '2026-12-18' } });
    expect(api.lastCall()).toMatchObject({ method: 'POST', path: `/calendar/entries/${uuid(501)}/move`, ifMatch: '"2"', body: { day: '2026-12-18' } });
    const copied = await copyCalendarEntry(uuid(501), 3, '2026-12-19');
    expect(copied.ok).toBe(true);
    expect(api.lastCall()).toMatchObject({ path: `/calendar/entries/${uuid(501)}/copy`, ifMatch: '"3"', body: { day: '2026-12-19' } });
  });

  it('una risorsa inesistente: 404 con il codice del tipo', async () => {
    stubTrainingPlanApi();
    expect(await deleteCalendarEntry(uuid(404), 1)).toMatchObject({ ok: false, failure: { kind: 'problem', status: 404, code: 'entry-not-found' } });
  });

  it('errori per campo di validation-failed: campo e codice, mai il testo del server', async () => {
    stubTrainingPlanApi({ override: () => validationProblem(['name', 'required'], ['document.steps[0].duration', 'out-of-range']) });
    const result = await createTemplate(request);
    expect(result).toEqual({
      ok: false,
      failure: {
        kind: 'problem',
        status: 400,
        code: 'validation-failed',
        fields: [
          { field: 'name', code: 'required' },
          { field: 'document.steps[0].duration', code: 'out-of-range' },
        ],
      },
    });
    expect(JSON.stringify(result)).not.toContain(SERVER_DETAIL);
  });

  it('428 e 400 di If-Match si riconoscono dal codice', async () => {
    stubTrainingPlanApi({ override: () => problem('precondition-required', 428) });
    expect(await deleteTemplate(uuid(1), 1)).toMatchObject({ failure: { status: 428, code: 'precondition-required' } });
    stubTrainingPlanApi({ override: () => problem('invalid-if-match', 400) });
    expect(await deleteTemplate(uuid(1), 1)).toMatchObject({ failure: { status: 400, code: 'invalid-if-match' } });
  });

  it('una scrittura non lancia mai: la rete assente è un Result network', async () => {
    vi.stubGlobal('fetch', vi.fn().mockRejectedValue(new TypeError('Failed to fetch')));
    expect(await createTemplate(request)).toEqual({ ok: false, failure: { kind: 'network' } });
  });

  it('un codice nuovo del server non rompe nulla: code undefined', async () => {
    stubTrainingPlanApi({ override: () => problem('codice-del-futuro', 409) });
    expect(await deleteTemplate(uuid(1), 1)).toMatchObject({ ok: false, failure: { status: 409, code: undefined } });
  });
});

describe('chiavi della cache', () => {
  it('hanno una radice comune per invalidare tutto insieme e includono i parametri', () => {
    expect(trainingPlanKeys.templates('run')).toEqual(['training-plan', 'templates', 'run']);
    expect(trainingPlanKeys.calendar({ from: '2026-12-14', to: '2026-12-20' })).toEqual(['training-plan', 'calendar', '2026-12-14', '2026-12-20']);
    expect(trainingPlanKeys.dashboard()[0]).toBe(trainingPlanKeys.all[0]);
  });
});
