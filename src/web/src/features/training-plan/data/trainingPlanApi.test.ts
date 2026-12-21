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
  planComparison,
  planSummary,
  planWeek,
  simplePlanDocument,
} from '@/test/fakeTrainingPlanApi';
import {
  applyPlan,
  copyCalendarEntry,
  createPlan,
  createTemplate,
  deleteCalendarEntry,
  deletePlan,
  deleteTemplate,
  draftPlan,
  fetchCalendar,
  fetchDashboard,
  fetchPlan,
  fetchPlanComparison,
  fetchPlans,
  fetchTemplate,
  fetchTemplates,
  ifMatch,
  moveCalendarEntry,
  replacePlan,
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

describe('piani periodizzati', () => {
  const planRequest = { name: 'Piano di prova', sport: 'run', document: simplePlanDocument(6) as never };

  it('legge elenco, piano (con documento e avvisi) e confronto', async () => {
    const api = stubTrainingPlanApi({ plans: [planSummary(1, { startDate: '2026-12-21', weeks: 2 })] });
    expect((await fetchPlans()).limit).toBe(50);
    const detail = await fetchPlan(uuid(901));
    expect(detail).toMatchObject({ id: uuid(901), version: 1, warnings: [] });
    expect(api.lastCall()).toMatchObject({ method: 'GET', path: `/plans/${uuid(901)}` });
    const comparison = await fetchPlanComparison(uuid(901));
    expect(comparison.weeks).toHaveLength(2);
    expect(api.lastCall()?.path).toBe(`/plans/${uuid(901)}/comparison`);
  });

  it('il confronto con una settimana a cui manca un campo, o di tipo sbagliato, è una risposta inattesa (guardia su ogni campo)', async () => {
    const week = planWeek(0, '2026-12-21');
    const cases: [string, unknown][] = [];
    for (const field of Object.keys(week)) {
      cases.push([`manca ${field}`, Object.fromEntries(Object.entries(week).filter(([key]) => key !== field))]);
      cases.push([`${field} di tipo sbagliato`, { ...week, [field]: { sbagliato: true } }]);
    }
    expect(cases.length).toBeGreaterThan(40);
    for (const [label, broken] of cases) {
      stubTrainingPlanApi({ plans: [planSummary(1, { startDate: '2026-12-21', weeks: 1 })], comparison: { [uuid(901)]: planComparison(uuid(901), [broken as never]) } });
      const error = await fetchPlanComparison(uuid(901)).catch((e: unknown) => e);
      expect(error, label).toMatchObject({ kind: 'unexpected' });
    }
  });

  it('il confronto valido, anche con tutti i valori derivati a null, passa la guardia', async () => {
    stubTrainingPlanApi({ plans: [planSummary(1, { startDate: '2026-12-21', weeks: 1 })], comparison: { [uuid(901)]: planComparison(uuid(901), [planWeek(0, '2026-12-21', { plannedTargetTss: null, plannedTss: null, plannedTssSource: null })]) } });
    expect((await fetchPlanComparison(uuid(901))).weeks).toHaveLength(1);
  });

  it('il confronto con la testata incompleta (planId, date, analytics) è una risposta inattesa', async () => {
    const good = planComparison(uuid(901), [planWeek(0, '2026-12-21')]);
    for (const broken of [{ ...good, planId: 5 }, { ...good, today: undefined }, { ...good, startDate: null }, { ...good, analytics: { available: 'sì' } }]) {
      stubTrainingPlanApi({ plans: [planSummary(1, { startDate: '2026-12-21', weeks: 1 })], comparison: { [uuid(901)]: broken as never } });
      expect(await fetchPlanComparison(uuid(901)).catch((e: unknown) => e)).toMatchObject({ kind: 'unexpected' });
    }
  });

  it('il confronto di un piano non applicato è un errore bad-request con codice plan-not-applied', async () => {
    stubTrainingPlanApi({ plans: [planSummary(1)] });
    const error = (await fetchPlanComparison(uuid(901)).catch((e: unknown) => e)) as TrainingPlanRequestError;
    expect(error).toMatchObject({ kind: 'bad-request', status: 400, code: 'plan-not-applied' });
  });

  it('un piano che non c\'è: not-found con il codice plan-not-found', async () => {
    stubTrainingPlanApi();
    expect(await fetchPlan(uuid(1)).catch((e: unknown) => e)).toMatchObject({ kind: 'not-found', code: 'plan-not-found' });
  });

  it('crea un piano (POST /plans senza If-Match) e restituisce versione 1 con le colonne derivate dal documento', async () => {
    const api = stubTrainingPlanApi();
    const result = await createPlan(planRequest);
    expect(result).toMatchObject({ ok: true, data: { name: 'Piano di prova', version: 1, startDate: null, warnings: [] } });
    expect(api.lastCall()).toMatchObject({ method: 'POST', path: '/plans', ifMatch: null, csrf: '1', body: planRequest });
  });

  it('sostituire un piano invia If-Match con la versione letta; con una versione superata il Result è 409 version-conflict', async () => {
    const api = stubTrainingPlanApi({ plans: [planSummary(1, { version: 3 })] });
    expect(await replacePlan(uuid(901), 3, planRequest)).toMatchObject({ ok: true, data: { version: 4 } });
    expect(api.lastCall()).toMatchObject({ method: 'PUT', path: `/plans/${uuid(901)}`, ifMatch: '"3"' });
    expect(await replacePlan(uuid(901), 3, planRequest)).toEqual({ ok: false, failure: { kind: 'problem', status: 409, code: 'version-conflict', fields: [] } });
  });

  it('cancellare invia If-Match', async () => {
    const api = stubTrainingPlanApi({ plans: [planSummary(1, { version: 2 })] });
    expect(await deletePlan(uuid(901), 2)).toEqual({ ok: true, data: undefined });
    expect(api.lastCall()).toMatchObject({ method: 'DELETE', path: `/plans/${uuid(901)}`, ifMatch: '"2"' });
    expect(api.plans.size).toBe(0);
  });

  it('la bozza è senza stato: POST /plans/draft restituisce piano, ipotesi e avvisi e non salva nulla', async () => {
    const api = stubTrainingPlanApi();
    const result = await draftPlan({ raceName: null, raceType: null, raceDate: '2027-03-14', sport: 'run', weeklyHours: 6, availableDays: ['monday', 'wednesday'], startDate: null });
    expect(result).toMatchObject({ ok: true, data: { assumptions: [{ id: 'convention' }], warnings: [] } });
    expect(api.lastCall()).toMatchObject({ method: 'POST', path: '/plans/draft', ifMatch: null });
    expect(api.plans.size).toBe(0);
  });

  it('applicare invia If-Match e la data di inizio, e restituisce i conteggi con la nuova versione', async () => {
    const api = stubTrainingPlanApi({
      plans: [planSummary(1, { version: 2 })],
      applyResults: [{ replaced: 3, preserved: 1, preservedEntries: [{ entryId: uuid(501), reason: 'modified' }], added: 2, unchanged: 4 }],
    });
    const result = await applyPlan(uuid(901), 2, '2026-12-21');
    expect(result).toMatchObject({ ok: true, data: { replaced: 3, preserved: 1, added: 2, unchanged: 4, startDate: '2026-12-21', version: 3 } });
    expect(api.lastCall()).toMatchObject({ method: 'POST', path: `/plans/${uuid(901)}/apply`, ifMatch: '"2"', body: { startDate: '2026-12-21' } });
  });

  it('errori per campo di un salvataggio: percorso con prefisso document. e codice, mai il testo del server', async () => {
    stubTrainingPlanApi({ planValidate: () => [['document.mesocycles[0].microcycles[1].targetHours', 'out-of-range'], ['name', 'required']] });
    const result = await createPlan(planRequest);
    expect(result).toEqual({
      ok: false,
      failure: {
        kind: 'problem',
        status: 400,
        code: 'validation-failed',
        fields: [
          { field: 'document.mesocycles[0].microcycles[1].targetHours', code: 'out-of-range' },
          { field: 'name', code: 'required' },
        ],
      },
    });
    expect(JSON.stringify(result)).not.toContain(SERVER_DETAIL);
  });

  it('il limite di piani è un 409 limit-exceeded', async () => {
    stubTrainingPlanApi({ plans: [planSummary(1)], planLimit: 1 });
    expect(await createPlan(planRequest)).toMatchObject({ ok: false, failure: { status: 409, code: 'limit-exceeded' } });
  });

  it('una risposta di bozza o di apply senza la forma attesa non è un successo', async () => {
    stubTrainingPlanApi({ override: () => json({ no: 'draft' }) });
    expect(await draftPlan({ raceName: null, raceType: null, raceDate: '2027-03-14', sport: 'run', weeklyHours: 6, availableDays: ['monday'], startDate: null })).toMatchObject({ ok: false });
    expect(await applyPlan(uuid(901), 1, '2026-12-21')).toMatchObject({ ok: false });
  });

  it('chiavi della cache dei piani e del confronto condividono la radice', () => {
    expect(trainingPlanKeys.plans()).toEqual(['training-plan', 'plans']);
    expect(trainingPlanKeys.planComparison(uuid(901))).toEqual(['training-plan', 'plan-comparison', uuid(901)]);
  });

  it('il confronto del finto servizio ha una riga per settimana (guardia del contratto di prova)', () => {
    expect(planComparison(uuid(901), [planWeek(0, '2026-12-21'), planWeek(1, '2026-12-28')]).weeks.map((week) => week.end)).toEqual(['2026-12-27', '2027-01-03']);
  });
});
