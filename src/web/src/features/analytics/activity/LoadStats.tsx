import { useTranslation } from 'react-i18next';
import type { ActivityMetrics } from '../data/analyticsApi';
import { formatPace } from '../data/units';
import { useAnalyticsFormat } from '../display/useAnalyticsFormat';
import { useReadFormat } from '../display/useReadFormat';
import { knownLoadMethod } from './activityModel';

function Stat({ label, value, note }: { label: string; value: string; note?: string }) {
  return (
    <div className="min-w-0 rounded-xl border border-border bg-surface p-4">
      <dt className="text-sm text-muted">{label}</dt>
      <dd className="mt-1 min-w-0 break-words">
        <span className="block text-2xl font-semibold tracking-tight">{value}</span>
        {note ? <span className="mt-1 block text-sm text-muted">{note}</span> : null}
      </dd>
    </div>
  );
}

/**
 * Carico (TSS) con il metodo dichiarato, potenza normalizzata e fattore di intensità (bici con potenza), ritmo per 100 m (nuoto).
 * Ogni valore compare solo se il servizio lo ha calcolato: l'assenza si spiega in «Dati mancanti», mai con un valore inventato.
 */
export function LoadStats({ metrics }: { metrics: ActivityMetrics }) {
  const { t } = useTranslation();
  const format = useReadFormat();
  const analytics = useAnalyticsFormat();
  const { load, normalizedPower, intensityFactor, pacePer100m } = metrics;

  const method = load ? knownLoadMethod(load.method) : undefined;
  const pace = pacePer100m === null ? null : formatPace(pacePer100m);

  const hasAny = load !== null || normalizedPower !== null || intensityFactor !== null || pace !== null;
  if (!hasAny) return null;

  return (
    <dl className="grid min-w-0 grid-cols-1 gap-3 min-[460px]:grid-cols-2 md:grid-cols-4">
      {load ? (
        <Stat
          label={t('analytics.activity.load.label')}
          value={format.load(load.tss)}
          note={t('analytics.activity.load.method', {
            method: t(method ? `analytics.explain.methods.${method}.name` : 'analytics.explain.methods.unknown.name'),
          })}
        />
      ) : null}
      {normalizedPower !== null ? <Stat label={t('analytics.activity.load.np')} value={analytics.withUnit(normalizedPower, 'W', 0)} /> : null}
      {intensityFactor !== null ? <Stat label={t('analytics.activity.load.if')} value={analytics.number(intensityFactor, 2)} /> : null}
      {pace !== null ? <Stat label={t('analytics.activity.load.pace')} value={t('analytics.activity.load.paceValue', { pace })} /> : null}
    </dl>
  );
}
