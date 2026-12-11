import { useQuery } from '@tanstack/react-query';
import { useId } from 'react';
import { useTranslation } from 'react-i18next';
import { analyticsKeys, AnalyticsRequestError, fetchActivityMetrics, type ActivityMetrics } from '../data/analyticsApi';
import { Explanation } from '../display/Explanation';
import { LoadingStatus } from '../display/LoadingStatus';
import { RequestError } from '../display/RequestError';
import { RecomputingNotice } from '../page/RecomputingNotice';
import { RecomputingProvider } from '../page/RecomputingProvider';
import { useReportRecomputing } from '../page/recomputingContext';
import { Button } from '@/shared/ui';
import { loadDataUsed, loadLimits, loadMethodKey, missingItems, zoneTables } from './activityModel';
import { AnomalyList } from './AnomalyList';
import { LoadStats } from './LoadStats';
import { MissingData } from './MissingData';
import { ZoneTimeTable } from './ZoneTimeTable';

/**
 * Zone e carico di un'attività (REQ-028, REQ-029; AC-024), da mostrare nel dettaglio. Componente di sola presentazione: riceve
 * l'id dell'attività, chiama `GET /activities/{id}/metrics` e ha stati propri (caricamento, non ancora disponibile, errore,
 * dati in aggiornamento): un problema qui non tocca il resto del dettaglio. La composizione in `app` lo passa al dettaglio come
 * proprietà, quindi `activities` non importa da questa feature.
 */
export function ActivityMetricsSection({ activityId }: { activityId: string }) {
  return (
    <RecomputingProvider>
      <MetricsRegion activityId={activityId} />
    </RecomputingProvider>
  );
}

function MetricsRegion({ activityId }: { activityId: string }) {
  const { t } = useTranslation();
  const titleId = useId();
  const query = useQuery({
    queryKey: analyticsKeys.activityMetrics(activityId),
    queryFn: ({ signal }) => fetchActivityMetrics(activityId, signal),
    retry: false,
  });
  useReportRecomputing('activity-metrics', query.data?.recomputing === true);

  return (
    <section aria-labelledby={titleId} className="mt-8 min-w-0">
      <h2 id={titleId} className="text-lg font-semibold tracking-tight">
        {t('analytics.activity.title')}
      </h2>
      <p className="mt-1 mb-4 text-muted">{t('analytics.activity.description')}</p>
      <RecomputingNotice />
      {query.data ? (
        <MetricsBody metrics={query.data} />
      ) : query.isError ? (
        isNotFound(query.error) ? (
          <NotReady onRetry={() => void query.refetch()} retrying={query.isFetching} />
        ) : (
          <RequestError error={query.error} onRetry={() => void query.refetch()} retrying={query.isFetching} />
        )
      ) : (
        <LoadingStatus label={t('analytics.activity.loading')} />
      )}
    </section>
  );
}

function isNotFound(error: unknown): boolean {
  return error instanceof AnalyticsRequestError && error.kind === 'not-found';
}

/** 404: stessa risposta per un'attività senza risultati, sconosciuta o altrui; per l'utente è «non ancora calcolate», con riprova. */
function NotReady({ onRetry, retrying }: { onRetry: () => void; retrying: boolean }) {
  const { t } = useTranslation();
  return (
    <div role="status" aria-live="polite" className="flex min-w-0 flex-col items-start gap-3 rounded-lg border border-border bg-surface p-4">
      <p className="min-w-0">{t('analytics.activity.notReady')}</p>
      <Button variant="secondary" onClick={onRetry} disabled={retrying}>
        {t('analytics.errors.retry')}
      </Button>
    </div>
  );
}

function MetricsBody({ metrics }: { metrics: ActivityMetrics }) {
  const { t } = useTranslation();
  const tables = zoneTables(metrics.zones);
  const missing = missingItems(metrics.omitted);

  return (
    <div className="flex min-w-0 flex-col gap-6">
      <LoadStats metrics={metrics} />
      {tables.map((table) => (
        <ZoneTimeTable key={table.metric} table={table} />
      ))}
      {metrics.anomalies.length > 0 ? <AnomalyList anomalies={metrics.anomalies} /> : null}
      {missing.length > 0 ? <MissingData items={missing} sport={metrics.sport} /> : null}
      {metrics.load ? (
        <Explanation
          subject={t('analytics.activity.load.label')}
          method={loadMethodKey(metrics.load.method)}
          dataUsed={loadDataUsed(metrics.load.method)}
          limits={loadLimits(metrics)}
          algorithmVersion={metrics.algorithmVersion}
        />
      ) : (
        <p className="text-sm text-muted">{t('analytics.explain.version', { version: metrics.algorithmVersion })}</p>
      )}
    </div>
  );
}
