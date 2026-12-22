import { describe, expect, it } from 'vitest';
import {
  addDays,
  addMonths,
  daysBetween,
  formatDayLong,
  formatUtcDay,
  isoWeek,
  isValidDay,
  monthEnd,
  monthGrid,
  monthGridRange,
  monthStart,
  rangeLength,
  todayUtc,
  weekDays,
  weekEnd,
  weekRange,
  weekStart,
  weekStarts,
} from './dates';

// Aritmetica dei giorni UTC come stringhe `yyyy-MM-dd` (REQ-034, DEC-006): niente fuso del browser, niente ore. Casi di confine:
// cambio dell'ora legale, fine d'anno, 29 febbraio, settimana 53, settimane ISO con inizio il lunedì. Date sintetiche.

describe('isValidDay', () => {
  it('accetta solo date reali nel formato yyyy-MM-dd', () => {
    expect(isValidDay('2026-12-18')).toBe(true);
    expect(isValidDay('2028-02-29')).toBe(true);
    expect(isValidDay('2026-02-29')).toBe(false);
    expect(isValidDay('2026-13-01')).toBe(false);
    expect(isValidDay('2026-00-10')).toBe(false);
    expect(isValidDay('2026-04-31')).toBe(false);
    expect(isValidDay('2026-1-5')).toBe(false);
    expect(isValidDay('18/12/2026')).toBe(false);
    expect(isValidDay('')).toBe(false);
    expect(isValidDay('2026-12-18T00:00:00Z')).toBe(false);
  });
});

describe('addDays', () => {
  it('somma e sottrae giorni di calendario', () => {
    expect(addDays('2026-12-18', 0)).toBe('2026-12-18');
    expect(addDays('2026-12-18', 1)).toBe('2026-12-19');
    expect(addDays('2026-12-18', -18)).toBe('2026-11-30');
    expect(addDays('2026-12-18', 366)).toBe('2027-12-19');
  });

  it('attraversa il fine anno in entrambi i versi', () => {
    expect(addDays('2026-12-31', 1)).toBe('2027-01-01');
    expect(addDays('2027-01-01', -1)).toBe('2026-12-31');
  });

  it('conosce il 29 febbraio degli anni bisestili e del 2000, non quello del 2100', () => {
    expect(addDays('2028-02-28', 1)).toBe('2028-02-29');
    expect(addDays('2028-02-29', 1)).toBe('2028-03-01');
    expect(addDays('2027-02-28', 1)).toBe('2027-03-01');
    expect(addDays('2000-02-28', 1)).toBe('2000-02-29');
    expect(addDays('2100-02-28', 1)).toBe('2100-03-01');
  });

  it('non risente dell\'ora legale: ogni giorno è un giorno anche a cavallo del cambio dell\'ora', () => {
    // Europa: 2026-03-29 (23 ore) e 2026-10-25 (25 ore); Stati Uniti: 2026-03-08 e 2026-11-01.
    expect(addDays('2026-03-28', 1)).toBe('2026-03-29');
    expect(addDays('2026-03-29', 1)).toBe('2026-03-30');
    expect(addDays('2026-10-24', 2)).toBe('2026-10-26');
    expect(addDays('2026-03-07', 3)).toBe('2026-03-10');
    expect(addDays('2026-11-01', -1)).toBe('2026-10-31');
    expect(daysBetween('2026-03-01', '2026-04-01')).toBe(31);
    expect(daysBetween('2026-10-01', '2026-11-01')).toBe(31);
  });
});

describe('daysBetween e rangeLength', () => {
  it('conta i giorni con segno e gli estremi inclusi', () => {
    expect(daysBetween('2026-12-18', '2026-12-18')).toBe(0);
    expect(daysBetween('2026-12-18', '2026-12-25')).toBe(7);
    expect(daysBetween('2026-12-25', '2026-12-18')).toBe(-7);
    expect(daysBetween('2027-12-31', '2028-12-31')).toBe(366);
    expect(rangeLength({ from: '2026-12-18', to: '2026-12-18' })).toBe(1);
    expect(rangeLength({ from: '2028-01-01', to: '2028-12-31' })).toBe(366);
    expect(rangeLength({ from: '2027-01-01', to: '2027-12-31' })).toBe(365);
  });
});

describe('settimana ISO (lunedì-domenica)', () => {
  it('trova il lunedì e la domenica di ogni giorno della settimana', () => {
    expect(weekStart('2026-12-14')).toBe('2026-12-14'); // lunedì
    expect(weekStart('2026-12-18')).toBe('2026-12-14'); // venerdì
    expect(weekStart('2026-12-20')).toBe('2026-12-14'); // domenica
    expect(weekEnd('2026-12-14')).toBe('2026-12-20');
    expect(weekEnd('2026-12-20')).toBe('2026-12-20');
    expect(weekStart('2026-12-21')).toBe('2026-12-21');
  });

  it('una settimana a cavallo di due anni parte nell\'anno prima e finisce in quello dopo', () => {
    expect(weekRange('2027-01-01')).toEqual({ from: '2026-12-28', to: '2027-01-03' });
    expect(weekRange('2026-12-30')).toEqual({ from: '2026-12-28', to: '2027-01-03' });
  });

  it('weekDays elenca sette giorni consecutivi dal lunedì', () => {
    expect(weekDays('2026-12-28')).toEqual(['2026-12-28', '2026-12-29', '2026-12-30', '2026-12-31', '2027-01-01', '2027-01-02', '2027-01-03']);
  });

  it('numera le settimane secondo ISO 8601, anche la 53 e i primi giorni dell\'anno', () => {
    expect(isoWeek('2026-12-18')).toEqual({ year: 2026, week: 51 });
    expect(isoWeek('2026-01-01')).toEqual({ year: 2026, week: 1 }); // giovedì
    expect(isoWeek('2026-12-31')).toEqual({ year: 2026, week: 53 }); // il 2026 ha 53 settimane
    expect(isoWeek('2027-01-03')).toEqual({ year: 2026, week: 53 });
    expect(isoWeek('2027-01-04')).toEqual({ year: 2027, week: 1 });
    expect(isoWeek('2021-01-03')).toEqual({ year: 2020, week: 53 });
    expect(isoWeek('2020-12-31')).toEqual({ year: 2020, week: 53 });
    expect(isoWeek('2024-12-30')).toEqual({ year: 2025, week: 1 }); // lunedì di fine 2024 già nella settimana 1 del 2025
    expect(isoWeek('2028-02-29')).toEqual({ year: 2028, week: 9 });
    expect(isoWeek('2023-01-01')).toEqual({ year: 2022, week: 52 }); // domenica
  });
});

describe('mese', () => {
  it('trova primo e ultimo giorno, anche a febbraio bisestile', () => {
    expect(monthStart('2026-12-18')).toBe('2026-12-01');
    expect(monthEnd('2026-12-18')).toBe('2026-12-31');
    expect(monthEnd('2028-02-10')).toBe('2028-02-29');
    expect(monthEnd('2027-02-10')).toBe('2027-02-28');
    expect(monthEnd('2100-02-10')).toBe('2100-02-28');
  });

  it('addMonths tiene il giorno del mese o lo riduce all\'ultimo giorno disponibile', () => {
    expect(addMonths('2026-12-18', 1)).toBe('2027-01-18');
    expect(addMonths('2027-01-18', -1)).toBe('2026-12-18');
    expect(addMonths('2026-01-31', 1)).toBe('2026-02-28');
    expect(addMonths('2028-01-31', 1)).toBe('2028-02-29');
    expect(addMonths('2026-03-31', -1)).toBe('2026-02-28');
    expect(addMonths('2026-12-31', 2)).toBe('2027-02-28');
    expect(addMonths('2026-12-18', 12)).toBe('2027-12-18');
    expect(addMonths('2026-12-18', -24)).toBe('2024-12-18');
  });

  it('la griglia del mese parte dal lunedì della settimana del primo e finisce con la domenica dell\'ultima', () => {
    // Dicembre 2026: il primo è un martedì, l'ultimo un giovedì: cinque settimane.
    expect(monthGridRange('2026-12-18')).toEqual({ from: '2026-11-30', to: '2027-01-03' });
    const grid = monthGrid('2026-12-18');
    expect(grid).toHaveLength(5);
    expect(grid.every((week) => week.length === 7)).toBe(true);
    expect(grid[0]?.[0]).toBe('2026-11-30');
    expect(grid[4]?.[6]).toBe('2027-01-03');
    // Febbraio 2027 comincia di lunedì e finisce di domenica: quattro settimane esatte.
    expect(monthGridRange('2027-02-10')).toEqual({ from: '2027-02-01', to: '2027-02-28' });
    expect(monthGrid('2027-02-10')).toHaveLength(4);
    // Agosto 2026 comincia di sabato e finisce di lunedì: sei settimane.
    expect(monthGrid('2026-08-15')).toHaveLength(6);
    expect(monthGridRange('2026-08-15')).toEqual({ from: '2026-07-27', to: '2026-09-06' });
    // Il lunedì è sempre la prima colonna.
    for (const week of monthGrid('2028-02-15')) expect(weekStart(week[0] as string)).toBe(week[0]);
    expect(rangeLength(monthGridRange('2026-08-15'))).toBe(42);
  });
});

describe('todayUtc', () => {
  it('prende il giorno UTC dell\'istante, non quello locale', () => {
    expect(todayUtc(new Date('2026-12-18T23:59:59Z'))).toBe('2026-12-18');
    expect(todayUtc(new Date('2026-12-19T00:00:00Z'))).toBe('2026-12-19');
    expect(todayUtc(new Date('2026-12-31T23:30:00-05:00'))).toBe('2027-01-01'); // 04:30 UTC del giorno dopo
    expect(todayUtc(new Date('2026-12-18T00:30:00+02:00'))).toBe('2026-12-17'); // 22:30 UTC del giorno prima
  });
});

describe('formatUtcDay', () => {
  it('formatta il giorno UTC senza spostarlo col fuso del browser', () => {
    expect(formatUtcDay('2026-12-18', 'it', { day: 'numeric', month: 'long', year: 'numeric' })).toBe('18 dicembre 2026');
    expect(formatUtcDay('2026-12-18', 'en', { weekday: 'long' })).toBe('Friday');
    expect(formatUtcDay('2026-12-18', 'it', { weekday: 'short' })).toMatch(/^ven/);
    expect(formatUtcDay('2026-01-01', 'it', { day: 'numeric', month: 'long', year: 'numeric' })).toBe('1 gennaio 2026');
    expect(formatUtcDay('2028-02-29', 'it', { day: 'numeric', month: 'long' })).toBe('29 febbraio');
  });
});

describe('formatDayLong', () => {
  it('scrive giorno, mese per esteso e anno nella lingua data', () => {
    expect(formatDayLong('2026-12-18', 'it')).toBe('18 dicembre 2026');
    expect(formatDayLong('2028-02-29', 'en')).toBe('February 29, 2028');
  });
});

describe('weekStarts', () => {
  it('elenca i lunedì delle settimane toccate dall\'intervallo, anche solo in parte', () => {
    expect(weekStarts({ from: '2026-11-30', to: '2027-01-03' })).toEqual(['2026-11-30', '2026-12-07', '2026-12-14', '2026-12-21', '2026-12-28']);
    expect(weekStarts({ from: '2026-12-16', to: '2026-12-16' })).toEqual(['2026-12-14']);
    expect(weekStarts({ from: '2026-12-20', to: '2026-12-21' })).toEqual(['2026-12-14', '2026-12-21']);
    expect(weekStarts({ from: '2026-12-31', to: '2027-01-04' })).toEqual(['2026-12-28', '2027-01-04']);
  });
});
