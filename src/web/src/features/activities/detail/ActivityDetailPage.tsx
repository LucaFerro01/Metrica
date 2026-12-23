import { useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { ArrowLeft } from 'lucide-react';
import type { ComponentType, ReactNode } from 'react';
import { useTranslation } from 'react-i18next';
import { useFormatters } from '@/shared/i18n/useFormatters';
import { PageHeader } from '@/shared/ui';
import {
  ActivitiesRequestError,
  activityKeys,
  fetchActivityDetail,
  isActivityId,
  type ActivityDetail,
} from '../data/activitiesApi';
import type { ActivitiesSearch } from '../data/activitiesSearch';
import { ActivityValue } from '../display/ActivityValue';
import { LoadingStatus } from '../display/LoadingStatus';
import { RequestError } from '../display/RequestError';
import { useSourceLabel } from '../display/useSourceLabel';
import { useSportLabel } from '../display/useSportLabel';
import { LapsSection } from './LapsSection';
import { RouteSection } from './route/RouteSection';
import { SegmentsSection } from './SegmentsSection';

const linkClass = 'inline-flex min-h-11 items-center gap-2 font-medium text-accent underline';

interface ActivityDetailPageProps {
  activityId: string;
  /** Filtro e pagina dell'elenco da cui si arriva: il link «Torna all'elenco» li conserva. */
  backSearch?: ActivitiesSearch;
  /**
   * Sezione opzionale mostrata dopo il riepilogo (es. zone e carico): un componente di sola presentazione che riceve l'id
   * dell'attività. La passa la composizione in `app`: questa feature non conosce chi la fornisce (nessun import tra feature).
   * Se manca, il dettaglio è identico a prima.
   */
  metricsSection?: ComponentType<MetricsSectionProps>;
  /**
   * Sezione opzionale «Allenamento abbinato» (REQ-037), con le stesse regole di `metricsSection`: la passa la composizione in `app`,
   * questa feature non sa chi la fornisce. Se manca, il dettaglio è identico a prima.
   */
  matchSection?: ComponentType<MatchSectionProps>;
}

export interface MetricsSectionProps {
  activityId: string;
}

export interface MatchSectionProps {
  activityId: string;
}

/**
 * Dettaglio di un'attività (REQ-028, REQ-024): riepilogo con numeri grandi, fonte, segmenti e giri. «Non disponibile» per i campi
 * assenti. Sotto il riepilogo il percorso (`RouteSection`: cursore e profilo altimetrico), se l'attività ha il GPS.
 * Un id che non è un UUID o che il server non conosce (404, identico per un'attività altrui) dà la stessa
 * pagina «Attività non trovata».
 */
export function ActivityDetailPage({ activityId, backSearch = {}, metricsSection, matchSection }: ActivityDetailPageProps) {
  const { t } = useTranslation();
  const validId = isActivityId(activityId);

  const query = useQuery({
    queryKey: activityKeys.detail(activityId),
    queryFn: ({ signal }) => fetchActivityDetail(activityId, signal),
    // Un id che non ha la forma di un UUID non può esistere: nessuna richiesta.
    enabled: validId,
    retry: false,
  });

  const back = (
    <Link to="/activities" search={backSearch} className={linkClass}>
      <ArrowLeft aria-hidden="true" className="size-4 shrink-0" />
      {t('activities.detail.back')}
    </Link>
  );

  if (!validId || (query.isError && isNotFound(query.error))) {
    return (
      <section className="min-w-0">
        <PageHeader title={t('activities.detail.notFound.title')} description={t('activities.detail.notFound.description')} />
        {back}
      </section>
    );
  }

  if (query.isError) {
    return (
      <section className="min-w-0">
        <PageHeader title={t('activities.detail.title')} />
        <div className="mb-4">
          <RequestError error={query.error} onRetry={() => void query.refetch()} retrying={query.isFetching} />
        </div>
        {back}
      </section>
    );
  }

  if (!query.data) {
    return (
      <section className="min-w-0">
        <PageHeader title={t('activities.detail.title')} />
        <LoadingStatus label={t('activities.detail.loading')} />
      </section>
    );
  }

  return <DetailBody activity={query.data} activityId={activityId} back={back} MetricsSection={metricsSection} MatchSection={matchSection} />;
}

function isNotFound(error: unknown): boolean {
  return error instanceof ActivitiesRequestError && error.kind === 'not-found';
}

function DetailBody({
  activity,
  activityId,
  back,
  MetricsSection,
  MatchSection,
}: {
  activity: ActivityDetail;
  activityId: string;
  back: ReactNode;
  MetricsSection: ComponentType<MetricsSectionProps> | undefined;
  MatchSection: ComponentType<MatchSectionProps> | undefined;
}) {
  const { t } = useTranslation();
  const { distance, duration, elevation, metric, dateTime } = useFormatters();
  const sportLabel = useSportLabel();
  const sourceLabel = useSourceLabel();
  // Il riepilogo può mancare del tutto in una risposta incompleta: ogni campo risulta «non disponibile».
  const summary = activity.summary as ActivityDetail['summary'] | undefined;

  return (
    <section className="min-w-0">
      <div className="-mt-2 mb-2">{back}</div>
      <PageHeader title={sportLabel(activity.sport)} description={<ActivityValue value={dateTime(activity.startTime)} />} />

      <h2 className="sr-only">{t('activities.detail.summaryLabel')}</h2>
      <dl className="grid min-w-0 grid-cols-2 gap-3 md:grid-cols-4">
        <Stat label={t('activities.detail.summary.distance')} value={distance(activity.distanceMeters)} />
        <Stat label={t('activities.detail.summary.duration')} value={duration(activity.elapsedSeconds)} />
        <Stat label={t('activities.detail.summary.movingTime')} value={duration(activity.movingSeconds)} />
        <Stat label={t('activities.detail.summary.elevation')} value={elevation(activity.elevationGainMeters)} />
        <Stat label={t('activities.detail.summary.avgHeartRate')} value={metric(summary?.avgHeartRate, 'bpm')} />
        <Stat label={t('activities.detail.summary.avgPower')} value={metric(summary?.avgPowerWatts, 'W')} />
        <Stat label={t('activities.detail.summary.avgCadence')} value={metric(summary?.avgCadence, 'rpm')} />
        <Stat label={t('activities.detail.summary.source')} value={sourceLabel(activity.source)} />
      </dl>

      <RouteSection key={activityId} activity={activity} />

      {MetricsSection ? <MetricsSection activityId={activityId} /> : null}

      {MatchSection ? <MatchSection activityId={activityId} /> : null}

      <SegmentsSection segments={activity.segments} source={activity.source} />

      <LapsSection laps={activity.laps} activityStart={activity.startTime} />
    </section>
  );
}

/** Un dato del riepilogo: numero grande e leggibile con la sua etichetta; «non disponibile» se assente. */
function Stat({ label, value }: { label: string; value: string | null }) {
  return (
    <div className="min-w-0 rounded-xl border border-border bg-surface p-4">
      <dt className="text-sm text-muted">{label}</dt>
      <dd className="mt-1 text-2xl font-semibold tracking-tight break-words md:text-3xl">
        <span className={value === null ? 'text-base' : undefined}>
          <ActivityValue value={value} />
        </span>
      </dd>
    </div>
  );
}
