import { useMemo } from 'react';
import { useTranslation } from 'react-i18next';
import { useFormatters } from '@/shared/i18n/useFormatters';
import type { TemplateDetail } from '../data/trainingPlanApi';
import { pathLabel } from './pathLabel';
import { useReasonText } from './useReasonText';

// Totali del template con metodo e parzialità (REQ-007): un totale parziale è sempre detto tale («almeno …») e con i suoi motivi; mai
// presentato come completo. I valori vengono dal servizio con le soglie e le zone di oggi dell'atleta.

type Totals = TemplateDetail['resolved']['totals'];

const KNOWN_METHODS = ['power-np-coggan', 'pace-run-rtss', 'pace-swim-stss', 'hr-banister-trimp', 'hr-banister-trimp-male', 'hr-banister-trimp-female'] as const;

interface TotalRowProps {
  label: string;
  value: string | null;
  partial: boolean;
  reasons: readonly { path: string; reason: string }[];
}

function TotalRow({ label, value, partial, reasons }: TotalRowProps) {
  const { t } = useTranslation();
  const reasonText = useReasonText();
  const shown = value === null ? t('trainingPlan.library.totals.notComputable') : partial ? t('trainingPlan.library.totals.atLeast', { value }) : value;
  return (
    <div className="flex min-w-0 flex-col gap-1">
      <dt className="text-sm text-muted">{label}</dt>
      <dd className="m-0 min-w-0">
        <p className="text-xl font-semibold">{shown}</p>
        {partial ? (
          <>
            <p className="text-sm text-danger">{t('trainingPlan.library.totals.partial')}</p>
            {reasons.length > 0 ? (
              <details className="mt-1 text-sm">
                <summary className="min-h-11 cursor-pointer py-2 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent">
                  {t('trainingPlan.library.totals.why', { count: reasons.length })}
                </summary>
                <ul className="m-0 list-disc pl-5">
                  {reasons.map((reason, index) => (
                    <li key={`${reason.path}-${index}`}>
                      {pathLabel(t, reason.path)}: {reasonText(reason.reason)}
                    </li>
                  ))}
                </ul>
              </details>
            ) : null}
          </>
        ) : null}
      </dd>
    </div>
  );
}

export function TotalsPanel({ totals, analyticsAvailable }: { totals: Totals; analyticsAvailable: boolean }) {
  const { t, i18n } = useTranslation();
  const format = useFormatters();
  const load = useMemo(
    () => (totals.loadTss === null ? null : new Intl.NumberFormat(i18n.resolvedLanguage ?? 'it', { maximumFractionDigits: 1 }).format(totals.loadTss)),
    [totals.loadTss, i18n.resolvedLanguage],
  );
  const methods = totals.loadMethods.map((code) => {
    const known = KNOWN_METHODS.find((candidate) => candidate === code);
    return known ? t(`trainingPlan.library.methods.${known}`) : t('trainingPlan.library.methods.other');
  });
  return (
    <section aria-labelledby="library-totals" className="flex min-w-0 flex-col gap-3">
      <h3 id="library-totals" className="text-lg font-semibold">
        {t('trainingPlan.library.totals.title')}
      </h3>
      {analyticsAvailable ? null : <p role="note" className="text-sm text-danger">{t('trainingPlan.library.totals.analyticsDown')}</p>}
      <dl className="m-0 grid min-w-0 gap-4 sm:grid-cols-3">
        <TotalRow label={t('trainingPlan.library.totals.duration')} value={format.duration(totals.durationSeconds)} partial={totals.durationPartial} reasons={totals.durationPartialReasons} />
        <TotalRow label={t('trainingPlan.library.totals.distance')} value={format.distance(totals.distanceMeters)} partial={totals.distancePartial} reasons={totals.distancePartialReasons} />
        <TotalRow label={t('trainingPlan.library.totals.load')} value={load} partial={totals.loadPartial} reasons={totals.loadPartialReasons} />
      </dl>
      <p className="text-sm text-muted">
        {t('trainingPlan.library.totals.method')}{' '}
        {methods.length > 0 ? methods.join('; ') : t('trainingPlan.library.totals.noMethod')}
      </p>
    </section>
  );
}
