import { queryOptions } from '@tanstack/react-query';
import { fetchSession } from './authApi';

/** Chiave della sessione nella cache delle query (la guardia e `useSession` la condividono). */
export const sessionQueryKey = ['session'] as const;

const SESSION_STALE_MS = 60_000;

/**
 * Sessione del gateway. Resta fresca un minuto (la guardia e il guscio non la richiedono due volte di fila); un
 * «non autenticato» (`null`) non si tiene fresco mai. Nessun nuovo tentativo: un 401 è una risposta, non un guasto.
 */
export const sessionQueryOptions = queryOptions({
  queryKey: sessionQueryKey,
  queryFn: () => fetchSession(),
  staleTime: (query) => (query.state.data ? SESSION_STALE_MS : 0),
  retry: false,
});
