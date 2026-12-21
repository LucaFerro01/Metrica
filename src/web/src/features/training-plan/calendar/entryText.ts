import { useTranslation } from 'react-i18next';
import { MANUAL_WINDOW_DAYS } from '../data/matchRules';
import type { CalendarEntryItem } from '../data/trainingPlanApi';
import { dissolvedReasonKey, entryStatus, ratioPercent } from './entryStatus';

// Testi dello stato e dell'aderenza di una voce (un solo punto: li usano la scheda e la tabella equivalente).

/** Aderenza di volume in parole: «durata 95%, distanza 80%»; un rapporto ignoto è «non disponibile». */
export function useAdherenceText() {
  const { t, i18n } = useTranslation();
  const locale = i18n.resolvedLanguage ?? 'it';
  return (adherence: Pick<NonNullable<CalendarEntryItem['adherence']>, 'volume'> | null): string | null => {
    if (!adherence) return null;
    return t('trainingPlan.calendar.adherence.values', {
      duration: ratioPercent(adherence.volume.durationRatio, locale) ?? t('common.unavailable'),
      distance: ratioPercent(adherence.volume.distanceRatio, locale) ?? t('common.unavailable'),
    });
  };
}

/** Il minimo che serve per dire lo stato di una voce: lo hanno la voce del calendario e, ricostruito, l'abbinamento di un'attività. */
export type EntryStatusSource = Pick<CalendarEntryItem, 'state' | 'matchState' | 'dissolvedReason'>;

/** Testo dello stato di una voce (un solo punto, usato dalla scheda, dalla tabella, dalla Dashboard e dal dettaglio attività). */
export function useStatusText() {
  const { t } = useTranslation();
  return (entry: EntryStatusSource) => {
    const status = entryStatus(entry);
    return {
      primary: status.primary,
      primaryText: t(`trainingPlan.calendar.state.${status.primary}`),
      dissolvedText: status.dissolved
        ? t('trainingPlan.calendar.state.dissolved', { reason: t(`trainingPlan.calendar.dissolvedReasons.${dissolvedReasonKey(status.dissolved.reason)}`, { days: MANUAL_WINDOW_DAYS }) })
        : undefined,
    };
  };
}
