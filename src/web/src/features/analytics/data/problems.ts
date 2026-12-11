// Errori di `analytics` (`ProblemDetails` con `type` `urn:metrica:problem:<codice>`; per i dati non validi `validation-failed` con
// un errore per campo `{ field, type }`). Del server si usa SOLO il codice del `type`: `title` e `detail` non si leggono né si
// mostrano mai, e non si riporta mai il valore inviato (le pagine hanno testi propri, tradotti).

export const PROBLEM_CODES = [
  'validation-failed',
  'invalid-body',
  'invalid-query',
  'invalid-range',
  'range-too-large',
  'invalid-constant',
  'profile-value-not-found',
  'proposal-not-found',
  'proposal-not-pending',
  'proposal-value-invalid',
  'profile-value-limit',
  'hr-rest-not-below-hr-max',
  'invalid-input',
  'internal-error',
] as const;

export type ProblemCode = (typeof PROBLEM_CODES)[number];

/** Codici degli errori per campo (stesso prefisso `urn:metrica:problem:`). */
export const FIELD_CODES = [
  'required',
  'invalid-type',
  'invalid-format',
  'not-finite',
  'out-of-range',
  'unknown-kind',
  'unknown-value',
  'unknown-field',
  'unknown-metric',
  'invalid-count',
  'not-monotonic',
  'hr-rest-not-below-hr-max',
] as const;

export type FieldCode = (typeof FIELD_CODES)[number];

/** Campi del corpo delle richieste per cui il servizio segnala un errore. */
export const FIELD_NAMES = ['kind', 'validFrom', 'value', 'limits', 'ctlDays', 'atlDays', 'metric', 'body'] as const;

export type FieldName = (typeof FIELD_NAMES)[number];

/** Un errore per campo; `code` è `undefined` se il codice è nuovo (si mostra il testo generico). */
export interface FieldProblem {
  field: FieldName | undefined;
  code: FieldCode | undefined;
}

const TYPE_PREFIX = 'urn:metrica:problem:';

function codeOfType(type: unknown): string | undefined {
  return typeof type === 'string' && type.startsWith(TYPE_PREFIX) ? type.slice(TYPE_PREFIX.length) : undefined;
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

/** Codice noto del `type` di un corpo di errore; `undefined` se il corpo non è un problema di Metrica o il codice è nuovo. */
export function problemCode(body: unknown): ProblemCode | undefined {
  if (!isRecord(body)) return undefined;
  const code = codeOfType(body.type);
  return PROBLEM_CODES.find((known) => known === code);
}

/** Errori per campo di un `validation-failed` (vuoto per ogni altro corpo). */
export function fieldProblems(body: unknown): FieldProblem[] {
  if (!isRecord(body) || !Array.isArray(body.errors)) return [];
  return body.errors.filter(isRecord).map((error) => {
    const code = codeOfType(error.type);
    return {
      field: FIELD_NAMES.find((known) => known === error.field),
      code: FIELD_CODES.find((known) => known === code),
    };
  });
}
