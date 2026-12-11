import type { UseQueryResult } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import { cn } from '@/shared/ui';
import { LoadingStatus } from './LoadingStatus';
import { RequestError } from './RequestError';

interface QueryBodyProps<T> {
  query: UseQueryResult<T>;
  /** Testo del caricamento, già tradotto. */
  loadingLabel: string;
  scope?: 'range' | 'compare';
  children: (data: T) => ReactNode;
}

/**
 * Corpo di una sezione di lettura: caricamento (`role="status"`), errore con «Riprova» (testo da codice) oppure i dati. Cambiando
 * l'intervallo restano i dati precedenti, attenuati e con `aria-busy`, finché arrivano i nuovi: la pagina non salta. Ogni sezione ha
 * la propria query, quindi un errore qui non tocca le altre.
 */
export function QueryBody<T>({ query, loadingLabel, scope, children }: QueryBodyProps<T>) {
  if (query.data !== undefined) {
    const stale = query.isPlaceholderData;
    return (
      <div aria-busy={stale} className={cn('min-w-0 transition-opacity', stale && 'opacity-60')}>
        {children(query.data)}
      </div>
    );
  }
  if (query.isError) return <RequestError error={query.error} onRetry={() => void query.refetch()} retrying={query.isFetching} scope={scope} />;
  return <LoadingStatus label={loadingLabel} />;
}
