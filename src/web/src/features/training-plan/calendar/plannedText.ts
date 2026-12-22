import { useMemo } from 'react';
import { useTranslation } from 'react-i18next';
import { useFormatters } from '@/shared/i18n/useFormatters';
import type { CalendarEntryItem } from '../data/trainingPlanApi';

// Testi del carico pianificato (REQ-034, REQ-007). Un valore parziale è sempre «almeno … (parziale)» e mai presentato come
// completo; uno senza nessun valore noto è «non calcolabile»; uno assente senza parzialità è «non disponibile».

type Planned = CalendarEntryItem['planned'];

export function usePlannedText() {
  const { t, i18n } = useTranslation();
  const format = useFormatters();
  const locale = i18n.resolvedLanguage ?? 'it';
  return useMemo(() => {
    const quantity = (value: string | null, partial: boolean): string => {
      if (value === null) return partial ? t('trainingPlan.calendar.value.unknownPartial') : t('common.unavailable');
      return partial ? t('trainingPlan.calendar.value.atLeast', { value }) : value;
    };
    const tss = (value: number | null): string | null =>
      value === null ? null : t('trainingPlan.calendar.value.tss', { value: new Intl.NumberFormat(locale, { maximumFractionDigits: 1 }).format(value) });
    const duration = (planned: Planned) => quantity(format.duration(planned.durationSeconds), planned.durationPartial);
    const distance = (planned: Planned) => quantity(format.distance(planned.distanceMeters), planned.distancePartial);
    const load = (planned: Planned) => quantity(tss(planned.loadTss), planned.loadPartial);
    return {
      duration,
      distance,
      load,
      /** «Previsto: durata …, distanza …, carico …» di una voce. */
      line: (planned: Planned) => t('trainingPlan.calendar.plannedLine', { duration: duration(planned), distance: distance(planned), load: load(planned) }),
      /** «Totale: durata …, distanza …, carico …» di un giorno o di una settimana. */
      total: (planned: Planned) => t('trainingPlan.calendar.totalLine', { duration: duration(planned), distance: distance(planned), load: load(planned) }),
    };
  }, [t, format, locale]);
}
