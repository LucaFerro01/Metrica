import type { Middleware } from 'openapi-fetch';

// Protezione CSRF (DEC-011, REQ-021): il gateway rifiuta con 403 ogni richiesta verso `/api/*` con un metodo
// non sicuro (diverso da GET, HEAD e OPTIONS) che non porti questa intestazione. Un sito terzo non può impostarla
// da un form e non può superare il preflight CORS (il gateway non lo approva).

export const CSRF_HEADER = 'X-Metrica-Csrf';
export const CSRF_VALUE = '1';

const SAFE_METHODS = new Set(['GET', 'HEAD', 'OPTIONS']);

export function isSafeMethod(method: string): boolean {
  return SAFE_METHODS.has(method.toUpperCase());
}

/** Middleware di openapi-fetch: aggiunge l'intestazione a ogni richiesta con metodo non sicuro. */
export const csrfMiddleware: Middleware = {
  onRequest({ request }) {
    if (!isSafeMethod(request.method)) request.headers.set(CSRF_HEADER, CSRF_VALUE);
    return request;
  },
};
