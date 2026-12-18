import { useTranslation } from 'react-i18next';
import { formatUtcDay, weekDays } from '../data/dates';
import type { CalendarIndex } from './calendarIndex';
import { DaySection } from './DaySection';

// Vista a settimana (REQ-034): sette giorni da lunedì a domenica (UTC), ognuno con le sue voci. Una colonna sul telefono, più colonne
// man mano che c'è spazio, sette solo su schermi molto larghi: le schede delle voci portano quattro azioni e hanno bisogno di larghezza.

interface WeekViewProps {
  anchor: string;
  today: string;
  index: CalendarIndex;
  locale: string;
  onAdd: (day: string, trigger: HTMLElement) => void;
  onSaved: (text: string, day?: string) => void;
  onReload: () => void;
}

export function WeekView({ anchor, today, index, locale, onAdd, onSaved, onReload }: WeekViewProps) {
  const { t } = useTranslation();
  return (
    <div className="grid min-w-0 grid-cols-1 gap-3 sm:grid-cols-2 lg:grid-cols-4 2xl:grid-cols-7">
      {weekDays(anchor).map((day) => {
        const label = formatUtcDay(day, locale, { weekday: 'long', day: 'numeric', month: 'long' });
        return (
          <DaySection
            key={day}
            day={day}
            dayLabel={label}
            title={day === today ? `${label} (${t('trainingPlan.calendar.today')})` : label}
            today={day === today}
            entries={index.entriesByDay.get(day) ?? []}
            total={index.dayTotals.get(day)}
            onAdd={onAdd}
            onSaved={onSaved}
            onReload={onReload}
          />
        );
      })}
    </div>
  );
}
