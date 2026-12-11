import { TriangleAlert } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import type { ActivityAnomaly } from '../data/analyticsApi';
import { useReadFormat } from '../display/useReadFormat';
import { anomalyKey, knownAnomaly, knownStream } from './activityModel';

/**
 * Anomalie dei dati come avvisi (REQ-013): il tipo e lo stream sono codici, tradotti; si dicono quante volte e quanto tempo hanno
 * coinvolto. L'icona accompagna il titolo ma ogni avviso è anche scritto (nulla solo a colore o a icona).
 */
export function AnomalyList({ anomalies }: { anomalies: readonly ActivityAnomaly[] }) {
  const { t } = useTranslation();
  const format = useReadFormat();
  const title = t('analytics.activity.anomalies.title');
  return (
    <div className="min-w-0">
      <h3 className="flex items-center gap-2 text-base font-semibold">
        <TriangleAlert aria-hidden="true" className="size-5 shrink-0" />
        {title}
      </h3>
      <p className="mb-2 text-sm text-muted">{t('analytics.activity.anomalies.description')}</p>
      <ul aria-label={title} className="flex min-w-0 flex-col gap-3">
        {anomalies.map((anomaly) => (
          <li key={anomalyKey(anomaly)} className="min-w-0 rounded-lg border border-border bg-surface p-3 break-words">
            <p>
              {t('analytics.activity.anomalies.item', {
                stream: t(`analytics.activity.anomalies.streams.${knownStream(anomaly.stream) ?? 'unknown'}`),
                kind: t(`analytics.activity.anomalies.kinds.${knownAnomaly(anomaly.kind) ?? 'unknown'}`),
              })}
            </p>
            <p className="mt-1 text-sm text-muted">
              {t('analytics.activity.anomalies.details', { count: anomaly.count, time: format.duration(anomaly.affectedSeconds) })}
            </p>
          </li>
        ))}
      </ul>
    </div>
  );
}
