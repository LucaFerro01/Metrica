import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useCallback } from 'react';
import { analyticsKeys, fetchStatus } from './analyticsApi';

/** Ogni quanti millisecondi si rilegge lo stato finché c'è un ricalcolo in corso. */
export const STATUS_POLL_MS = 4000;

/**
 * Stato del ricalcolo in background (`GET /status`): finché è `recomputing` si rilegge a intervalli. Non ha nessun dato personale:
 * solo lo stato, il numero di lavori aperti e la versione dell'algoritmo. Un errore non è un errore della pagina (il banner
 * semplicemente non compare) e non si ritenta da sé.
 */
export function useAnalyticsStatus() {
  return useQuery({
    queryKey: analyticsKeys.status(),
    queryFn: ({ signal }) => fetchStatus(signal),
    retry: false,
    refetchInterval: (query) => (query.state.data?.state === 'recomputing' ? STATUS_POLL_MS : false),
  });
}

/**
 * Dopo una modifica: rilegge lo stato (la modifica può aver creato un ricalcolo, il banner «dati in aggiornamento» compare subito)
 * e i dati indicati. Si usa nella UI al posto di aggiornare a mano la cache: il servizio è l'unica fonte di verità.
 */
export function useRefreshAfterChange() {
  const queryClient = useQueryClient();
  return useCallback(
    (...keys: readonly (readonly unknown[])[]) => {
      for (const queryKey of keys) void queryClient.invalidateQueries({ queryKey });
      void queryClient.invalidateQueries({ queryKey: analyticsKeys.status() });
    },
    [queryClient],
  );
}
