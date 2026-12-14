import { addDaysIso, isIsoDate } from './dates';

// Intervalli di date delle letture di analisi (curva di forma, riepiloghi, stime, confronto). Le regole sono quelle del servizio:
// date `yyyy-MM-dd` in giorni UTC, `from` non dopo `to`, `to` non oltre oggi (UTC), al massimo 1830 giorni con gli estremi inclusi.
// Il web le controlla prima di chiamare, così l'utente vede l'errore sul campo; l'errore del servizio resta comunque gestito da codice.

/** Ampiezza massima di un intervallo (5 anni, estremi inclusi): quella di `Fitness.MaxRangeDays` nel servizio. */
export const MAX_RANGE_DAYS = 1830;

export interface DateRangeValue {
  from: string;
  to: string;
}

export type RangeProblem = 'required' | 'invalid-date' | 'inverted' | 'future' | 'too-large';

export interface RangeCheck {
  /** Il primo problema trovato per ciascun campo: `from` o `to`. */
  from?: RangeProblem;
  to?: RangeProblem;
  /** Problema dell'intervallo nel suo insieme (invertito, troppo ampio): si mostra una volta, sotto i campi. */
  range?: Extract<RangeProblem, 'inverted' | 'too-large'>;
}

/** Giorni dell'intervallo, estremi inclusi (entrambe le date devono essere valide). */
export function rangeDays(from: string, to: string): number {
  const [fy, fm, fd] = from.split('-').map(Number) as [number, number, number];
  const [ty, tm, td] = to.split('-').map(Number) as [number, number, number];
  return Math.round((Date.UTC(ty, tm - 1, td) - Date.UTC(fy, fm - 1, fd)) / 86_400_000) + 1;
}

/** Controlla un intervallo scritto dall'utente; `null` se è accettabile. */
export function checkRange(from: string, to: string, today: string): RangeCheck | null {
  const result: RangeCheck = {};
  for (const [field, value] of [
    ['from', from],
    ['to', to],
  ] as const) {
    if (value.trim() === '') result[field] = 'required';
    else if (!isIsoDate(value)) result[field] = 'invalid-date';
  }
  if (result.to === undefined && to > today) result.to = 'future';
  if (result.from === undefined && from > today) result.from = 'future';
  if (result.from === undefined && result.to === undefined) {
    if (from > to) result.range = 'inverted';
    else if (rangeDays(from, to) > MAX_RANGE_DAYS) result.range = 'too-large';
  }
  return Object.keys(result).length === 0 ? null : result;
}

/** Gli ultimi `days` giorni, oggi compreso. */
export function lastDays(days: number, today: string): DateRangeValue {
  return { from: addDaysIso(today, -(days - 1)), to: today };
}

/** Due intervalli adiacenti di `days` giorni: B gli ultimi (oggi compreso) e A i precedenti, subito prima di B. */
export function lastAndPrevious(days: number, today: string): { a: DateRangeValue; b: DateRangeValue } {
  const b = lastDays(days, today);
  return { a: { from: addDaysIso(b.from, -days), to: addDaysIso(b.from, -1) }, b };
}

export function sameRange(left: DateRangeValue, right: DateRangeValue): boolean {
  return left.from === right.from && left.to === right.to;
}
