import { describe, expect, it } from 'vitest';
import { problem, stubTrainingPlanApi } from '@/test/fakeTrainingPlanApi';
import { checkExportRange, exportCalendarIcs, ICS_FALLBACK_NAME, MAX_EXPORT_DAYS } from './icsExport';

// Esportazione ICS del calendario (REQ-034): il file arriva dal client autenticato, per un intervallo di giorni UTC di al massimo 366
// giorni (lo stesso limite del servizio, che lo controlla comunque). Non lancia mai: rete o problema con codice noto.

describe('checkExportRange', () => {
  it('accetta un giorno solo, una settimana e un anno bisestile intero (366 giorni)', () => {
    expect(MAX_EXPORT_DAYS).toBe(366);
    expect(checkExportRange({ from: '2026-12-14', to: '2026-12-14' })).toBeUndefined();
    expect(checkExportRange({ from: '2026-12-14', to: '2026-12-20' })).toBeUndefined();
    expect(checkExportRange({ from: '2028-01-01', to: '2028-12-31' })).toBeUndefined();
    expect(checkExportRange({ from: '2026-01-01', to: '2026-12-31' })).toBeUndefined();
  });

  it('rifiuta 367 giorni, anche a cavallo del 29 febbraio', () => {
    expect(checkExportRange({ from: '2026-01-01', to: '2027-01-02' })).toBe('range-too-large');
    expect(checkExportRange({ from: '2027-03-01', to: '2028-03-01' })).toBe('range-too-large'); // con il 29 febbraio 2028 sono 367 giorni, estremi inclusi
    expect(checkExportRange({ from: '2027-03-01', to: '2028-02-29' })).toBeUndefined(); // 366 giorni esatti
  });

  it('rifiuta date mancanti, non reali o invertite', () => {
    expect(checkExportRange({ from: '', to: '2026-12-14' })).toBe('invalid-query');
    expect(checkExportRange({ from: '2026-12-14', to: '' })).toBe('invalid-query');
    expect(checkExportRange({ from: '2026-02-30', to: '2026-03-01' })).toBe('invalid-query');
    expect(checkExportRange({ from: '2026-12-20', to: '2026-12-14' })).toBe('invalid-range');
  });
});

describe('exportCalendarIcs', () => {
  it('scarica il file con le date nell\'indirizzo e il nome dal server', async () => {
    const api = stubTrainingPlanApi({ ics: { disposition: 'attachment; filename="agenda.ics"' } });
    const result = await exportCalendarIcs({ from: '2026-12-14', to: '2026-12-20' });
    expect(result.ok).toBe(true);
    if (!result.ok) return;
    expect(result.file.filename).toBe('agenda.ics');
    expect(await result.file.blob.text()).toContain('BEGIN:VCALENDAR');
    expect(api.lastCall()).toMatchObject({ method: 'GET', path: '/calendar/export.ics', search: '?from=2026-12-14&to=2026-12-20' });
  });

  it('senza nome dal server usa quello fisso', async () => {
    stubTrainingPlanApi({ ics: { disposition: 'attachment' } });
    const result = await exportCalendarIcs({ from: '2026-12-14', to: '2026-12-14' });
    expect(result.ok && result.file.filename).toBe(ICS_FALLBACK_NAME);
    expect(ICS_FALLBACK_NAME).toBe('metrica-calendario.ics');
  });

  it('un intervallo oltre il limite non parte nemmeno: nessuna richiesta, codice range-too-large', async () => {
    const api = stubTrainingPlanApi();
    const result = await exportCalendarIcs({ from: '2026-01-01', to: '2027-06-01' });
    expect(result).toEqual({ ok: false, failure: { kind: 'problem', status: 400, code: 'range-too-large', fields: [] } });
    expect(api.calls).toHaveLength(0);
  });

  it('un problema del server conserva stato e codice, mai il testo', async () => {
    stubTrainingPlanApi({ override: (call) => (call.path === '/calendar/export.ics' ? problem('stored-document-invalid', 500) : undefined) });
    const result = await exportCalendarIcs({ from: '2026-12-14', to: '2026-12-20' });
    expect(result).toEqual({ ok: false, failure: { kind: 'problem', status: 500, code: 'stored-document-invalid', fields: [] } });
  });

  it('senza rete restituisce l\'errore di rete invece di lanciare', async () => {
    stubTrainingPlanApi({
      override: () => {
        throw new TypeError('rete assente');
      },
    });
    expect(await exportCalendarIcs({ from: '2026-12-14', to: '2026-12-20' })).toEqual({ ok: false, failure: { kind: 'network' } });
  });
});
