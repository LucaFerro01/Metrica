import { describe, expect, it } from 'vitest';
import { calendarEntryItem, checkIfMatch, plannedLoad, stubTrainingPlanApi, templateResponse, uuid } from './fakeTrainingPlanApi';

// Il finto servizio deve comportarsi come quello vero dove le pagine ci contano (T20, note per T22): `If-Match` è un solo ETag forte
// con un intero positivo senza zeri iniziali, uno spostamento nello stesso giorno non cambia la versione, e il calendario risponde con
// le sole voci dell'intervallo e con i totali per giorno e per settimana lunedì-domenica.

const send = (path: string, init: RequestInit & { ifMatch?: string } = {}) => {
  const { ifMatch, ...rest } = init;
  // Come il client generato: il `fetch` finto riceve un `Request`.
  return fetch(
    new Request(`http://localhost/api/training-plan${path}`, {
      ...rest,
      headers: { 'content-type': 'application/json', ...(ifMatch === undefined ? {} : { 'If-Match': ifMatch }) },
    }),
  );
};

describe('checkIfMatch', () => {
  it.each(['"1"', '"2"', '"10"', '"123"'])('accetta %s se è la versione corrente', (header) => {
    expect(checkIfMatch(header, Number(header.replaceAll('"', '')))).toBeUndefined();
  });

  it.each(['"0"', '"01"', '"007"', '"-1"', '"1.5"', '"+1"', '1', '*', 'W/"1"', '"1", "2"', '""', '"a"'])('rifiuta %s con 400 invalid-if-match', async (header) => {
    const failed = checkIfMatch(header, 1);
    expect(failed?.status).toBe(400);
    expect(((await failed?.json()) as { type: string }).type).toBe('urn:metrica:problem:invalid-if-match');
  });

  it('assente: 428; superata: 409', () => {
    expect(checkIfMatch(null, 1)?.status).toBe(428);
    expect(checkIfMatch('"2"', 1)?.status).toBe(409);
  });
});

describe('spostamento e copia', () => {
  it('spostare nello stesso giorno è un successo senza scrittura: stessa versione e stesso ETag', async () => {
    const api = stubTrainingPlanApi({ entries: [calendarEntryItem(1, { version: 3, day: '2026-12-14' })] });
    const response = await send(`/calendar/entries/${uuid(501)}/move`, { method: 'POST', ifMatch: '"3"', body: JSON.stringify({ day: '2026-12-14' }) });
    expect(response.status).toBe(200);
    expect(response.headers.get('ETag')).toBe('"3"');
    expect(((await response.json()) as { version: number; editedByUser: boolean }).version).toBe(3);
    expect(api.entries.get(uuid(501))?.version).toBe(3);
    expect(api.entries.get(uuid(501))?.editedByUser).toBe(false);
  });

  it('uno spostamento vero sale di versione e segna la voce come modificata a mano', async () => {
    const api = stubTrainingPlanApi({ entries: [calendarEntryItem(1, { version: 3 })] });
    const response = await send(`/calendar/entries/${uuid(501)}/move`, { method: 'POST', ifMatch: '"3"', body: JSON.stringify({ day: '2026-12-18' }) });
    expect(response.headers.get('ETag')).toBe('"4"');
    expect(api.entries.get(uuid(501))).toMatchObject({ day: '2026-12-18', version: 4, editedByUser: true });
  });

  it('lo spostamento con `"0"` o un ETag con zeri iniziali è un 400, non un 409', async () => {
    stubTrainingPlanApi({ entries: [calendarEntryItem(1, { version: 1 })] });
    for (const header of ['"0"', '"01"']) {
      const response = await send(`/calendar/entries/${uuid(501)}/move`, { method: 'POST', ifMatch: header, body: JSON.stringify({ day: '2026-12-18' }) });
      expect(response.status).toBe(400);
    }
  });

  it('un giorno malformato o mancante è un 400 validation-failed', async () => {
    stubTrainingPlanApi({ entries: [calendarEntryItem(1)] });
    const response = await send(`/calendar/entries/${uuid(501)}/move`, { method: 'POST', ifMatch: '"1"', body: JSON.stringify({ day: '18/12/2026' }) });
    expect(response.status).toBe(400);
    expect(((await response.json()) as { errors: { field: string }[] }).errors[0]?.field).toBe('day');
  });

  it('la copia crea una voce nuova alla versione 1, non modificata a mano, e lascia intatta l\'origine', async () => {
    const api = stubTrainingPlanApi({ entries: [calendarEntryItem(1, { version: 4, editedByUser: true })] });
    const response = await send(`/calendar/entries/${uuid(501)}/copy`, { method: 'POST', ifMatch: '"4"', body: JSON.stringify({ day: '2026-12-19' }) });
    expect(response.status).toBe(201);
    const copy = (await response.json()) as { id: string; version: number; editedByUser: boolean; day: string };
    expect(copy).toMatchObject({ version: 1, editedByUser: false, day: '2026-12-19' });
    expect(copy.id).not.toBe(uuid(501));
    expect(api.entries.get(uuid(501))).toMatchObject({ version: 4, day: '2026-12-14' });
  });
});

describe('GET /calendar', () => {
  it('restituisce solo le voci dell\'intervallo (estremi inclusi) ordinate per giorno', async () => {
    stubTrainingPlanApi({
      entries: [
        calendarEntryItem(1, { day: '2026-12-20' }),
        calendarEntryItem(2, { day: '2026-12-13' }),
        calendarEntryItem(3, { day: '2026-12-14' }),
        calendarEntryItem(4, { day: '2026-12-21' }),
      ],
    });
    const body = (await (await send('/calendar?from=2026-12-14&to=2026-12-20')).json()) as { entries: { id: string }[]; from: string; to: string };
    expect(body.entries.map((entry) => entry.id)).toEqual([uuid(503), uuid(501)]);
    expect(body).toMatchObject({ from: '2026-12-14', to: '2026-12-20' });
  });

  it('calcola i totali dei giorni con voci e delle settimane lunedì-domenica, con la parzialità', async () => {
    stubTrainingPlanApi({
      entries: [
        calendarEntryItem(1, { day: '2026-12-14', planned: plannedLoad({ durationSeconds: 3600, distanceMeters: 10000, loadTss: 50 }) }),
        calendarEntryItem(2, { day: '2026-12-14', planned: plannedLoad({ durationSeconds: 1800, distanceMeters: 5000, loadTss: null, loadPartial: true }) }),
        calendarEntryItem(3, { day: '2026-12-22', planned: plannedLoad({ durationSeconds: null, durationPartial: true, distanceMeters: 20000, loadTss: 70 }) }),
      ],
    });
    const body = (await (await send('/calendar?from=2026-12-14&to=2026-12-27')).json()) as {
      days: { day: string; entryCount: number; planned: Record<string, unknown> }[];
      weeks: { start: string; end: string; entryCount: number; planned: Record<string, unknown> }[];
    };
    expect(body.days.map((day) => [day.day, day.entryCount])).toEqual([['2026-12-14', 2], ['2026-12-22', 1]]);
    expect(body.days[0]?.planned).toMatchObject({ durationSeconds: 5400, distanceMeters: 15000, loadTss: 50, loadPartial: true, durationPartial: false });
    expect(body.weeks.map((week) => [week.start, week.end, week.entryCount])).toEqual([['2026-12-14', '2026-12-20', 2], ['2026-12-21', '2026-12-27', 1]]);
    expect(body.weeks[1]?.planned).toMatchObject({ durationSeconds: null, durationPartial: true, distanceMeters: 20000, loadTss: 70 });
  });

  it('segnala 400 invalid-range se from è dopo to e range-too-large oltre 366 giorni', async () => {
    stubTrainingPlanApi();
    const reversed = await send('/calendar?from=2026-12-20&to=2026-12-14');
    expect(reversed.status).toBe(400);
    expect(((await reversed.json()) as { type: string }).type).toBe('urn:metrica:problem:invalid-range');
    const large = await send('/calendar?from=2026-01-01&to=2027-01-02');
    expect(((await large.json()) as { type: string }).type).toBe('urn:metrica:problem:range-too-large');
    expect((await send('/calendar?from=2026-01-01&to=2027-01-01')).status).toBe(200);
  });
});

describe('modifica e lettura di una voce', () => {
  it('PUT sostituisce titolo e documento, sale di versione e segna la voce come modificata a mano', async () => {
    const api = stubTrainingPlanApi({ entries: [calendarEntryItem(1, { version: 2 })] });
    const response = await send(`/calendar/entries/${uuid(501)}`, { method: 'PUT', ifMatch: '"2"', body: JSON.stringify({ title: 'Nuovo titolo', sport: 'run', document: { a: 1 } }) });
    expect(response.status).toBe(200);
    expect(response.headers.get('ETag')).toBe('"3"');
    expect(api.entries.get(uuid(501))).toMatchObject({ title: 'Nuovo titolo', version: 3, editedByUser: true });
    const stale = await send(`/calendar/entries/${uuid(501)}`, { method: 'PUT', ifMatch: '"2"', body: JSON.stringify({ title: 'x', sport: 'run', document: {} }) });
    expect(stale.status).toBe(409);
  });

  it('GET di una voce restituisce il dettaglio con il documento; ignota: 404', async () => {
    stubTrainingPlanApi({ entries: [calendarEntryItem(1)], templates: [templateResponse(1)] });
    const detail = (await (await send(`/calendar/entries/${uuid(501)}`)).json()) as { id: string; document: unknown; version: number };
    expect(detail).toMatchObject({ id: uuid(501), version: 1 });
    expect(detail.document).toBeDefined();
    expect((await send(`/calendar/entries/${uuid(999)}`)).status).toBe(404);
  });
});

describe('modifica degli step di una voce (REQ-010)', () => {
  const ENTRY = uuid(501);
  const ACTIVITY = uuid(7);
  const put = (body: unknown, ifMatch = '"2"') => send(`/calendar/entries/${ENTRY}`, { method: 'PUT', ifMatch, body: JSON.stringify(body) });
  const world = (matchState: 'automatic' | 'manual', extra: Parameters<typeof stubTrainingPlanApi>[0] = {}) =>
    stubTrainingPlanApi({
      entries: [calendarEntryItem(1, { version: 2, day: '2026-12-14' })],
      activities: [{ id: ACTIVITY, sport: 'run', day: '2026-12-14', movingSeconds: 3600, distanceMeters: 10000 }],
      matches: [{ entryId: ENTRY, activityId: ACTIVITY, state: matchState }],
      ...extra,
    });

  it('GET di una voce senza documento dato restituisce un documento valido dello sport della voce', async () => {
    stubTrainingPlanApi({ entries: [calendarEntryItem(1, { sport: 'ride' }), calendarEntryItem(2, { sport: 'multisport' })] });
    const ride = (await (await send(`/calendar/entries/${uuid(501)}`)).json()) as { document: { sport: string; nodes: unknown[] } };
    expect(ride.document).toMatchObject({ schemaVersion: 1, sport: 'ride' });
    expect(ride.document.nodes.length).toBeGreaterThan(0);
    const multi = (await (await send(`/calendar/entries/${uuid(502)}`)).json()) as { document: { sport: string; segments: unknown[] } };
    expect(multi.document).toMatchObject({ sport: 'multisport' });
    expect(multi.document.segments.length).toBeGreaterThan(0);
  });

  it('`entryDocuments` fissa il documento di una voce e `entryValidate` simula gli errori per campo del servizio', async () => {
    const doc = { schemaVersion: 1, sport: 'run', nodes: [{ type: 'step', kind: 'work', duration: { kind: 'time', value: 60 } }] };
    stubTrainingPlanApi({
      entries: [calendarEntryItem(1, { version: 2 })],
      entryDocuments: { [ENTRY]: doc },
      entryValidate: () => [['document.nodes[0].duration.value', 'out-of-range']],
    });
    expect(((await (await send(`/calendar/entries/${ENTRY}`)).json()) as { document: unknown }).document).toEqual(doc);
    const response = await put({ title: 'x', sport: 'run', document: doc });
    expect(response.status).toBe(400);
    expect(((await response.json()) as { errors: { field: string }[] }).errors[0]?.field).toBe('document.nodes[0].duration.value');
  });

  it('il documento sostituito è quello che si rilegge, e la voce risulta modificata a mano', async () => {
    const api = stubTrainingPlanApi({ entries: [calendarEntryItem(1, { version: 2 })] });
    const doc = { schemaVersion: 1, sport: 'run', nodes: [{ type: 'step', kind: 'work', duration: { kind: 'time', value: 1200 } }] };
    expect((await put({ title: 'Nuovo', sport: 'run', document: doc })).status).toBe(200);
    expect(((await (await send(`/calendar/entries/${ENTRY}`)).json()) as { document: unknown; editedByUser: boolean }).document).toEqual(doc);
    expect(api.entries.get(ENTRY)?.editedByUser).toBe(true);
  });

  it('cambiare sport scioglie un abbinamento manuale (sport-changed): una versione per la modifica e una per il cambio di abbinamento', async () => {
    const api = world('manual');
    const response = await put({ title: 'Voce', sport: 'ride', document: { schemaVersion: 1, sport: 'ride', nodes: [] } });
    expect(response.status).toBe(200);
    expect(response.headers.get('ETag')).toBe('"4"');
    expect(api.entries.get(ENTRY)).toMatchObject({ version: 4, sport: 'ride' });
    const match = (await (await send(`/calendar/entries/${ENTRY}/match`)).json()) as { state: string; explanation: { rule: string } };
    expect(match.state).toBe('dissolved');
    expect(match.explanation.rule).toBe('sport-changed');
  });

  it('senza cambio di sport un abbinamento manuale resta, e la versione sale una sola volta', async () => {
    world('manual');
    const response = await put({ title: 'Voce', sport: 'run', document: { schemaVersion: 1, sport: 'run', nodes: [] } });
    expect(response.headers.get('ETag')).toBe('"3"');
    expect(((await (await send(`/calendar/entries/${ENTRY}/match`)).json()) as { state: string }).state).toBe('manual');
  });
});

describe('export ICS', () => {
  it('risponde con un file text/calendar e il nome fisso, nel rispetto del limite di 366 giorni', async () => {
    const api = stubTrainingPlanApi({ entries: [calendarEntryItem(1)] });
    const ok = await send('/calendar/export.ics?from=2026-12-14&to=2026-12-20');
    expect(ok.status).toBe(200);
    expect(ok.headers.get('content-type')).toContain('text/calendar');
    expect(ok.headers.get('content-disposition')).toContain('metrica-calendario.ics');
    expect(await ok.text()).toContain('BEGIN:VCALENDAR');
    expect(api.calls.at(-1)?.search).toBe('?from=2026-12-14&to=2026-12-20');
    const large = await send('/calendar/export.ics?from=2026-01-01&to=2027-01-02');
    expect(large.status).toBe(400);
  });
});

// Abbinamento (T24): il finto servizio segue la semantica del backend (DEC-020): ordine dei controlli If-Match, corpo, voce, versione, attività,
// candidatura; conferma di un automatico, sostituzione con scioglimento delle coppie toccate, versione che sale una volta per voce toccata.

describe('abbinamento', () => {
  const ENTRY = uuid(501);
  const OTHER = uuid(502);
  const ACTIVITY = uuid(7);
  const OTHER_ACTIVITY = uuid(8);
  const body = (activityId: unknown) => JSON.stringify({ activityId });
  const put = (entry: string, ifMatch: string | undefined, activityId: unknown = ACTIVITY) =>
    send(`/calendar/entries/${entry}/match`, { method: 'PUT', ifMatch, body: body(activityId) });
  const problemOf = async (response: Response) => ((await response.json()) as { type: string; reason?: string }).type.replace('urn:metrica:problem:', '');
  const world = (extra: Parameters<typeof stubTrainingPlanApi>[0] = {}) =>
    stubTrainingPlanApi({
      entries: [calendarEntryItem(1, { version: 3, day: '2026-12-14' }), calendarEntryItem(2, { version: 1, day: '2026-12-15' })],
      activities: [
        { id: ACTIVITY, sport: 'run', day: '2026-12-14', movingSeconds: 3600, distanceMeters: 10000 },
        { id: OTHER_ACTIVITY, sport: 'run', day: '2026-12-15', movingSeconds: 3600, distanceMeters: 10000 },
      ],
      ...extra,
    });

  it('ordine dei controlli: If-Match (428, 400), corpo (400), voce (404), versione (409), attività (404), candidatura (422)', async () => {
    world();
    expect((await put(ENTRY, undefined)).status).toBe(428);
    expect((await put(ENTRY, '*')).status).toBe(400);
    expect(await problemOf(await put(ENTRY, '"3"', null))).toBe('validation-failed');
    expect(await problemOf(await put(ENTRY, '"3"', 'non-un-uuid'))).toBe('validation-failed');
    expect(await problemOf(await put(uuid(404), '"3"'))).toBe('entry-not-found');
    expect(await problemOf(await put(ENTRY, '"2"'))).toBe('version-conflict');
    expect(await problemOf(await put(ENTRY, '"3"', uuid(99)))).toBe('activity-not-found');
    // Una versione superata prevale su un'attività inesistente (la voce si controlla prima).
    expect(await problemOf(await put(ENTRY, '"2"', uuid(99)))).toBe('version-conflict');
  });

  it('422 con il motivo: sport diverso, oltre 3 giorni UTC, multisport', async () => {
    stubTrainingPlanApi({
      entries: [calendarEntryItem(1, { day: '2026-12-14' }), calendarEntryItem(2, { day: '2026-12-14', sport: 'multisport' })],
      activities: [
        { id: ACTIVITY, sport: 'ride', day: '2026-12-14' },
        { id: OTHER_ACTIVITY, sport: 'run', day: '2026-12-18' },
        { id: uuid(9), sport: 'run', day: '2026-12-17' },
      ],
    });
    const reason = async (entry: string, activity: string) => {
      const response = await put(entry, '"1"', activity);
      return [response.status, ((await response.json()) as { reason?: string }).reason];
    };
    expect(await reason(ENTRY, ACTIVITY)).toEqual([422, 'sport-mismatch']);
    expect(await reason(ENTRY, OTHER_ACTIVITY)).toEqual([422, 'outside-window']);
    expect(await reason(OTHER, uuid(9))).toEqual([422, 'multisport']);
    // Esattamente 3 giorni è ancora dentro la finestra.
    expect((await put(ENTRY, '"1"', uuid(9))).status).toBe(200);
  });

  it('conferma di un automatico: stato manuale, versione +1; ripetere la stessa coppia manuale non cambia nulla', async () => {
    const api = world({ matches: [{ entryId: ENTRY, activityId: ACTIVITY, state: 'automatic', score: 0.9 }] });
    const first = await put(ENTRY, '"3"');
    expect(first.headers.get('ETag')).toBe('"4"');
    expect(await first.json()).toMatchObject({ state: 'manual', version: 4, explanation: { rule: 'athlete-choice', windowDays: 3 } });
    const again = await put(ENTRY, '"4"');
    expect(again.headers.get('ETag')).toBe('"4"');
    expect(api.entries.get(ENTRY)?.version).toBe(4);
  });

  it('sostituzione: la coppia della voce e quella dell\'attività su un\'altra voce si sciolgono, ogni voce toccata sale di versione una volta', async () => {
    const api = world({
      matches: [
        { entryId: ENTRY, activityId: ACTIVITY, state: 'automatic', score: 0.9 },
        { entryId: OTHER, activityId: OTHER_ACTIVITY, state: 'manual' },
      ],
    });
    // L'attività ACTIVITY è su ENTRY; la porto su OTHER, che ha già OTHER_ACTIVITY: due coppie sciolte, due voci toccate.
    const response = await put(OTHER, '"1"');
    expect(response.status).toBe(200);
    expect(api.matches).toEqual([
      expect.objectContaining({ entryId: ENTRY, activityId: ACTIVITY, state: 'dissolved', dissolvedReason: 'activity-reassigned' }),
      expect.objectContaining({ entryId: OTHER, activityId: OTHER_ACTIVITY, state: 'dissolved', dissolvedReason: 'manual-replaced' }),
      expect.objectContaining({ entryId: OTHER, activityId: ACTIVITY, state: 'manual' }),
    ]);
    expect([api.entries.get(ENTRY)?.version, api.entries.get(OTHER)?.version]).toEqual([4, 2]);
  });

  it('una coppia sciolta e scelta di nuovo a mano si riattiva sulla sua riga', async () => {
    const api = world({ matches: [{ entryId: ENTRY, activityId: ACTIVITY, state: 'dissolved', dissolvedReason: 'athlete-dissolved' }] });
    expect((await put(ENTRY, '"3"')).status).toBe(200);
    expect(api.matches).toHaveLength(1);
    expect(api.matches[0]).toMatchObject({ state: 'manual', dissolvedReason: null });
  });

  it('DELETE: scioglie (athlete-dissolved, versione +1); senza abbinamento 409 no-active-match, dopo la versione', async () => {
    const api = world({ matches: [{ entryId: ENTRY, activityId: ACTIVITY, state: 'manual' }] });
    const del = (entry: string, ifMatch?: string) => send(`/calendar/entries/${entry}/match`, { method: 'DELETE', ifMatch });
    expect((await del(ENTRY)).status).toBe(428);
    expect(await problemOf(await del(ENTRY, '"2"'))).toBe('version-conflict');
    const done = await del(ENTRY, '"3"');
    expect(await done.json()).toMatchObject({ state: 'dissolved', dissolvedReason: 'athlete-dissolved', version: 4, adherence: null });
    expect(await problemOf(await del(ENTRY, '"4"'))).toBe('no-active-match');
    expect(api.entries.get(ENTRY)?.version).toBe(4);
  });

  it('GET /activities/{id}/match: candidati dello stesso sport entro 3 giorni per punteggio, giorno e id; l\'abbinamento corrente con la versione', async () => {
    world({ matches: [{ entryId: OTHER, activityId: ACTIVITY, state: 'manual' }] });
    const response = await send(`/activities/${ACTIVITY}/match`);
    const result = (await response.json()) as { match: unknown; candidates: { entryId: string; score: number | null; matchState: string; isCurrent: boolean }[] };
    expect(result.match).toEqual({ entryId: OTHER, state: 'manual', score: null, version: 1 });
    expect(result.candidates.map((c) => [c.entryId, c.score !== null, c.matchState, c.isCurrent])).toEqual([
      [ENTRY, true, 'none', false],
      [OTHER, false, 'manual', true],
    ]);
    expect((await send(`/activities/${uuid(99)}/match`)).status).toBe(404);
  });

  it('il calendario riflette gli abbinamenti: una voce sciolta nel passato è «non svolta», nel futuro «pianificata»', async () => {
    world({
      entries: [calendarEntryItem(1, { day: '2026-12-14' }), calendarEntryItem(2, { day: '2026-12-18' })],
      matches: [
        { entryId: ENTRY, activityId: ACTIVITY, state: 'dissolved', dissolvedReason: 'manual-replaced' },
        { entryId: OTHER, activityId: OTHER_ACTIVITY, state: 'dissolved' },
      ],
    });
    const list = (await (await send('/calendar?from=2026-12-14&to=2026-12-20')).json()) as { entries: { id: string; state: string; matchState: string; dissolvedReason: string | null }[] };
    expect(list.entries.map((e) => [e.state, e.matchState, e.dissolvedReason])).toEqual([
      ['missed', 'dissolved', 'manual-replaced'],
      ['planned', 'dissolved', 'athlete-dissolved'],
    ]);
  });
});
