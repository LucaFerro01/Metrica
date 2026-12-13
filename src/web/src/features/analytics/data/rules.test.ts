import { describe, expect, it } from 'vitest';
import { addDaysIso, addYearsIso, formatIsoDate, isIsoDate, todayIso } from './dates';
import { fieldProblems, problemCode } from './problems';
import { birthDateMin, isStaticKind, parseDecimal, STATIC_VALID_FROM, VALID_FROM_MIN, validateValidFrom, validateValue, validFromMax } from './profileRules';
import { formatPace, parsePace, speedToPaceSeconds } from './units';
import { limitToInput, validateLimits } from './zoneRules';

describe('date di calendario (giorno UTC)', () => {
  it('riconosce solo yyyy-MM-dd con giorno esistente', () => {
    expect(isIsoDate('2026-12-10')).toBe(true);
    expect(isIsoDate('2024-02-29')).toBe(true);
    for (const bad of ['2026-02-30', '2026-13-01', '26-12-10', '2026-1-1', '2026-12-10T10:00', '', '10/12/2026', '2023-02-29']) {
      expect(isIsoDate(bad), bad).toBe(false);
    }
  });

  it('oggi è il giorno UTC, non quello del browser', () => {
    expect(todayIso(new Date('2026-12-10T23:30:00-05:00'))).toBe('2026-12-11');
    expect(todayIso(new Date('2026-12-10T00:30:00+05:00'))).toBe('2026-12-09');
  });

  it('somma giorni e anni (il 29 febbraio diventa 28 come DateOnly.AddYears)', () => {
    expect(addDaysIso('2026-12-10', 366)).toBe('2027-12-11');
    expect(addDaysIso('2026-03-01', -1)).toBe('2026-02-28');
    expect(addYearsIso('2026-12-10', -120)).toBe('1906-12-10');
    expect(addYearsIso('2024-02-29', -1)).toBe('2023-02-28');
    expect(addYearsIso('2024-02-29', -4)).toBe('2020-02-29');
  });

  it('formatta senza spostamenti di fuso', () => {
    expect(formatIsoDate('2026-01-05', 'it')).toBe('5 gen 2026');
    expect(formatIsoDate('2026-01-05', 'en')).toBe('Jan 5, 2026');
    expect(formatIsoDate('non-una-data', 'it')).toBeNull();
    expect(formatIsoDate(null, 'it')).toBeNull();
  });
});

describe('ritmo leggibile (m/s ↔ min/km e min/100 m)', () => {
  it('converte la velocità in secondi per distanza', () => {
    expect(speedToPaceSeconds(4, 1000)).toBe(250);
    expect(speedToPaceSeconds(1, 100)).toBe(100);
    expect(speedToPaceSeconds(0, 1000)).toBeNull();
    expect(speedToPaceSeconds(-1, 1000)).toBeNull();
    expect(speedToPaceSeconds(Number.NaN, 1000)).toBeNull();
  });

  it('scrive m:ss con il riporto sui secondi', () => {
    expect(formatPace(250)).toBe('4:10');
    expect(formatPace(59.6)).toBe('1:00');
    expect(formatPace(65)).toBe('1:05');
    expect(formatPace(null)).toBeNull();
    expect(formatPace(Number.POSITIVE_INFINITY)).toBeNull();
    expect(formatPace(-3)).toBeNull();
  });

  it('legge m:ss o i secondi, rifiuta il resto', () => {
    expect(parsePace('4:10')).toBe(250);
    expect(parsePace(' 5:00 ')).toBe(300);
    expect(parsePace('310')).toBe(310);
    expect(parsePace('310,5')).toBe(310.5);
    for (const bad of ['', 'abc', '4:75', '4:5', '-3', '1e3', '4:10:00']) {
      expect(parsePace(bad), bad).toBeNull();
    }
  });
});

describe('errori del servizio: solo i codici del type', () => {
  it('estrae il codice noto di un problema e scarta quelli sconosciuti o non di Metrica', () => {
    expect(problemCode({ type: 'urn:metrica:problem:profile-value-limit', title: 'x', detail: 'y' })).toBe('profile-value-limit');
    expect(problemCode({ type: 'urn:metrica:problem:nuovo-codice' })).toBeUndefined();
    expect(problemCode({ type: 'https://example.test/x' })).toBeUndefined();
    expect(problemCode(null)).toBeUndefined();
    expect(problemCode('testo')).toBeUndefined();
  });

  it('estrae gli errori per campo e non riporta mai testo del server', () => {
    const body = {
      type: 'urn:metrica:problem:validation-failed',
      detail: 'DETTAGLIO',
      errors: [
        { field: 'value', type: 'urn:metrica:problem:out-of-range' },
        { field: 'validFrom', type: 'urn:metrica:problem:codice-nuovo' },
        { field: 'altro', type: 'urn:metrica:problem:required' },
        'rotto',
      ],
    };
    expect(fieldProblems(body)).toEqual([
      { field: 'value', code: 'out-of-range' },
      { field: 'validFrom', code: undefined },
      { field: undefined, code: 'required' },
    ]);
    expect(fieldProblems({})).toEqual([]);
    expect(fieldProblems(null)).toEqual([]);
  });
});

describe('validazione dei valori del profilo (stessi intervalli del servizio)', () => {
  const today = '2026-12-10';

  it('legge numeri con virgola o punto e rifiuta il resto', () => {
    expect(parseDecimal('52,5')).toBe(52.5);
    expect(parseDecimal(' 52.5 ')).toBe(52.5);
    expect(parseDecimal('190')).toBe(190);
    for (const bad of ['', 'abc', '1e3', '1,2,3', '0x10', 'NaN', '1 000']) {
      expect(parseDecimal(bad), bad).toBeNull();
    }
  });

  it.each([
    ['hr_max', '100', true],
    ['hr_max', '250', true],
    ['hr_max', '99', false],
    ['hr_max', '251', false],
    ['hr_rest', '25', true],
    ['hr_rest', '120', true],
    ['hr_rest', '24', false],
    ['hr_rest', '121', false],
    ['ftp', '20', true],
    ['ftp', '2500', true],
    ['ftp', '-250', false],
    ['ftp', '2501', false],
    ['run_threshold_pace', '1', true],
    ['run_threshold_pace', '8', true],
    ['run_threshold_pace', '0,9', false],
    ['run_threshold_pace', '8,1', false],
    ['css', '0,3', true],
    ['css', '2,5', true],
    ['css', '0,29', false],
    ['css', '2,51', false],
    ['weight', '20', true],
    ['weight', '400', true],
    ['weight', '19,9', false],
    ['weight', '70000', false],
    ['height', '80', true],
    ['height', '260', true],
    ['height', '79', false],
    ['height', '1750', false],
  ] as const)('%s = %s → %s', (kind, text, ok) => {
    const result = validateValue(kind, text, today);
    expect(result.ok).toBe(ok);
    if (!ok) expect(result).toEqual({ ok: false, code: 'outOfRange' });
  });

  it('distingue obbligatorio, formato non valido, sesso e data di nascita', () => {
    expect(validateValue('ftp', '  ', today)).toEqual({ ok: false, code: 'required' });
    expect(validateValue('ftp', 'abc', today)).toEqual({ ok: false, code: 'invalid' });
    expect(validateValue('ftp', '250', today)).toEqual({ ok: true, value: 250 });
    expect(validateValue('weight', '70,5', today)).toEqual({ ok: true, value: 70.5 });
    expect(validateValue('sex', '', today)).toEqual({ ok: false, code: 'required' });
    expect(validateValue('sex', 'other', today)).toEqual({ ok: false, code: 'unknownValue' });
    expect(validateValue('sex', 'female', today)).toEqual({ ok: true, value: 'female' });
    expect(validateValue('birth_date', '1990-05-17', today)).toEqual({ ok: true, value: '1990-05-17' });
    expect(validateValue('birth_date', '17/05/1990', today)).toEqual({ ok: false, code: 'invalid' });
    expect(validateValue('birth_date', '2026-12-11', today)).toEqual({ ok: false, code: 'outOfRange' });
    expect(validateValue('birth_date', today, today)).toEqual({ ok: true, value: today });
    expect(validateValue('birth_date', birthDateMin(today), today).ok).toBe(true);
    expect(validateValue('birth_date', addDaysIso(birthDateMin(today), -1), today)).toEqual({ ok: false, code: 'outOfRange' });
  });

  it('«in vigore dal»: tra il 1970 e oggi più 366 giorni', () => {
    expect(validateValidFrom('', today)).toEqual({ ok: false, code: 'required' });
    expect(validateValidFrom('oggi', today)).toEqual({ ok: false, code: 'invalid' });
    expect(validateValidFrom('1969-12-31', today)).toEqual({ ok: false, code: 'outOfRange' });
    expect(validateValidFrom('1970-01-01', today)).toEqual({ ok: true, value: '1970-01-01' });
    expect(validateValidFrom(validFromMax(today), today).ok).toBe(true);
    expect(validateValidFrom(addDaysIso(validFromMax(today), 1), today)).toEqual({ ok: false, code: 'outOfRange' });
  });
});

describe('validazione dei limiti delle zone (stesse regole del servizio)', () => {
  it('FC: 4 limiti crescenti tra 30 e 250', () => {
    expect(validateLimits('hr', ['120', '130', '140', '150'])).toEqual({
      limits: [120, 130, 140, 150],
      fieldErrors: [null, null, null, null],
      groupError: null,
    });
    expect(validateLimits('hr', ['120', '120', '140', '150']).groupError).toBe('notMonotonic');
    expect(validateLimits('hr', ['150', '140', '130', '120']).groupError).toBe('notMonotonic');
    expect(validateLimits('hr', ['29', '130', '140', '251']).fieldErrors).toEqual(['outOfRange', null, null, 'outOfRange']);
    expect(validateLimits('hr', ['120', '', 'x', '150']).fieldErrors).toEqual([null, 'required', 'invalid', null]);
  });

  it('potenza: 6 limiti tra 1 e 2500', () => {
    expect(validateLimits('power', ['110', '150', '180', '210', '240', '300']).limits).toEqual([110, 150, 180, 210, 240, 300]);
    expect(validateLimits('power', ['0', '150', '180', '210', '240', '300']).fieldErrors[0]).toBe('outOfRange');
  });

  it('ritmo: m:ss, decrescenti (dal più lento al più veloce), tra 80 e 1800 s/km', () => {
    expect(validateLimits('run_pace', ['5:30', '5:00', '4:40', '4:20']).limits).toEqual([330, 300, 280, 260]);
    expect(validateLimits('run_pace', ['4:20', '4:40', '5:00', '5:30']).groupError).toBe('notMonotonic');
    expect(validateLimits('run_pace', ['5:30', '5:00', '4:40', '1:10']).fieldErrors[3]).toBe('outOfRange');
    expect(validateLimits('run_pace', ['31:00', '5:00', '4:40', '4:20']).fieldErrors[0]).toBe('outOfRange');
    expect(validateLimits('swim_pace', ['2:10', '2:00', '1:50', '1:40']).limits).toEqual([130, 120, 110, 100]);
    expect(validateLimits('swim_pace', ['2:10', '2:00', '1:50', '0:30']).fieldErrors[3]).toBe('outOfRange');
  });

  it('prepara il testo di un limite per il campo', () => {
    expect(limitToInput('hr', 143.456)).toBe('143.46');
    expect(limitToInput('hr', 120)).toBe('120');
    expect(limitToInput('run_pace', 286.4)).toBe('4:46');
  });
});

describe('tipi senza data di validità', () => {
  it('altezza, data di nascita e sesso sono statici e usano la data minima del servizio', () => {
    expect(['height', 'birth_date', 'sex'].every((k) => isStaticKind(k as never))).toBe(true);
    expect(['hr_max', 'hr_rest', 'ftp', 'run_threshold_pace', 'css', 'weight'].some((k) => isStaticKind(k as never))).toBe(false);
    expect(STATIC_VALID_FROM).toBe('1970-01-01');
    expect(STATIC_VALID_FROM).toBe(VALID_FROM_MIN);
  });
});
