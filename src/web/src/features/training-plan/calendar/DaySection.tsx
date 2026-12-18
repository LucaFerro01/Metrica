import { Plus } from 'lucide-react';
import { useId } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, cn } from '@/shared/ui';
import type { CalendarEntryItem, CalendarList } from '../data/trainingPlanApi';
import { EntryCard } from './EntryCard';
import { usePlannedText } from './plannedText';

// Un giorno con le sue voci, il totale pianificato (con la parzialità dichiarata) e «Aggiungi allenamento». Lo usano la vista a
// settimana (una sezione per giorno) e la vista a mese (il giorno scelto sotto la griglia).

interface DaySectionProps {
  /** Titolo visibile e nome della sezione (già tradotto). */
  title: string;
  /** Il giorno a parole (senza «oggi»), per il nome accessibile di «Aggiungi allenamento». */
  dayLabel: string;
  day: string;
  today: boolean;
  entries: readonly CalendarEntryItem[];
  total: CalendarList['days'][number] | undefined;
  onAdd: (day: string, trigger: HTMLElement) => void;
  onSaved: (text: string, day?: string) => void;
  onReload: () => void;
}

export function DaySection({ title, dayLabel, day, today, entries, total, onAdd, onSaved, onReload }: DaySectionProps) {
  const { t } = useTranslation();
  const plannedText = usePlannedText();
  const headingId = useId();
  return (
    <section aria-labelledby={headingId} className={cn('flex min-w-0 flex-col gap-2 rounded-lg border bg-surface p-3', today ? 'border-accent' : 'border-border')}>
      <h3 id={headingId} className="text-base font-semibold break-words">
        {title}
      </h3>
      {entries.length > 0 ? <p className="text-sm text-muted">{t('trainingPlan.calendar.count', { count: entries.length })}</p> : null}
      {total ? (
        <p data-testid="day-total" className="text-sm">
          {plannedText.total(total.planned)}
        </p>
      ) : null}
      {entries.length > 0 ? (
        <ul className="m-0 flex min-w-0 list-none flex-col gap-2 p-0">
          {entries.map((entry) => (
            <li key={entry.id} className="min-w-0">
              <EntryCard entry={entry} onSaved={onSaved} onReload={onReload} />
            </li>
          ))}
        </ul>
      ) : (
        <p className="text-sm text-muted">{t('trainingPlan.calendar.emptyDay')}</p>
      )}
      <div>
        <Button variant="ghost" className="px-3" aria-label={t('trainingPlan.calendar.addToDayNamed', { day: dayLabel })} onClick={(event) => onAdd(day, event.currentTarget)}>
          <Plus aria-hidden="true" className="size-4 shrink-0" />
          {t('trainingPlan.calendar.addToDay')}
        </Button>
      </div>
    </section>
  );
}
