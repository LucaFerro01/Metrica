import type { TFunction } from 'i18next';
import { MANUAL_WINDOW_DAYS } from '../data/matchRules';
import type { Failure } from '../data/trainingPlanApi';

// Dai codici dell'errore ai testi tradotti dell'abbinamento. Del server si usa solo il codice del `type` (e il `reason` del 422, se noto):
// mai `title`, `detail` o il valore inviato. 400 (`invalid-if-match`, corpo non valido) e 428 non sono errori dell'utente ma difetti dell'app:
// ricevono il testo generico, come ogni codice sconosciuto.

const isProblem = (failure: Failure, status: number, code: string): boolean => failure.kind === 'problem' && failure.status === status && failure.code === code;

/**
 * Vero se l'esito si cura ricaricando i dati: versione superata (409), voce o attività sparite (404), nessun abbinamento da sciogliere (409).
 * Le scelte non salvate si scartano, e il testo lo dice.
 */
export const needsReload = (failure: Failure): boolean =>
  isProblem(failure, 409, 'version-conflict') ||
  isProblem(failure, 404, 'entry-not-found') ||
  isProblem(failure, 404, 'activity-not-found') ||
  isProblem(failure, 409, 'no-active-match');

export function matchFailureText(t: TFunction, failure: Failure): string {
  if (failure.kind === 'network') return t('trainingPlan.match.errors.network');
  if (failure.status >= 500) return t('trainingPlan.match.errors.server');
  if (isProblem(failure, 409, 'version-conflict')) return t('trainingPlan.match.errors.conflict');
  if (isProblem(failure, 404, 'entry-not-found')) return t('trainingPlan.match.errors.entryGone');
  if (isProblem(failure, 404, 'activity-not-found')) return t('trainingPlan.match.errors.activityGone');
  if (isProblem(failure, 409, 'no-active-match')) return t('trainingPlan.match.errors.noActiveMatch');
  if (failure.status === 422 && failure.code === 'activity-not-candidate' && failure.reason) return t(`trainingPlan.match.errors.notCandidate.${failure.reason}`, { days: MANUAL_WINDOW_DAYS });
  return t('trainingPlan.match.errors.unexpected');
}
