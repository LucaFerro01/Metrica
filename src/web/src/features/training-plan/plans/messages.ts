import type { TFunction } from 'i18next';
import type { FieldProblem } from '../data/problems';
import type { Failure } from '../data/trainingPlanApi';

// Dai codici dell'errore ai testi tradotti dei piani. Del server si usa solo il codice del `type`: mai `title`, `detail` o il valore inviato.

const BASE = 'trainingPlan.plans';

const FIELD_CODES = [
  'required',
  'invalid-type',
  'invalid-format',
  'out-of-range',
  'not-finite',
  'sport-mismatch',
  'template-not-found',
  'unknown-value',
  'unknown-field',
  'exclusive-fields',
  'invalid-document',
  'phase-order',
  'taper-not-at-race',
  'gap',
  'overlap',
] as const;

/** Errori di coerenza della struttura: si dicono in parole in un avviso, oltre che sul campo. */
export const COHERENCE_CODES = ['phase-order', 'taper-not-at-race', 'gap', 'overlap'] as const;
export type CoherenceCode = (typeof COHERENCE_CODES)[number];
export const isCoherenceCode = (code: string | undefined): code is CoherenceCode => COHERENCE_CODES.some((known) => known === code);

/** Testo di un errore di campo: uno dei codici noti, altrimenti un testo generico (un codice nuovo del server non rompe nulla). */
export function fieldErrorText(t: TFunction, code: string | undefined): string {
  const known = FIELD_CODES.find((candidate) => candidate === code);
  return t(`${BASE}.fieldErrors.${known ?? 'other'}`);
}

export type ErrorIndex = ReadonlyMap<string, string>;

/** Indice campo → testo (il primo errore di ogni campo). */
export function indexFieldErrors(t: TFunction, fields: readonly FieldProblem[]): ErrorIndex {
  const index = new Map<string, string>();
  for (const { field, code } of fields) if (!index.has(field)) index.set(field, fieldErrorText(t, code));
  return index;
}

/** Percorsi che l'editor mostra accanto a un controllo; gli altri (`body`, `document.schemaVersion`, …) sono un difetto interno. */
const SHOWN_FIELD =
  /^(name|sport|document\.(sport|goal\.(name|date|raceType)|mesocycles\[\d+\](\.(phase|name|taperDays|taperReductionPercent|startWeek)|\.microcycles\[\d+\](\.(targetTss|targetHours|isRecovery)|\.workouts\[\d+\](\.(dayIndex|templateId|sport))?)?)?))$/;
export const isShownField = (field: string): boolean => SHOWN_FIELD.test(field);

export type FailureScope = 'load' | 'save' | 'delete' | 'apply' | 'draft';

/**
 * Testo di un esito negativo fuori dai campi: rete, servizio, non trovato, limiti. I 400 e 428 non sono per l'utente (un difetto
 * dell'app, non un suo errore): ricevono il testo generico, come ogni codice sconosciuto.
 */
export function failureText(t: TFunction, failure: Failure, scope: FailureScope): string {
  if (failure.kind === 'network') return t(`${BASE}.errors.network`);
  if (failure.status >= 500) return t(`${BASE}.errors.server`);
  if (scope === 'apply' && failure.code === 'validation-failed') return t(`${BASE}.errors.applyInvalid`);
  switch (failure.code) {
    case 'plan-not-found':
      return t(`${BASE}.errors.notFound`);
    case 'limit-exceeded':
      return t(scope === 'apply' ? `${BASE}.errors.entryLimit` : `${BASE}.errors.planLimit`);
    default:
      return t(`${BASE}.errors.unexpected`);
  }
}

export const isVersionConflict = (failure: Failure): boolean => failure.kind === 'problem' && failure.status === 409 && failure.code === 'version-conflict';
