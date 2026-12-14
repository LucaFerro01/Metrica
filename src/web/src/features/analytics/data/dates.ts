// Date «di calendario» (`yyyy-MM-dd`, giorno UTC come nel servizio): confronti e aritmetica su stringhe ISO, senza fuso del
// browser. Il servizio ragiona in giorni UTC (la settimana, il «giorno» di un valore del profilo): il web fa lo stesso.

const ISO_DATE = /^(\d{4})-(\d{2})-(\d{2})$/;

/** `true` se il testo è una data `yyyy-MM-dd` con cifre fisse e giorno esistente (niente ora, niente forme brevi). */
export function isIsoDate(text: string): boolean {
  const match = ISO_DATE.exec(text);
  if (!match) return false;
  const [year, month, day] = [Number(match[1]), Number(match[2]), Number(match[3])];
  const date = new Date(Date.UTC(year, month - 1, day));
  return date.getUTCFullYear() === year && date.getUTCMonth() === month - 1 && date.getUTCDate() === day;
}

function toIso(date: Date): string {
  return date.toISOString().slice(0, 10);
}

/** Il giorno UTC di `now` (oggi per il servizio). */
export function todayIso(now: Date = new Date()): string {
  return toIso(now);
}

/** Somma `days` giorni a una data ISO valida. */
export function addDaysIso(iso: string, days: number): string {
  const [year, month, day] = iso.split('-').map(Number) as [number, number, number];
  return toIso(new Date(Date.UTC(year, month - 1, day + days)));
}

/** Somma `years` anni a una data ISO valida; il 29 febbraio in un anno non bisestile diventa il 28 (come `DateOnly.AddYears`). */
export function addYearsIso(iso: string, years: number): string {
  const [year, month, day] = iso.split('-').map(Number) as [number, number, number];
  const target = year + years;
  const leap = (target % 4 === 0 && target % 100 !== 0) || target % 400 === 0;
  const safeDay = month === 2 && day === 29 && !leap ? 28 : day;
  return toIso(new Date(Date.UTC(target, month - 1, safeDay)));
}

/** Data ISO nel formato della lingua (es. «5 gen 2026»), senza spostamenti di fuso: è già un giorno di calendario. */
export function formatIsoDate(iso: string | null | undefined, locale: string): string | null {
  if (typeof iso !== 'string' || !isIsoDate(iso)) return null;
  const [year, month, day] = iso.split('-').map(Number) as [number, number, number];
  return new Intl.DateTimeFormat(locale, { dateStyle: 'medium', timeZone: 'UTC' }).format(
    new Date(Date.UTC(year, month - 1, day)),
  );
}
