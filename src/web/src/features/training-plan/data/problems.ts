// Errori di `training-plan` (`ProblemDetails` con `type` `urn:metrica:problem:<codice>`; per i dati non validi `validation-failed` con
// un errore per campo `{ field, type }`). Del server si usa SOLO il codice del `type`: `title` e `detail` non si leggono né si
// mostrano mai, e non si riporta mai il valore inviato (le pagine hanno testi propri, tradotti).

/** Codici dei problemi che le pagine sanno tradurre. Un codice nuovo del server non è un errore: diventa `undefined` (testo generico). */
export const PROBLEM_CODES = [
  'validation-failed',
  'invalid-body',
  'invalid-query',
  'invalid-range',
  'range-too-large',
  'invalid-if-match',
  'precondition-required',
  'version-conflict',
  'limit-exceeded',
  'template-not-found',
  'entry-not-found',
  'plan-not-found',
  'plan-not-applied',
  'activity-not-found',
  'activity-not-candidate',
  'no-active-match',
  'too-many-steps',
  'segment-required',
  'invalid-segment',
  'segment-not-applicable',
  'stored-document-invalid',
  'unsupported-media-type',
  'payload-too-large',
  'internal-error',
] as const;

export type ProblemCode = (typeof PROBLEM_CODES)[number];

/** Motivi (campo `reason`) del 422 `activity-not-candidate`: l'attività non si abbina a mano a quell'allenamento (DEC-020). */
export const NOT_CANDIDATE_REASONS = ['sport-mismatch', 'outside-window', 'multisport'] as const;

export type NotCandidateReason = (typeof NOT_CANDIDATE_REASONS)[number];

/**
 * Errore su un campo: `field` è il percorso del campo nel corpo (`name`, `document.steps[0].duration`, …; la UI lo associa al
 * controllo) e `code` il codice del `type` (`required`, `out-of-range`, `sport-mismatch`, …; quelli del documento vengono dal servizio
 * e sono molti, quindi la UI traduce i noti e usa un testo generico per gli altri). Mai il valore inviato.
 */
export interface FieldProblem {
  field: string;
  code: string | undefined;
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

/** Motivo noto di un `activity-not-candidate` (campo `reason` del corpo); un valore nuovo o di altro tipo è `undefined` (testo generico). */
export function problemReason(body: unknown): NotCandidateReason | undefined {
  if (!isRecord(body)) return undefined;
  return NOT_CANDIDATE_REASONS.find((known) => known === body.reason);
}

/** Errori per campo di un `validation-failed` (vuoto per ogni altro corpo). */
export function fieldProblems(body: unknown): FieldProblem[] {
  if (!isRecord(body) || !Array.isArray(body.errors)) return [];
  return body.errors
    .filter(isRecord)
    .filter((error) => typeof error.field === 'string')
    .map((error) => ({ field: error.field as string, code: codeOfType(error.type) }));
}
