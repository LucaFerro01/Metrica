/** Fonti di un'attività: sono anche i valori ammessi del filtro `source` dell'API (minuscoli). */
export const SOURCES = ['file', 'strava'] as const;
export type Source = (typeof SOURCES)[number];

export function isSource(value: unknown): value is Source {
  return typeof value === 'string' && (SOURCES as readonly string[]).includes(value);
}
