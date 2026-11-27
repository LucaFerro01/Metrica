import type { QueryClient } from '@tanstack/react-query';
import type { useRouter } from '@tanstack/react-router';
import { notifySessionEnded } from '@/shared/api/sessionEvents';
import type { LoginSearch } from './loginSearch';

type Router = ReturnType<typeof useRouter>;

/**
 * Chiude la vista dell'utente: va alla pagina di accesso e solo DOPO svuota la cache delle query e gli store
 * per utente (REQ-023: nessun dato dell'utente precedente). L'ordine conta: svuotare mentre la pagina è ancora
 * montata farebbe rifare le richieste ai suoi osservatori.
 */
export async function leaveSession(router: Router, queryClient: QueryClient, search: LoginSearch): Promise<void> {
  await router.navigate({ to: '/accedi', search, replace: true });
  queryClient.clear();
  notifySessionEnded();
}
