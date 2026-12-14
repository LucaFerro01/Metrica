import { addDaysIso, addYearsIso, isIsoDate } from './dates';
import { PACE_DISTANCE_METERS } from './units';

// Regole di validazione dei valori del profilo, le stesse del servizio (`ProfileLimits`): intervalli plausibili, non clinici, per
// respingere errori di battitura e di unità. Il servizio resta l'autorità: ogni suo rifiuto si mostra con il testo del codice.
// Intervalli ed estremi inclusi; le unità sono quelle dell'API (ritmo di soglia e CSS in m/s).

export const PROFILE_KINDS = [
  'hr_max',
  'hr_rest',
  'ftp',
  'run_threshold_pace',
  'css',
  'weight',
  'height',
  'birth_date',
  'sex',
] as const;

export type ProfileKind = (typeof PROFILE_KINDS)[number];

export type NumericKind = 'hr_max' | 'hr_rest' | 'ftp' | 'run_threshold_pace' | 'css' | 'weight' | 'height';

export interface NumericRule {
  min: number;
  max: number;
  /** Unità del valore nell'API. */
  unit: 'bpm' | 'W' | 'm/s' | 'kg' | 'cm';
  /** Ritmo: lo stesso valore (m/s) si mostra anche come min/km o min/100 m. */
  pace?: keyof typeof PACE_DISTANCE_METERS;
}

export const NUMERIC_RULES: Record<NumericKind, NumericRule> = {
  hr_max: { min: 100, max: 250, unit: 'bpm' },
  hr_rest: { min: 25, max: 120, unit: 'bpm' },
  ftp: { min: 20, max: 2500, unit: 'W' },
  run_threshold_pace: { min: 1, max: 8, unit: 'm/s', pace: 'run' },
  css: { min: 0.3, max: 2.5, unit: 'm/s', pace: 'swim' },
  weight: { min: 20, max: 400, unit: 'kg' },
  height: { min: 80, max: 260, unit: 'cm' },
};

export function isProfileKind(value: string): value is ProfileKind {
  return (PROFILE_KINDS as readonly string[]).includes(value);
}

/** Tipi che valgono per tutte le attività: nessuna data di validità nel modulo, un solo valore (niente storico). */
export const STATIC_KINDS = ['height', 'birth_date', 'sex'] as const;
export type StaticKind = (typeof STATIC_KINDS)[number];

export function isStaticKind(kind: ProfileKind): kind is StaticKind {
  return (STATIC_KINDS as readonly string[]).includes(kind);
}

/**
 * `valid_from` con cui il web salva sempre altezza, data di nascita e sesso. È `MinValidFrom` del servizio (`ProfileLimits.cs`): con
 * DEC-015 il valore in vigore prima del primo `valid_from` è il primo, quindi un valore a questa data vale per tutto lo storico.
 * Il salvataggio è un upsert su (tipo, `valid_from`): salvare di nuovo sostituisce il valore.
 */
export const STATIC_VALID_FROM = '1970-01-01';

export function isNumericKind(kind: ProfileKind): kind is NumericKind {
  return kind in NUMERIC_RULES;
}

export const SEX_VALUES = ['male', 'female'] as const;
export type SexValue = (typeof SEX_VALUES)[number];

/** Prima data accettata per «in vigore dal». */
export const VALID_FROM_MIN = '1970-01-01';
/** Giorni nel futuro oltre i quali la data è rifiutata (un nuovo test pianificato, non oltre). */
export const VALID_FROM_MAX_FUTURE_DAYS = 366;
/** Età massima plausibile per la data di nascita, in anni. */
export const MAX_AGE_YEARS = 120;

/** Ultima data ammessa per «in vigore dal», dato «oggi». */
export function validFromMax(today: string): string {
  return addDaysIso(today, VALID_FROM_MAX_FUTURE_DAYS);
}

/** Prima data di nascita ammessa, dato «oggi». */
export function birthDateMin(today: string): string {
  return addYearsIso(today, -MAX_AGE_YEARS);
}

/** Il testo di un numero scritto da una persona (virgola o punto decimale, nessun esponente) → numero; `null` se non lo è. */
export function parseDecimal(text: string): number | null {
  const trimmed = text.trim();
  if (!/^[+-]?\d+(?:[.,]\d+)?$/.test(trimmed)) return null;
  const value = Number(trimmed.replace(',', '.'));
  return Number.isFinite(value) ? value : null;
}

export type ValueErrorCode = 'required' | 'invalid' | 'outOfRange' | 'unknownValue';

export type ValueResult =
  | { ok: true; value: number | string }
  | { ok: false; code: ValueErrorCode };

/** Valida il testo inserito per un tipo (numero, data di nascita `yyyy-MM-dd` o sesso). */
export function validateValue(kind: ProfileKind, raw: string, today: string): ValueResult {
  const text = raw.trim();
  if (text === '') return { ok: false, code: 'required' };

  if (isNumericKind(kind)) {
    const number = parseDecimal(text);
    if (number === null) return { ok: false, code: 'invalid' };
    const { min, max } = NUMERIC_RULES[kind];
    return number < min || number > max ? { ok: false, code: 'outOfRange' } : { ok: true, value: number };
  }

  if (kind === 'sex') {
    return (SEX_VALUES as readonly string[]).includes(text) ? { ok: true, value: text } : { ok: false, code: 'unknownValue' };
  }

  if (!isIsoDate(text)) return { ok: false, code: 'invalid' };
  return text > today || text < birthDateMin(today) ? { ok: false, code: 'outOfRange' } : { ok: true, value: text };
}

export type ValidFromErrorCode = 'required' | 'invalid' | 'outOfRange';

export type ValidFromResult = { ok: true; value: string } | { ok: false; code: ValidFromErrorCode };

/** Valida «in vigore dal»: data `yyyy-MM-dd` tra il 1970 e oggi più 366 giorni. */
export function validateValidFrom(raw: string, today: string): ValidFromResult {
  const text = raw.trim();
  if (text === '') return { ok: false, code: 'required' };
  if (!isIsoDate(text)) return { ok: false, code: 'invalid' };
  return text < VALID_FROM_MIN || text > validFromMax(today) ? { ok: false, code: 'outOfRange' } : { ok: true, value: text };
}
