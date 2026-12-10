import { useQueryClient } from '@tanstack/react-query';
import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { analyticsKeys } from '../data/analyticsApi';
import { useAnalyticsStatus } from '../data/useAnalyticsStatus';
import { RecomputingContext, type RecomputingValue } from './recomputingContext';

/**
 * Tiene lo stato «dati in aggiornamento» della pagina: da `GET /status` e dai segnali delle sezioni. Quando il ricalcolo finisce
 * (da `recomputing` a `idle`) rilegge i dati di analytics: i risultati sono cambiati.
 */
export function RecomputingProvider({ children }: { children: ReactNode }) {
  const queryClient = useQueryClient();
  const status = useAnalyticsStatus();
  const [reported, setReported] = useState<ReadonlySet<string>>(() => new Set());

  const report = useCallback((source: string, recomputing: boolean) => {
    setReported((current) => {
      if (current.has(source) === recomputing) return current;
      const next = new Set(current);
      if (recomputing) next.add(source);
      else next.delete(source);
      return next;
    });
  }, []);

  const serverState = status.data?.state;
  const previous = useRef(serverState);
  useEffect(() => {
    if (previous.current === 'recomputing' && serverState === 'idle') {
      void queryClient.invalidateQueries({
        queryKey: analyticsKeys.all,
        predicate: (query) => query.queryKey[1] !== 'status',
      });
    }
    previous.current = serverState;
  }, [queryClient, serverState]);

  const value = useMemo<RecomputingValue>(
    () => ({ recomputing: serverState === 'recomputing' || reported.size > 0, report }),
    [serverState, reported, report],
  );
  return <RecomputingContext value={value}>{children}</RecomputingContext>;
}
