import type { CalendarEntryItem } from '../data/trainingPlanApi';

// Stato di una voce del calendario da `state` e `matchState` del servizio (REQ-034). Un abbinamento sciolto lascia la voce
// pianificata o non svolta ma lo dice, con il motivo; il multisport non è mai abbinabile (REQ-027). Un valore nuovo del servizio non
// rompe nulla: ricade su «pianificato».

export type PrimaryStatus = 'planned' | 'missed' | 'matchedAutomatic' | 'matchedManual' | 'notMatchable';

export interface EntryStatus {
  primary: PrimaryStatus;
  /** Presente solo con un abbinamento sciolto: il motivo del servizio (o `null` se non lo ha detto). */
  dissolved?: { reason: string | null };
}

export function entryStatus(entry: Pick<CalendarEntryItem, 'state' | 'matchState' | 'dissolvedReason'>): EntryStatus {
  const dissolved = entry.matchState === 'dissolved' ? { reason: entry.dissolvedReason } : undefined;
  let primary: PrimaryStatus = 'planned';
  if (entry.matchState === 'automatic') primary = 'matchedAutomatic';
  else if (entry.matchState === 'manual') primary = 'matchedManual';
  else if (entry.matchState === 'notMatchable' || entry.state === 'notMatchable') primary = 'notMatchable';
  else if (entry.state === 'missed') primary = 'missed';
  return dissolved ? { primary, dissolved } : { primary };
}

const KNOWN_DISSOLVED_REASONS = ['athlete-dissolved', 'manual-replaced', 'activity-reassigned', 'entry-moved', 'sport-changed', 'activity-removed', 'reevaluated'] as const;

/** Chiave del testo di un motivo di scioglimento; un motivo nuovo o assente ha il testo generico (`other`). */
export function dissolvedReasonKey(code: string | null | undefined): (typeof KNOWN_DISSOLVED_REASONS)[number] | 'other' {
  return KNOWN_DISSOLVED_REASONS.find((known) => known === code) ?? 'other';
}

/** Rapporto svolto/pianificato come percentuale intera (senza tetto: oltre il 100% è un dato); assente o non valido: `null`. */
export function ratioPercent(ratio: number | null | undefined, locale: string): string | null {
  if (typeof ratio !== 'number' || !Number.isFinite(ratio) || ratio < 0) return null;
  return new Intl.NumberFormat(locale, { style: 'percent', maximumFractionDigits: 0 }).format(ratio);
}
