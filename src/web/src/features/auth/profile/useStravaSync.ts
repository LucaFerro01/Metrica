import { useQuery } from '@tanstack/react-query';
import { fetchSync, SyncRequestError } from '../stravaSyncApi';

export const syncQueryKey = ['ingestion', 'strava-sync'] as const;

/** Ogni quanto si rilegge lo stato mentre la sincronizzazione è in corso, e quando è in pausa per i limiti di Strava. */
export const POLL_RUNNING_MS = 5_000;
export const POLL_PAUSED_MS = 30_000;

/**
 * Stato di sincronizzazione (`GET /strava/sync`). Si legge solo se `enabled` (Strava collegato e attivo). Mentre lo stato
 * è `running` si rilegge ogni 5 s (30 s se in pausa per i limiti); negli altri stati non c'è polling. Il polling si
 * ferma da solo quando il componente si smonta (nessun timer fuori dalla query) e TanStack Query lo sospende a
 * scheda nascosta. Nessun nuovo tentativo automatico: l'errore si vede e c'è «Riprova».
 */
export function useStravaSync(enabled: boolean) {
  return useQuery({
    queryKey: syncQueryKey,
    queryFn: async ({ signal }) => {
      const result = await fetchSync(signal);
      if (!result.ok) throw new SyncRequestError(result.failure);
      return result.data;
    },
    enabled,
    retry: false,
    refetchInterval: (query) => {
      const data = query.state.data;
      if (data?.status !== 'running') return false;
      return data.pausedUntil ? POLL_PAUSED_MS : POLL_RUNNING_MS;
    },
  });
}
