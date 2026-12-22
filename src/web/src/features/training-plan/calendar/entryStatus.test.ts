import { describe, expect, it } from 'vitest';
import { calendarEntryItem } from '@/test/fakeTrainingPlanApi';
import { dissolvedReasonKey, entryStatus, ratioPercent } from './entryStatus';

// Stato di una voce da `state` e `matchState` del servizio (REQ-034): un abbinamento sciolto lascia la voce pianificata o non svolta
// ma lo dice, con il motivo; il multisport non è mai abbinabile. Valori sintetici.

describe('entryStatus', () => {
  it.each([
    [{ state: 'planned', matchState: 'none' }, 'planned'],
    [{ state: 'missed', matchState: 'none' }, 'missed'],
    [{ state: 'matched', matchState: 'automatic' }, 'matchedAutomatic'],
    [{ state: 'matched', matchState: 'manual' }, 'matchedManual'],
    [{ state: 'notMatchable', matchState: 'notMatchable' }, 'notMatchable'],
    [{ state: 'planned', matchState: 'dissolved', dissolvedReason: 'athlete-dissolved' }, 'planned'],
    [{ state: 'missed', matchState: 'dissolved', dissolvedReason: 'entry-moved' }, 'missed'],
    [{ state: 'qualcosa-di-nuovo', matchState: 'qualcosa-di-nuovo' }, 'planned'],
  ] as const)('%j → %s', (fields, primary) => {
    expect(entryStatus(calendarEntryItem(1, fields as never)).primary).toBe(primary);
  });

  it('usa matchState anche quando state non lo dice (lettura vecchia)', () => {
    expect(entryStatus(calendarEntryItem(1, { state: 'planned', matchState: 'manual' })).primary).toBe('matchedManual');
  });

  it('con un abbinamento sciolto porta il motivo; altrimenti nessuna nota', () => {
    expect(entryStatus(calendarEntryItem(1, { matchState: 'dissolved', dissolvedReason: 'manual-replaced' })).dissolved).toEqual({ reason: 'manual-replaced' });
    expect(entryStatus(calendarEntryItem(1, { matchState: 'dissolved', dissolvedReason: null })).dissolved).toEqual({ reason: null });
    expect(entryStatus(calendarEntryItem(1)).dissolved).toBeUndefined();
    expect(entryStatus(calendarEntryItem(1, { state: 'matched', matchState: 'automatic' })).dissolved).toBeUndefined();
  });
});

describe('dissolvedReasonKey', () => {
  it('riconosce i motivi del servizio; uno nuovo o assente ha il testo generico', () => {
    for (const code of ['athlete-dissolved', 'manual-replaced', 'activity-reassigned', 'entry-moved', 'sport-changed', 'activity-removed', 'reevaluated']) {
      expect(dissolvedReasonKey(code)).toBe(code);
    }
    expect(dissolvedReasonKey('nuovo-motivo')).toBe('other');
    expect(dissolvedReasonKey(null)).toBe('other');
  });
});

describe('ratioPercent', () => {
  it('arrotonda a percentuale intera, senza tetto (oltre il 100% è un dato); null o non finito = assente', () => {
    expect(ratioPercent(0.954, 'it')).toMatch(/^95\s?%$/);
    expect(ratioPercent(1.2, 'it')).toMatch(/^120\s?%$/);
    expect(ratioPercent(0, 'it')).toMatch(/^0\s?%$/);
    expect(ratioPercent(null, 'it')).toBeNull();
    expect(ratioPercent(Number.NaN, 'it')).toBeNull();
    expect(ratioPercent(Number.POSITIVE_INFINITY, 'it')).toBeNull();
    expect(ratioPercent(-0.2, 'it')).toBeNull();
  });
});
