// Conversioni di unità per l'aiuto all'inserimento. Il profilo e le zone viaggiano nelle unità del servizio (ritmo di soglia e CSS
// in m/s nel profilo; limiti delle zone di ritmo in secondi per km o per 100 m): il web mostra anche la forma leggibile
// (min/km, min/100 m) senza cambiare l'API.

/** Metri della distanza di riferimento del ritmo leggibile: min/km in corsa, min/100 m a nuoto. */
export const PACE_DISTANCE_METERS = { run: 1000, swim: 100 } as const;

/** Secondi per distanza da una velocità in m/s; `null` se la velocità non è un numero positivo finito. */
export function speedToPaceSeconds(metersPerSecond: number, distanceMeters: number): number | null {
  if (!Number.isFinite(metersPerSecond) || metersPerSecond <= 0) return null;
  return distanceMeters / metersPerSecond;
}

/** Secondi come `m:ss` (arrotondati al secondo, con il riporto: 59,6 s sono 1:00). `null` se non è un numero finito e positivo. */
export function formatPace(seconds: number | null | undefined): string | null {
  if (typeof seconds !== 'number' || !Number.isFinite(seconds) || seconds < 0) return null;
  const total = Math.round(seconds);
  return `${Math.floor(total / 60)}:${String(total % 60).padStart(2, '0')}`;
}

/** Un ritmo scritto come `m:ss` oppure come secondi (anche con la virgola) → secondi; `null` se non è valido. */
export function parsePace(text: string): number | null {
  const trimmed = text.trim();
  const clock = /^(\d{1,3}):([0-5]\d)(?:[.,](\d{1,3}))?$/.exec(trimmed);
  if (clock) {
    const fraction = clock[3] ? Number(`0.${clock[3]}`) : 0;
    return Number(clock[1]) * 60 + Number(clock[2]) + fraction;
  }
  if (/^\d+(?:[.,]\d+)?$/.test(trimmed)) return Number(trimmed.replace(',', '.'));
  return null;
}
