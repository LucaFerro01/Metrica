import { useTranslation } from 'react-i18next';
import type { CalendarEntryItem } from '../data/trainingPlanApi';
import { dissolvedReasonKey, entryStatus, ratioPercent } from './entryStatus';

// Testi dello stato e dell'aderenza di una voce (un solo punto: li usano la scheda e la tabella equivalente).

/** Aderenza di volume in parole: «durata 95%, distanza 80%»; un rapporto ignoto è «non disponibile». */
export function useAdherenceText() {
  const { t, i18n } = useTranslation();
  const locale = i18n.resolvedLanguage ?? 'it';
  return (adherence: CalendarEntryItem['adherence']): string | null => {
    if (!adherence) return null;
    return t('trainingPlan.calendar.adherence.values', {
      duration: ratioPercent(adherence.volume.durationRatio, locale) ?? t('common.unavailable'),
      distance: ratioPercent(adherence.volume.distanceRatio, locale) ?? t('common.unavailable'),
    });
  };
}

/** Testo dello stato di una voce (un solo punto, usato dalla scheda e dalla tabella). */
export function useStatusText() {
  const { t } = useTranslation();
  return (entry: CalendarEntryItem) => {
    const status = entryStatus(entry);
    return {
      primary: status.primary,
      primaryText: t(`trainingPlan.calendar.state.${status.primary}`),
      dissolvedText: status.dissolved
        ? t('trainingPlan.calendar.state.dissolved', { reason: t(`trainingPlan.calendar.dissolvedReasons.${dissolvedReasonKey(status.dissolved.reason)}`) })
        : undefined,
    };
  };
}
