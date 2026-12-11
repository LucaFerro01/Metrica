import { describe, expect, it } from 'vitest';
import { checkRange, lastAndPrevious, lastDays, MAX_RANGE_DAYS, rangeDays, sameRange } from './ranges';

const TODAY = '2026-12-10';

describe('ampiezza di un intervallo', () => {
  it('conta i giorni con gli estremi inclusi, anche a cavallo di mese, anno e anno bisestile', () => {
    expect(rangeDays('2026-12-10', '2026-12-10')).toBe(1);
    expect(rangeDays('2026-11-11', '2026-12-10')).toBe(30);
    expect(rangeDays('2025-12-31', '2026-01-01')).toBe(2);
    expect(rangeDays('2024-02-28', '2024-03-01')).toBe(3);
  });
});

describe('controllo di un intervallo scelto dall\'utente (regole del servizio)', () => {
  it('accetta un intervallo valido, un giorno solo e l\'ampiezza massima di 1830 giorni', () => {
    expect(checkRange('2026-12-01', '2026-12-10', TODAY)).toBeNull();
    expect(checkRange(TODAY, TODAY, TODAY)).toBeNull();
    const first = lastDays(MAX_RANGE_DAYS, TODAY);
    expect(rangeDays(first.from, first.to)).toBe(1830);
    expect(checkRange(first.from, first.to, TODAY)).toBeNull();
  });

  it('rifiuta 1831 giorni, un intervallo invertito e una data finale nel futuro (oggi è il giorno UTC)', () => {
    const tooLarge = lastDays(MAX_RANGE_DAYS + 1, TODAY);
    expect(checkRange(tooLarge.from, tooLarge.to, TODAY)).toEqual({ range: 'too-large' });
    expect(checkRange('2026-12-10', '2026-12-01', TODAY)).toEqual({ range: 'inverted' });
    expect(checkRange('2026-12-01', '2026-12-11', TODAY)).toEqual({ to: 'future' });
    expect(checkRange('2026-12-11', '2026-12-11', TODAY)).toEqual({ from: 'future', to: 'future' });
  });

  it('segnala le date mancanti o non valide sul campo giusto', () => {
    expect(checkRange('', '2026-12-10', TODAY)).toEqual({ from: 'required' });
    expect(checkRange('2026-12-01', '', TODAY)).toEqual({ to: 'required' });
    expect(checkRange('2026-02-30', '2026-12-10', TODAY)).toEqual({ from: 'invalid-date' });
    expect(checkRange('10/12/2026', '2026-12-10', TODAY)).toEqual({ from: 'invalid-date' });
  });
});

describe('intervalli predefiniti', () => {
  it('gli ultimi N giorni includono oggi e hanno esattamente N giorni', () => {
    expect(lastDays(30, TODAY)).toEqual({ from: '2026-11-11', to: TODAY });
    expect(rangeDays(...(Object.values(lastDays(90, TODAY)) as [string, string]))).toBe(90);
  });

  it('gli ultimi N giorni e gli N precedenti sono adiacenti, senza sovrapposizione né buchi', () => {
    const { a, b } = lastAndPrevious(28, TODAY);
    expect(b).toEqual({ from: '2026-11-13', to: TODAY });
    expect(a).toEqual({ from: '2026-10-16', to: '2026-11-12' });
    expect(rangeDays(a.from, a.to)).toBe(28);
    expect(rangeDays(b.from, b.to)).toBe(28);
  });

  it('confronta due intervalli', () => {
    expect(sameRange({ from: 'a', to: 'b' }, { from: 'a', to: 'b' })).toBe(true);
    expect(sameRange({ from: 'a', to: 'b' }, { from: 'a', to: 'c' })).toBe(false);
  });
});
