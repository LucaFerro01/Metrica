import { type KeyboardEvent, useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { cn } from '@/shared/ui';
import { addDays, formatUtcDay, monthGrid, monthGridRange, monthStart, weekDays, weekEnd, weekStart } from '../data/dates';
import type { CalendarIndex } from './calendarIndex';
import { DaySection } from './DaySection';

// Vista a mese (REQ-034): griglia a sette colonne con le settimane intere (lunedì-domenica, UTC). Ogni giorno è un pulsante con
// il nome a parole e il numero di allenamenti; si sceglie con clic o Invio e le sue voci compaiono sotto la griglia. Tastiera: un solo
// giorno è raggiungibile con Tab e le frecce spostano il focus tra i giorni (a destra e a sinistra di uno, su e giù di sette, Home e
// Fine all'inizio e alla fine della settimana, PageUp e PageDown al mese prima e dopo).

interface MonthViewProps {
  anchor: string;
  selected: string;
  today: string;
  index: CalendarIndex;
  locale: string;
  onSelect: (day: string) => void;
  /** PageUp (-1) e PageDown (+1): mese prima e dopo, tenendo il giorno del mese. */
  onStepMonth: (direction: 1 | -1) => void;
  onAdd: (day: string, trigger: HTMLElement) => void;
  onSaved: (text: string, day?: string) => void;
  onReload: () => void;
}

export function MonthView({ anchor, selected, today, index, locale, onSelect, onStepMonth, onAdd, onSaved, onReload }: MonthViewProps) {
  const { t } = useTranslation();
  const weeks = monthGrid(anchor);
  const range = monthGridRange(anchor);
  const month = monthStart(anchor).slice(0, 7);
  const cells = useRef(new Map<string, HTMLButtonElement>());
  const [focusDay, setFocusDay] = useState<string | undefined>();
  // Raggiungibile con Tab: il giorno su cui è il focus, altrimenti quello scelto (se è nella griglia), altrimenti il primo del mese.
  const tabbable = [focusDay, selected, monthStart(anchor)].find((day) => day !== undefined && day >= range.from && day <= range.to);

  const move = (to: string) => {
    if (to < range.from || to > range.to) return;
    setFocusDay(to);
    cells.current.get(to)?.focus();
  };

  // Dopo PageUp/PageDown il mese nuovo può arrivare più tardi: appena la griglia cambia, il focus va al giorno scelto.
  const refocus = useRef(false);
  useEffect(() => {
    if (refocus.current) {
      refocus.current = false;
      cells.current.get(selected)?.focus();
    }
  }, [anchor, selected]);

  const onKeyDown = (event: KeyboardEvent, day: string) => {
    if (event.key === 'PageUp' || event.key === 'PageDown') {
      event.preventDefault();
      refocus.current = true;
      onStepMonth(event.key === 'PageDown' ? 1 : -1);
      return;
    }
    const target: Record<string, string> = {
      ArrowLeft: addDays(day, -1),
      ArrowRight: addDays(day, 1),
      ArrowUp: addDays(day, -7),
      ArrowDown: addDays(day, 7),
      Home: weekStart(day),
      End: weekEnd(day),
    };
    const to = target[event.key];
    if (to === undefined) return;
    event.preventDefault();
    move(to);
  };

  const dayLong = (day: string) => formatUtcDay(day, locale, { weekday: 'long', day: 'numeric', month: 'long', year: 'numeric' });
  const selectedLabel = formatUtcDay(selected, locale, { weekday: 'long', day: 'numeric', month: 'long' });

  return (
    <div className="flex min-w-0 flex-col gap-4">
      <div role="group" aria-label={t('trainingPlan.calendar.month.group')} className="grid min-w-0 grid-cols-7 gap-1">
        {weekDays(range.from).map((day) => (
          <div key={day} data-testid="weekday" aria-hidden="true" className="truncate text-center text-xs font-medium text-muted uppercase">
            {formatUtcDay(day, locale, { weekday: 'short' })}
          </div>
        ))}
        {weeks.flat().map((day) => {
          const count = index.entriesByDay.get(day)?.length ?? 0;
          const name = count === 0 ? t('trainingPlan.calendar.month.cellNone', { day: dayLong(day) }) : t('trainingPlan.calendar.month.cell', { day: dayLong(day), count });
          return (
            <button
              key={day}
              type="button"
              ref={(element) => {
                if (element) cells.current.set(day, element);
                else cells.current.delete(day);
              }}
              aria-label={name}
              aria-pressed={day === selected}
              aria-current={day === today ? 'date' : undefined}
              tabIndex={day === tabbable ? 0 : -1}
              onClick={() => onSelect(day)}
              onFocus={() => setFocusDay(day)}
              onKeyDown={(event) => onKeyDown(event, day)}
              className={cn(
                'flex min-h-11 min-w-0 flex-col items-center justify-start gap-0.5 rounded-md border px-0.5 py-1 text-sm sm:min-h-16 sm:items-start sm:px-2',
                'focus-visible:outline-2 focus-visible:outline-offset-1 focus-visible:outline-accent',
                day === selected ? 'border-accent bg-accent text-accent-foreground' : 'border-border bg-surface',
                day !== selected && day.slice(0, 7) !== month ? 'text-muted' : null,
                day === today && day !== selected ? 'border-2 border-accent' : null,
              )}
            >
              <span aria-hidden="true" className="font-medium">
                {Number(day.slice(8, 10))}
              </span>
              {count > 0 ? (
                <span aria-hidden="true" className={cn('rounded-full px-1.5 text-xs font-medium', day === selected ? 'bg-accent-foreground text-accent' : 'bg-accent text-accent-foreground')}>
                  {count}
                </span>
              ) : null}
            </button>
          );
        })}
      </div>
      <DaySection
        day={selected}
        dayLabel={selectedLabel}
        title={t('trainingPlan.calendar.selectedDay', { day: selectedLabel })}
        today={selected === today}
        entries={index.entriesByDay.get(selected) ?? []}
        total={index.dayTotals.get(selected)}
        onAdd={onAdd}
        onSaved={onSaved}
        onReload={onReload}
      />
    </div>
  );
}
