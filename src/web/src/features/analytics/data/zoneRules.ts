import { formatPace, parsePace } from './units';
import { parseDecimal } from './profileRules';

// Regole dei limiti delle zone, le stesse del servizio (`ZoneMetricCatalog`): quanti limiti, intervallo ammesso, ordine stretto.
// Frequenza cardiaca e potenza sono in bpm e W (limiti crescenti); i ritmi in secondi per km (corsa) o per 100 m (nuoto), dalla
// zona più lenta alla più veloce (limiti decrescenti). Il servizio resta l'autorità.

export const ZONE_METRICS = ['hr', 'power', 'run_pace', 'swim_pace'] as const;

export type ZoneMetric = (typeof ZONE_METRICS)[number];

export interface ZoneRule {
  /** Numero di limiti: uno in meno del numero di zone. */
  limits: number;
  min: number;
  max: number;
  /** Unità mostrata. */
  unit: 'bpm' | 'W' | 'min/km' | 'min/100 m';
  /** Ritmo: valori in secondi per distanza, scritti `m:ss`, in ordine decrescente. */
  pace: boolean;
}

// Velocità massime accettate dalle formule: 12,5 m/s in corsa e 3 m/s a nuoto (da cui il ritmo minimo).
export const ZONE_RULES: Record<ZoneMetric, ZoneRule> = {
  hr: { limits: 4, min: 30, max: 250, unit: 'bpm', pace: false },
  power: { limits: 6, min: 1, max: 2500, unit: 'W', pace: false },
  run_pace: { limits: 4, min: 1000 / 12.5, max: 1800, unit: 'min/km', pace: true },
  swim_pace: { limits: 4, min: 100 / 3, max: 600, unit: 'min/100 m', pace: true },
};

export function isZoneMetric(value: string): value is ZoneMetric {
  return (ZONE_METRICS as readonly string[]).includes(value);
}

/** Numero di zone di una metrica. */
export function zoneCount(metric: ZoneMetric): number {
  return ZONE_RULES[metric].limits + 1;
}

export type LimitErrorCode = 'required' | 'invalid' | 'outOfRange';
export type GroupErrorCode = 'notMonotonic';

export interface LimitsResult {
  /** I limiti, se tutto è valido. */
  limits: number[] | null;
  /** Errore per ciascun campo (stessa lunghezza dei campi, `null` se valido). */
  fieldErrors: (LimitErrorCode | null)[];
  /** Errore dell'insieme (ordine non rispettato), solo se i singoli campi sono validi. */
  groupError: GroupErrorCode | null;
}

/** Valida i testi dei limiti di una metrica come il servizio: numeri finiti nell'intervallo, nell'ordine stretto giusto. */
export function validateLimits(metric: ZoneMetric, raw: readonly string[]): LimitsResult {
  const rule = ZONE_RULES[metric];
  const parsed: (number | null)[] = [];
  const fieldErrors = raw.map((text, index): LimitErrorCode | null => {
    if (text.trim() === '') {
      parsed[index] = null;
      return 'required';
    }
    const value = rule.pace ? parsePace(text) : parseDecimal(text);
    parsed[index] = value;
    if (value === null) return 'invalid';
    return value < rule.min || value > rule.max ? 'outOfRange' : null;
  });
  if (fieldErrors.some((error) => error !== null)) return { limits: null, fieldErrors, groupError: null };

  const values = parsed as number[];
  const ordered = values.every((value, index) => index === 0 || (rule.pace ? value < values[index - 1]! : value > values[index - 1]!));
  return ordered
    ? { limits: values, fieldErrors, groupError: null }
    : { limits: null, fieldErrors, groupError: 'notMonotonic' };
}

/** Testo di un limite nel campo di inserimento: `m:ss` per i ritmi, il numero (al più 2 decimali) per gli altri. */
export function limitToInput(metric: ZoneMetric, value: number): string {
  return ZONE_RULES[metric].pace ? (formatPace(value) ?? '') : String(Number(value.toFixed(2)));
}
