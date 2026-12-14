import { useQuery } from '@tanstack/react-query';
import { useTranslation } from 'react-i18next';
import { analyticsKeys, fetchZones } from '../data/analyticsApi';
import { isZoneMetric, ZONE_METRICS } from '../data/zoneRules';
import { LoadingStatus } from '../display/LoadingStatus';
import { RequestError } from '../display/RequestError';
import { AnalysisSection } from '../page/AnalysisSection';
import { ZoneCard } from './ZoneCard';

/**
 * Sezione Zone (REQ-010, REQ-021; AC-009): le zone di frequenza cardiaca, potenza e ritmo di corsa e nuoto alla data di oggi, con la
 * possibilità di sostituire i limiti di ogni metrica o di tornare ai predefiniti. Lo stato proprio (carica, errore) non tocca le altre sezioni.
 */
export function ZonesSection() {
  const { t } = useTranslation();
  const query = useQuery({
    queryKey: analyticsKeys.zones(),
    queryFn: ({ signal }) => fetchZones(signal),
    retry: false,
  });

  const sets = new Map((query.data?.metrics ?? []).filter((set) => isZoneMetric(set.metric)).map((set) => [set.metric, set]));

  return (
    <AnalysisSection id="zones" title={t('analytics.sections.zones')} description={t('analytics.zones.description')}>
      {query.data ? (
        <div className="grid min-w-0 gap-4 md:grid-cols-2">
          {ZONE_METRICS.map((metric) => {
            const set = sets.get(metric);
            return set ? <ZoneCard key={metric} metric={metric} set={set} /> : null;
          })}
        </div>
      ) : query.isError ? (
        <RequestError error={query.error} onRetry={() => void query.refetch()} retrying={query.isFetching} />
      ) : (
        <LoadingStatus label={t('analytics.zones.loading')} />
      )}
    </AnalysisSection>
  );
}
