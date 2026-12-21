import { QueryClient } from '@tanstack/react-query';
import { describe, expect, it } from 'vitest';
import {
  calendarEntryItem,
  json,
  plannedLoad,
  problem,
  SERVER_DETAIL,
  SERVER_TITLE,
  stubTrainingPlanApi,
  uuid,
} from '@/test/fakeTrainingPlanApi';
import { problemCode, problemReason } from './problems';
import {
  deleteEntryMatch,
  fetchActivityMatch,
  fetchEntryMatch,
  invalidateMatchQueries,
  putEntryMatch,
  trainingPlanKeys,
} from './trainingPlanApi';

// Abbinamento (T24; REQ-029, REQ-037; DEC-020): letture dell'abbinamento di un'attività e di una voce, correzioni manuali con `If-Match`
// (PUT e DELETE sulla voce), motivi del 422 `activity-not-candidate`, codici di problema nuovi e invalidazione delle chiavi toccate da un
// cambio di abbinamento. Dati sintetici.

const ENTRY = uuid(501);
const OTHER_ENTRY = uuid(502);
const ACTIVITY = uuid(7);

const entries = () => [
  calendarEntryItem(1, { day: '2026-12-14', version: 3 }),
  calendarEntryItem(2, { day: '2026-12-14', version: 1, planned: plannedLoad({ durationSeconds: 7200, distanceMeters: 20000 }) }),
];
const activities = () => [{ id: ACTIVITY, sport: 'run', day: '2026-12-14', movingSeconds: 3500, distanceMeters: 9800, performedTss: 50 }];

describe('letture', () => {
  it('abbinamento di un\'attività: GET /activities/{id}/match con candidati per punteggio decrescente', async () => {
    const api = stubTrainingPlanApi({ entries: entries(), activities: activities() });
    const result = await fetchActivityMatch(ACTIVITY);
    expect(api.lastCall()).toMatchObject({ method: 'GET', path: `/activities/${ACTIVITY}/match` });
    expect(result.match).toBeNull();
    expect(result.candidates.map((c) => c.entryId)).toEqual([ENTRY, OTHER_ENTRY]);
    expect(result.candidates[0]?.score).toBeGreaterThan(0.9);
    expect(result.candidates[1]?.score).toBeNull();
  });

  it('un\'attività sconosciuta: errore tipizzato not-found con codice activity-not-found', async () => {
    stubTrainingPlanApi();
    await expect(fetchActivityMatch(uuid(99))).rejects.toMatchObject({ kind: 'not-found', status: 404, code: 'activity-not-found' });
  });

  it('abbinamento di una voce: spiegazione e aderenza', async () => {
    stubTrainingPlanApi({ entries: entries(), activities: activities(), matches: [{ entryId: ENTRY, activityId: ACTIVITY, state: 'automatic', score: 0.97 }] });
    const result = await fetchEntryMatch(ENTRY);
    expect(result).toMatchObject({ state: 'automatic', activityId: ACTIVITY, explanation: { rule: 'auto-same-day-tolerance', score: 0.97 } });
    expect(result.adherence?.volume.durationRatio).toBeCloseTo(3500 / 3600);
  });
});

describe('correzioni manuali', () => {
  it('PUT: scrive l\'attività nel corpo con If-Match della versione letta e restituisce lo stato manuale con la versione nuova', async () => {
    const api = stubTrainingPlanApi({ entries: entries(), activities: activities() });
    const result = await putEntryMatch(ENTRY, 3, ACTIVITY);
    expect(api.lastCall()).toMatchObject({ method: 'PUT', path: `/calendar/entries/${ENTRY}/match`, ifMatch: '"3"', csrf: '1', body: { activityId: ACTIVITY } });
    expect(result).toMatchObject({ ok: true, data: { state: 'manual', version: 4, activityId: ACTIVITY, explanation: { rule: 'athlete-choice' } } });
  });

  it('PUT su una coppia automatica la conferma (stato manuale, la versione sale una volta)', async () => {
    const api = stubTrainingPlanApi({ entries: entries(), activities: activities(), matches: [{ entryId: ENTRY, activityId: ACTIVITY, state: 'automatic', score: 0.9 }] });
    expect(await putEntryMatch(ENTRY, 3, ACTIVITY)).toMatchObject({ ok: true, data: { state: 'manual', version: 4 } });
    expect(api.matches).toMatchObject([{ entryId: ENTRY, state: 'manual' }]);
  });

  it('DELETE: If-Match, 200 con lo stato sciolto e il motivo', async () => {
    const api = stubTrainingPlanApi({ entries: entries(), activities: activities(), matches: [{ entryId: ENTRY, activityId: ACTIVITY, state: 'manual' }] });
    const result = await deleteEntryMatch(ENTRY, 3);
    expect(api.lastCall()).toMatchObject({ method: 'DELETE', path: `/calendar/entries/${ENTRY}/match`, ifMatch: '"3"', csrf: '1' });
    expect(result).toMatchObject({ ok: true, data: { state: 'dissolved', dissolvedReason: 'athlete-dissolved', version: 4, explanation: { rule: 'athlete-dissolved' } } });
  });

  it('422 activity-not-candidate porta il motivo (sport, finestra, multisport) e mai i testi del server', async () => {
    stubTrainingPlanApi({
      entries: [calendarEntryItem(1, { day: '2026-12-14', sport: 'run' }), calendarEntryItem(2, { day: '2026-12-14', sport: 'multisport' })],
      activities: [
        { id: ACTIVITY, sport: 'ride', day: '2026-12-14' },
        { id: uuid(8), sport: 'run', day: '2026-12-20' },
        { id: uuid(9), sport: 'run', day: '2026-12-14' },
      ],
    });
    const sport = await putEntryMatch(ENTRY, 1, ACTIVITY);
    expect(sport).toEqual({ ok: false, failure: { kind: 'problem', status: 422, code: 'activity-not-candidate', reason: 'sport-mismatch', fields: [] } });
    expect(await putEntryMatch(ENTRY, 1, uuid(8))).toMatchObject({ ok: false, failure: { status: 422, reason: 'outside-window' } });
    expect(await putEntryMatch(OTHER_ENTRY, 1, uuid(9))).toMatchObject({ ok: false, failure: { status: 422, reason: 'multisport' } });
    expect(JSON.stringify(sport)).not.toContain(SERVER_TITLE);
    expect(JSON.stringify(sport)).not.toContain(SERVER_DETAIL);
  });

  it('un motivo sconosciuto del 422 si scarta (testo generico), il codice resta', async () => {
    stubTrainingPlanApi({
      override: (call) =>
        call.method === 'PUT'
          ? new Response(JSON.stringify({ type: 'urn:metrica:problem:activity-not-candidate', status: 422, reason: 'qualcosa-di-nuovo' }), { status: 422 })
          : undefined,
    });
    expect(await putEntryMatch(ENTRY, 1, ACTIVITY)).toEqual({ ok: false, failure: { kind: 'problem', status: 422, code: 'activity-not-candidate', fields: [] } });
  });

  it('409 version-conflict con una versione superata, 404 per voce e attività inesistenti, 409 no-active-match senza abbinamento', async () => {
    stubTrainingPlanApi({ entries: entries(), activities: activities() });
    expect(await putEntryMatch(ENTRY, 2, ACTIVITY)).toMatchObject({ ok: false, failure: { status: 409, code: 'version-conflict' } });
    expect(await putEntryMatch(uuid(404), 1, ACTIVITY)).toMatchObject({ ok: false, failure: { status: 404, code: 'entry-not-found' } });
    expect(await putEntryMatch(ENTRY, 3, uuid(99))).toMatchObject({ ok: false, failure: { status: 404, code: 'activity-not-found' } });
    expect(await deleteEntryMatch(ENTRY, 3)).toMatchObject({ ok: false, failure: { status: 409, code: 'no-active-match' } });
    expect(await deleteEntryMatch(ENTRY, 1)).toMatchObject({ ok: false, failure: { status: 409, code: 'version-conflict' } });
  });

  it('rete assente: Result di rete, nessuna eccezione; risposta 200 senza la forma attesa: non è un successo', async () => {
    stubTrainingPlanApi({ override: () => json({ no: 'match' }) });
    expect(await putEntryMatch(ENTRY, 1, ACTIVITY)).toMatchObject({ ok: false });
    expect(await deleteEntryMatch(ENTRY, 1)).toMatchObject({ ok: false });
    stubTrainingPlanApi({ override: () => problem('internal-error', 500) });
    expect(await deleteEntryMatch(ENTRY, 1)).toMatchObject({ ok: false, failure: { status: 500, code: 'internal-error' } });
  });
});

describe('codici di problema', () => {
  it('riconosce i codici nuovi e legge il motivo solo se noto', () => {
    const body = (code: string, extra: object = {}) => ({ type: `urn:metrica:problem:${code}`, ...extra });
    expect(problemCode(body('activity-not-candidate'))).toBe('activity-not-candidate');
    expect(problemCode(body('no-active-match'))).toBe('no-active-match');
    expect(problemReason(body('activity-not-candidate', { reason: 'outside-window' }))).toBe('outside-window');
    expect(problemReason(body('activity-not-candidate', { reason: 'multisport' }))).toBe('multisport');
    expect(problemReason(body('activity-not-candidate', { reason: 'boh' }))).toBeUndefined();
    expect(problemReason(body('activity-not-candidate', { reason: 3 }))).toBeUndefined();
    expect(problemReason(null)).toBeUndefined();
  });
});

describe('invalidazione dopo un cambio di abbinamento', () => {
  it('segna da rileggere dashboard, calendario, voci, confronto del piano e abbinamenti, non template e piani', async () => {
    const queryClient = new QueryClient();
    const keys = {
      dashboard: trainingPlanKeys.dashboard(),
      calendar: trainingPlanKeys.calendar({ from: '2026-12-01', to: '2026-12-31' }),
      entry: trainingPlanKeys.calendarEntry(ENTRY),
      comparison: trainingPlanKeys.planComparison(uuid(901)),
      entryMatch: trainingPlanKeys.entryMatch(ENTRY),
      activityMatch: trainingPlanKeys.activityMatch(ACTIVITY),
      otherActivityMatch: trainingPlanKeys.activityMatch(uuid(8)),
      templates: trainingPlanKeys.templates(),
      plans: trainingPlanKeys.plans(),
    };
    for (const key of Object.values(keys)) queryClient.setQueryData(key, { fresh: true });
    await invalidateMatchQueries(queryClient);
    const invalidated = (key: readonly unknown[]) => queryClient.getQueryState(key)?.isInvalidated;
    expect([keys.dashboard, keys.calendar, keys.entry, keys.comparison, keys.entryMatch, keys.activityMatch, keys.otherActivityMatch].map(invalidated)).toEqual(Array(7).fill(true));
    expect([keys.templates, keys.plans].map(invalidated)).toEqual([false, false]);
  });
});
