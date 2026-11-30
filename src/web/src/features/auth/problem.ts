// Errori di `identity` (`ProblemDetails` con `type` `urn:metrica:problem:<codice>`). Del server si usa SOLO il codice del
// `type`: il `title` e il `detail` non si leggono né si mostrano mai (le pagine hanno testi propri, tradotti).

export const PROBLEM_CODES = [
  'invalid-email',
  'invalid-display-name',
  'weak-password',
  'invalid-credentials',
  'current-password-wrong',
  'invalid-return-url',
  'malformed-request',
  'unauthenticated',
  'strava-unavailable',
  'email-in-use',
  'already-has-password',
  'strava-already-linked',
  'strava-last-login',
  'rate-limited',
] as const;

export type ProblemCode = (typeof PROBLEM_CODES)[number];

const TYPE_PREFIX = 'urn:metrica:problem:';

/** Codice noto del `type` di un corpo di errore; `undefined` se il corpo non è un problema di Metrica o il codice è nuovo. */
export function problemCode(body: unknown): ProblemCode | undefined {
  if (typeof body !== 'object' || body === null) return undefined;
  const type = (body as Record<string, unknown>).type;
  if (typeof type !== 'string' || !type.startsWith(TYPE_PREFIX)) return undefined;
  const code = type.slice(TYPE_PREFIX.length);
  return PROBLEM_CODES.find((known) => known === code);
}

/** Esito negativo di una chiamata a `identity`: rete, oppure una risposta con stato HTTP e (forse) un codice noto. */
export type IdentityFailure = { kind: 'network' } | { kind: 'problem'; status: number; code: ProblemCode | undefined };

export type IdentityResult<T> = { ok: true; data: T } | { ok: false; failure: IdentityFailure };

/** Errore da usare dentro le query di TanStack Query (che si aspettano un'eccezione). */
export class IdentityRequestError extends Error {
  readonly failure: IdentityFailure;
  constructor(failure: IdentityFailure) {
    super('identity-request-failed');
    this.name = 'IdentityRequestError';
    this.failure = failure;
  }
}

export function isUnauthenticated(failure: IdentityFailure | undefined): boolean {
  return failure?.kind === 'problem' && failure.code === 'unauthenticated';
}

export function failureCode(failure: IdentityFailure): ProblemCode | undefined {
  return failure.kind === 'problem' ? failure.code : undefined;
}
