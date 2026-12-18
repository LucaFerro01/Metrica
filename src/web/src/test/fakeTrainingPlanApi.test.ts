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
