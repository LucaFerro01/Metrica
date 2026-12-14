import type { TFunction } from 'i18next';
import { MAX_RANGE_DAYS, type RangeProblem } from '../data/ranges';

export type RangeField = 'from' | 'to' | 'range';

/**
 * Testo di un problema di intervallo, da codice. Con `period` (A o B) il testo nomina il periodo del confronto; senza, è quello
 * dell'intervallo singolo di curva, riepiloghi e stime.
 */
export function rangeMessage(t: TFunction, problem: RangeProblem, field: RangeField, period?: 'A' | 'B'): string {
  const max = MAX_RANGE_DAYS;
  if (period) {
    switch (problem) {
      case 'required':
        return t('analytics.compare.errors.required', { period });
      case 'invalid-date':
        return t('analytics.compare.errors.invalidDate', { period });
      case 'inverted':
        return t('analytics.compare.errors.inverted', { period });
      case 'future':
        return t(field === 'from' ? 'analytics.compare.errors.futureFrom' : 'analytics.compare.errors.future', { period });
      case 'too-large':
        return t('analytics.compare.errors.tooLarge', { period, max });
    }
  }
  switch (problem) {
    case 'required':
      return t('analytics.range.errors.required');
    case 'invalid-date':
      return t('analytics.range.errors.invalidDate');
    case 'inverted':
      return t('analytics.range.errors.inverted');
    case 'future':
      return t(field === 'from' ? 'analytics.range.errors.futureFrom' : 'analytics.range.errors.future');
    case 'too-large':
      return t('analytics.range.errors.tooLarge', { max });
  }
}
