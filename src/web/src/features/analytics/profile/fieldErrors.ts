import type { FieldProblem } from '../data/problems';
import type { ValidFromErrorCode, ValueErrorCode } from '../data/profileRules';

// Dagli errori per campo del servizio (`{ field, type }`) ai codici che il modulo sa mostrare. Il testo viene sempre dalle
// traduzioni: del server non si usa altro che il codice.

export type ValueFieldError = ValueErrorCode | 'restNotBelowMax' | 'unknown';
export type ValidFromFieldError = ValidFromErrorCode | 'unknown';

export interface MappedErrors {
  value?: ValueFieldError;
  validFrom?: ValidFromFieldError;
  /** `true` se c'è un errore del servizio su un campo che il modulo non mostra (`kind`, `body`, codice nuovo): testo generico. */
  other: boolean;
}

/** Mappa gli errori di `PUT /profile/values`. */
export function mapValueProblems(fields: readonly FieldProblem[]): MappedErrors {
  const mapped: MappedErrors = { other: false };
  for (const { field, code } of fields) {
    if (field === 'value') {
      mapped.value ??=
        code === 'required'
          ? 'required'
          : code === 'invalid-type' || code === 'invalid-format' || code === 'not-finite'
            ? 'invalid'
            : code === 'out-of-range'
              ? 'outOfRange'
              : code === 'unknown-value'
                ? 'unknownValue'
                : code === 'hr-rest-not-below-hr-max'
                  ? 'restNotBelowMax'
                  : 'unknown';
    } else if (field === 'validFrom') {
      mapped.validFrom ??=
        code === 'required' ? 'required' : code === 'invalid-type' || code === 'invalid-format' ? 'invalid' : code === 'out-of-range' ? 'outOfRange' : 'unknown';
    } else {
      mapped.other = true;
    }
  }
  return mapped;
}
