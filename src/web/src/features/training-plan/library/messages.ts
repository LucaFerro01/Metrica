import type { TFunction } from 'i18next';
import type { FieldProblem } from '../data/problems';
import type { Failure } from '../data/trainingPlanApi';
import type { ErrorIndex } from './editorContext';

// Dai codici dell'errore ai testi tradotti. Del server si usa solo il codice del `type`: mai `title`, `detail` o il valore inviato.

const FIELD_CODES = [
  'required',
  'invalid-type',
  'invalid-format',
  'out-of-range',
  'incompatible-unit',
  'nesting-too-deep',
  'too-many-steps',
  'min-greater-than-max',
  'not-finite',
  'sport-mismatch',
  'unknown-value',
  'unknown-field',
  'exclusive-fields',
] as const;

/** Testo di un errore di campo: uno dei codici noti, altrimenti un testo generico (un codice nuovo del server non rompe nulla). */
export function fieldErrorText(t: TFunction, code: string | undefined): string {
  const known = FIELD_CODES.find((candidate) => candidate === code);
  return t(known ? `trainingPlan.library.fieldErrors.${known}` : 'trainingPlan.library.fieldErrors.other');
}

/** Indice campo → testo (il primo errore di ogni campo). */
export function indexFieldErrors(t: TFunction, fields: readonly FieldProblem[]): ErrorIndex {
  const index = new Map<string, string>();
  for (const { field, code } of fields) if (!index.has(field)) index.set(field, fieldErrorText(t, code));
  return index;
}

/** Campi che l'editor mostra accanto a un controllo; gli altri (`body`, `document.schemaVersion`, …) sono un difetto interno. */
export const isShownField = (field: string): boolean => /^(name|description|sport|document\.(nodes|segments)\b.*)$/.test(field);

export type FailureScope = 'load' | 'save' | 'export' | 'plan';

/**
 * Testo di un esito negativo fuori dai campi: rete, servizio, non trovato, limiti. I 400 e 428 non sono per l'utente (un difetto
 * dell'app, non un suo errore): ricevono il testo generico, come ogni codice sconosciuto.
 */
export function failureText(t: TFunction, failure: Failure, scope: FailureScope): string {
  if (failure.kind === 'network') return t('trainingPlan.library.errors.network');
  if (failure.status >= 500) return t('trainingPlan.library.errors.server');
  switch (failure.code) {
    case 'template-not-found':
      return t('trainingPlan.library.errors.templateNotFound');
    case 'limit-exceeded':
      return t(scope === 'plan' ? 'trainingPlan.library.errors.entryLimit' : 'trainingPlan.library.errors.templateLimit');
    case 'too-many-steps':
      return t('trainingPlan.library.errors.tooManySteps');
    default:
      return t('trainingPlan.library.errors.unexpected');
  }
}
