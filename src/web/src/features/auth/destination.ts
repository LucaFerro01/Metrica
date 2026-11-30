import { assignLocation } from '@/shared/lib/navigation';
import { sanitizeNext } from './next';
import { bffLoginPath, safeIdentityReturnUrl } from './returnUrl';

/**
 * Dove va il browser dopo un accesso o una registrazione riusciti (navigazione a pagina intera, REQ-023):
 * - con un `returnUrl` di identity valido (punto di autorizzazione OIDC), lì: il flusso del gateway riprende;
 * - altrimenti dal login del gateway (`/api/bff/login?next=`), che apre la sessione e poi porta a `next`.
 * Entrambi i valori si rivalidano qui (la rotta li ha già filtrati): niente reindirizzamenti aperti.
 */
export function afterSignInUrl({ returnUrl, next }: { returnUrl?: string; next?: string }): string {
  return safeIdentityReturnUrl(returnUrl) ?? bffLoginPath(sanitizeNext(next));
}

export function goAfterSignIn(target: { returnUrl?: string; next?: string }): void {
  assignLocation(afterSignInUrl(target));
}
