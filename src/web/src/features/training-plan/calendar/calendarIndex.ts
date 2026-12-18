import type { CalendarList } from '../data/trainingPlanApi';

type Entry = CalendarList['entries'][number];
type DayTotals = CalendarList['days'][number];
type WeekTotals = CalendarList['weeks'][number];

/** La lettura del calendario indicizzata per giorno e per lunedì della settimana (ogni voce, totale e giorno una volta sola). */
export interface CalendarIndex {
  entriesByDay: ReadonlyMap<string, readonly Entry[]>;
  dayTotals: ReadonlyMap<string, DayTotals>;
  weekTotals: ReadonlyMap<string, WeekTotals>;
}

export function indexCalendar(list: CalendarList): CalendarIndex {
  const entriesByDay = new Map<string, Entry[]>();
  for (const entry of list.entries) entriesByDay.set(entry.day, [...(entriesByDay.get(entry.day) ?? []), entry]);
  return {
    entriesByDay,
    dayTotals: new Map(list.days.map((day) => [day.day, day])),
    weekTotals: new Map(list.weeks.map((week) => [week.start, week])),
  };
}
