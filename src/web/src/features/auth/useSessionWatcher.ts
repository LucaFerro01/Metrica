import { useQueryClient } from '@tanstack/react-query';
import { useRouter } from '@tanstack/react-router';
import { useEffect, useRef } from 'react';
import { onUnauthorized } from '@/shared/api/sessionEvents';
import { leaveSession } from './leaveSession';
import { sanitizeNext } from './next';
import { useSession } from './useSession';

/**
 * Da montare nel guscio delle pagine protette. Se la sessione smette di valere a metà (un 401 di `/api/activities`
 * o `/api/ingestion`, o la sessione che risulta `null` al rinnovo) riporta a `/accedi?next=<pagina corrente>` e svuota
 * la cache. Il 401 degli endpoint di `identity` non passa di qui (vedi `shared/api/client.ts`).
 */
export function useSessionWatcher(): void {
  const router = useRouter();
  const queryClient = useQueryClient();
  const { data } = useSession();
  const leaving = useRef(false);

  useEffect(() => {
    const lost = () => {
      if (leaving.current) return;
      leaving.current = true;
      void leaveSession(router, queryClient, { next: sanitizeNext(router.state.location.href) });
    };
    const stop = onUnauthorized(lost);
    if (data === null) lost();
    return stop;
  }, [data, router, queryClient]);
}
