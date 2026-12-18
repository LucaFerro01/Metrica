// Aritmetica dei giorni UTC (REQ-034, DEC-006). Un giorno è la stringa `yyyy-MM-dd`, mai un `Date` locale: ogni calcolo passa dal numero
// di giorni dall'epoca UTC (`Date.UTC`), quindi non c'è fuso del browser, ora legale o mezzanotte che sposti una data. Le settimane sono
// quelle ISO 8601 (lunedì-domenica), le stesse del servizio.

export type Day = string;

export interface DayRange {
  from: Day;
  to: Day;
}

const MS_PER_DAY = 86_400_000;
const DAY_PATTERN = /^(\d{4})-(\d{2})-(\d{2})$/;

function parse(day: Day): { year: number; month: number; date: number } | undefined {
  const match = DAY_PATTERN.exec(day);
  if (!match) return undefined;
  return { year: Number(match[1]), month: Number(match[2]), date: Number(match[3]) };
}

/** Millisecondi UTC della mezzanotte del giorno (il giorno deve essere valido). */
function toMs(day: Day): number {
  const parts = parse(day);
  if (!parts) throw new RangeError(`Giorno non valido: ${day}`);
  const date = new Date(0);
  date.setUTCFullYear(parts.year, parts.month - 1, parts.date); // setUTCFullYear: gli anni 0-99 non diventano 1900-1999
  date.setUTCHours(0, 0, 0, 0);
  return date.getTime();
}

function fromMs(ms: number): Day {
  const date = new Date(ms);
  const year = String(date.getUTCFullYear()).padStart(4, '0');
  const month = String(date.getUTCMonth() + 1).padStart(2, '0');
  const dayOfMonth = String(date.getUTCDate()).padStart(2, '0');
  return `${year}-${month}-${dayOfMonth}`;
}

/** Vero per una data reale nel formato `yyyy-MM-dd` (esclusi `2026-02-29`, `2026-13-01`, `2026-1-5`, orari). */
export function isValidDay(value: string): boolean {
  const parts = parse(value);
  if (!parts || parts.month < 1 || parts.month > 12 || parts.date < 1) return false;
  return fromMs(toMs(value)) === value;
}

/** Il giorno UTC dell'istante dato (di predefinito adesso). */
export function todayUtc(now: Date = new Date()): Day {
  return fromMs(Date.UTC(now.getUTCFullYear(), now.getUTCMonth(), now.getUTCDate()));
}

export function addDays(day: Day, count: number): Day {
  return fromMs(toMs(day) + count * MS_PER_DAY);
}

/** Giorni da `from` a `to` (con segno: negativo se `to` precede `from`). */
export function daysBetween(from: Day, to: Day): number {
  return Math.round((toMs(to) - toMs(from)) / MS_PER_DAY);
}

/** Numero di giorni dell'intervallo, estremi inclusi. */
export function rangeLength(range: DayRange): number {
  return daysBetween(range.from, range.to) + 1;
}

/** Giorno della settimana con il lunedì a 0 e la domenica a 6. */
function weekdayIndex(day: Day): number {
  return (new Date(toMs(day)).getUTCDay() + 6) % 7;
}

export function weekStart(day: Day): Day {
  return addDays(day, -weekdayIndex(day));
}

export function weekEnd(day: Day): Day {
  return addDays(weekStart(day), 6);
}

export function weekRange(day: Day): DayRange {
  const from = weekStart(day);
  return { from, to: addDays(from, 6) };
}

/** I sette giorni della settimana che contiene `day`, dal lunedì. */
export function weekDays(day: Day): Day[] {
  const from = weekStart(day);
  return Array.from({ length: 7 }, (_, index) => addDays(from, index));
}

/** Anno e numero della settimana ISO 8601: la settimana appartiene all'anno del suo giovedì. */
export function isoWeek(day: Day): { year: number; week: number } {
  const thursday = addDays(weekStart(day), 3);
  const year = Number(thursday.slice(0, 4));
  const firstOfYear = `${String(year).padStart(4, '0')}-01-01`;
  return { year, week: Math.floor(daysBetween(firstOfYear, thursday) / 7) + 1 };
}

export function monthStart(day: Day): Day {
  return `${day.slice(0, 7)}-01`;
}

export function monthEnd(day: Day): Day {
  return addDays(addMonths(monthStart(day), 1), -1);
}

/** Somma mesi tenendo il giorno del mese o, se non esiste nel mese di arrivo, l'ultimo giorno (31 gennaio + 1 mese = 28 o 29 febbraio). */
export function addMonths(day: Day, count: number): Day {
  const parts = parse(day);
  if (!parts) throw new RangeError(`Giorno non valido: ${day}`);
  const index = parts.year * 12 + (parts.month - 1) + count;
  const year = Math.floor(index / 12);
  const month = (index % 12 + 12) % 12 + 1;
  const first = `${String(year).padStart(4, '0')}-${String(month).padStart(2, '0')}-01`;
  const last = Number(addDays(addMonthsStart(first), -1).slice(8, 10));
  return `${first.slice(0, 8)}${String(Math.min(parts.date, last)).padStart(2, '0')}`;
}

/** Primo giorno del mese successivo a quello di `first` (`first` è un primo del mese). */
function addMonthsStart(first: Day): Day {
  const year = Number(first.slice(0, 4));
  const month = Number(first.slice(5, 7));
  const next = month === 12 ? { year: year + 1, month: 1 } : { year, month: month + 1 };
  return `${String(next.year).padStart(4, '0')}-${String(next.month).padStart(2, '0')}-01`;
}

/** Intervallo mostrato dalla vista mensile: dal lunedì della settimana del primo alla domenica di quella dell'ultimo giorno. */
export function monthGridRange(day: Day): DayRange {
  return { from: weekStart(monthStart(day)), to: weekEnd(monthEnd(day)) };
}

/** Le settimane (sette giorni dal lunedì) della vista mensile di `day`. */
export function monthGrid(day: Day): Day[][] {
  const { from, to } = monthGridRange(day);
  return Array.from({ length: rangeLength({ from, to }) / 7 }, (_, week) => weekDays(addDays(from, week * 7)));
}

/** Giorno UTC formattato nella lingua data: il fuso è fissato a UTC, così `2026-12-18` resta il 18 qualunque sia il fuso del browser. */
export function formatUtcDay(day: Day, locale: string, options: Intl.DateTimeFormatOptions): string {
  return new Intl.DateTimeFormat(locale, { ...options, timeZone: 'UTC' }).format(new Date(toMs(day)));
}

/** Giorno UTC in forma estesa con l'anno nella lingua data (`18 dicembre 2026`). */
export function formatDayLong(day: Day, locale: string): string {
  return formatUtcDay(day, locale, { day: 'numeric', month: 'long', year: 'numeric' });
}

/** I lunedì delle settimane (lunedì-domenica) che l'intervallo tocca, anche solo in parte. */
export function weekStarts(range: DayRange): Day[] {
  const result: Day[] = [];
  for (let start = weekStart(range.from); start <= range.to; start = addDays(start, 7)) result.push(start);
  return result;
}
