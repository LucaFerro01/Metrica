import { useQueryClient } from '@tanstack/react-query';
import { useRouter } from '@tanstack/react-router';
import { useCallback, useRef } from 'react';
import { leaveSession } from './leaveSession';
import { sanitizeNext } from './next';
import { isUnauthenticated, type IdentityFailure } from './problem';

/**
 * Gestione, nelle pagine che chiamano `identity`, del 401 `unauthenticated` (cookie `metrica.identity` scaduto mentre la
 * sessione del gateway è ancora valida): porta a `/accedi?next=<pagina corrente>` e svuota la cache. Restituisce una
 * funzione che dice se `failure` era quel caso (e quindi è già gestito).
 */
export function useUnauthenticated() {
  const router = useRouter();
  const queryClient = useQueryClient();
  const leaving = useRef(false);
  return useCallback(
    (failure: IdentityFailure | undefined): boolean => {
      if (!isUnauthenticated(failure)) return false;
      if (!leaving.current) {
        leaving.current = true;
        void leaveSession(router, queryClient, { next: sanitizeNext(router.state.location.href) });
      }
      return true;
    },
    [router, queryClient],
  );
}
