import type { TFunction } from 'i18next';
import type { Failure } from '../data/trainingPlanApi';

// Dai codici dell'errore ai testi tradotti del calendario. Del server si usa solo il codice del `type`: mai `title`, `detail` o il
// valore inviato. 400 (`invalid-if-match`, corpo non valido) e 428 non sono errori dell'utente ma difetti dell'app: ricevono il testo
// generico, come ogni codice sconosciuto.

/** Vero per un `409 version-conflict`: la voce è cambiata altrove e la pagina deve ricaricarsi. */
export const isConflict = (failure: Failure): boolean => failure.kind === 'problem' && failure.status === 409 && failure.code === 'version-conflict';

/** Vero per un 404 `entry-not-found`: la voce non c'è più (cancellata altrove). */
export const isEntryGone = (failure: Failure): boolean => failure.kind === 'problem' && failure.status === 404 && failure.code === 'entry-not-found';

/** Vero se l'esito si cura ricaricando il calendario (conflitto o voce sparita). */
export const needsReload = (failure: Failure): boolean => isConflict(failure) || isEntryGone(failure);

export function calendarFailureText(t: TFunction, failure: Failure): string {
  if (failure.kind === 'network') return t('trainingPlan.calendar.errors.network');
  if (failure.status >= 500) return t('trainingPlan.calendar.errors.server');
  switch (failure.code) {
    case 'version-conflict':
      return t('trainingPlan.calendar.errors.conflict');
    case 'entry-not-found':
      return t('trainingPlan.calendar.errors.notFound');
    case 'template-not-found':
      return t('trainingPlan.calendar.errors.templateNotFound');
    case 'limit-exceeded':
      return t('trainingPlan.calendar.errors.entryLimit');
    default:
      return t('trainingPlan.calendar.errors.unexpected');
  }
}
