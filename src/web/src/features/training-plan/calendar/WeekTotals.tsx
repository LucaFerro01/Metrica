import { useTranslation } from 'react-i18next';
import { addDays, formatUtcDay, isoWeek, weekStarts } from '../data/dates';
import type { DayRange } from '../data/dates';
import type { CalendarIndex } from './calendarIndex';
import { usePlannedText } from './plannedText';

// Carico pianificato per settimana lunedì-domenica UTC (REQ-034): un elemento per ogni settimana dell'intervallo visibile, anche vuota.
// I totali sono quelli del servizio (sommano solo le voci dell'intervallo letto) e dicono la parzialità.

export function WeekTotals({ range, index, locale }: { range: DayRange; index: CalendarIndex; locale: string }) {
  const { t } = useTranslation();
  const plannedText = usePlannedText();
  return (
    <section aria-labelledby="calendar-totals" className="flex min-w-0 flex-col gap-3">
      <h2 id="calendar-totals" className="text-lg font-semibold">
        {t('trainingPlan.calendar.totals.title')}
      </h2>
      <ul className="m-0 flex min-w-0 list-none flex-col gap-2 p-0">
        {weekStarts(range).map((start) => {
          const totals = index.weekTotals.get(start);
          return (
            <li key={start} className="min-w-0 rounded-lg border border-border bg-surface p-3 text-sm">
              <p className="font-medium">
                {t('trainingPlan.calendar.totals.week', {
                  week: isoWeek(start).week,
                  from: formatUtcDay(start, locale, { day: 'numeric', month: 'short' }),
                  to: formatUtcDay(addDays(start, 6), locale, { day: 'numeric', month: 'short' }),
                })}
                {' · '}
                {totals && totals.entryCount > 0 ? t('trainingPlan.calendar.count', { count: totals.entryCount }) : t('trainingPlan.calendar.totals.none')}
              </p>
              {totals && totals.entryCount > 0 ? <p>{plannedText.total(totals.planned)}</p> : null}
            </li>
          );
        })}
      </ul>
    </section>
  );
}
