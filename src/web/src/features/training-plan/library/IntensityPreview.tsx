import { lazy, useMemo } from 'react';
import { useTranslation } from 'react-i18next';
import { useFormatters } from '@/shared/i18n/useFormatters';
import { ChartFigure, type LegendItem, TableDisclosure } from '@/shared/ui';
import type { TemplateDetail } from '../data/trainingPlanApi';
import type { WorkoutDocument } from '../data/workoutDocument';
import { ScrollRegion } from '../display/ScrollRegion';
import { pathLabel } from './pathLabel';
import { buildProfile } from './profile';
import { useReasonText } from './useReasonText';

const IntensityChart = lazy(() => import('./IntensityChart'));

type Resolved = TemplateDetail['resolved'];
type ResolvedStep = Resolved['segments'][number]['steps'][number];

/** Anteprima grafica del profilo di intensità con la tabella equivalente (DEC-022). Dati: l'ultima versione salvata, risolta oggi. */
export function IntensityPreview({ document, resolved }: { document: WorkoutDocument; resolved: Resolved }) {
  const { t, i18n } = useTranslation();
  const format = useFormatters();
  const reasonText = useReasonText();
  const profile = useMemo(() => buildProfile(document, resolved), [document, resolved]);
  const number = useMemo(() => {
    const locale = i18n.resolvedLanguage ?? 'it';
    return (value: number, digits: number) => new Intl.NumberFormat(locale, { minimumFractionDigits: digits, maximumFractionDigits: digits }).format(value);
  }, [i18n.resolvedLanguage]);

  const legend: LegendItem[] = [{ label: t('trainingPlan.library.preview.series'), color: 'var(--chart-1)' }];
  const unavailable = t('common.unavailable');

  const target = (step: ResolvedStep): string => {
    if (!step.target) return '—';
    const { min, max, unit } = step.target;
    const unitText = t(`trainingPlan.library.unitShort.${unit}`, { defaultValue: unit });
    if (min !== null && max !== null) return `${number(min, 0)}–${number(max, 0)} ${unitText}`;
    if (min !== null) return `≥ ${number(min, 0)} ${unitText}`;
    if (max !== null) return `≤ ${number(max, 0)} ${unitText}`;
    return '—';
  };

  const duration = (step: ResolvedStep) => (step.durationSeconds !== null ? (format.duration(step.durationSeconds) ?? unavailable) : t('trainingPlan.library.preview.openValue'));
  const distance = (step: ResolvedStep) => (step.distanceMeters !== null ? (format.distance(step.distanceMeters) ?? unavailable) : '—');

  return (
    <section aria-labelledby="library-preview" className="flex min-w-0 flex-col gap-3">
      <h3 id="library-preview" className="text-lg font-semibold">
        {t('trainingPlan.library.preview.title')}
      </h3>
      {profile.hasIntensity ? (
        <ChartFigure label={t('trainingPlan.library.preview.chartLabel')} description={t('common.chart.tableHint')} legend={legend}>
          <IntensityChart
            points={profile.points}
            labels={{ x: t('trainingPlan.library.preview.axisX'), y: t('trainingPlan.library.preview.axisY') }}
            tick={(value) => number(value, 0)}
          />
        </ChartFigure>
      ) : (
        <p role="note" className="text-sm text-muted">
          {t('trainingPlan.library.preview.noIntensity')}
        </p>
      )}
      {profile.hasIntensity && profile.gapSteps > 0 ? <p className="text-sm text-muted">{t('trainingPlan.library.preview.gaps', { count: profile.gapSteps })}</p> : null}
      {profile.hiddenSteps > 0 ? <p className="text-sm text-muted">{t('trainingPlan.library.preview.hidden', { count: profile.hiddenSteps })}</p> : null}
      {profile.collapsed ? <p className="text-sm text-muted">{t('trainingPlan.library.preview.collapsed')}</p> : null}
      <TableDisclosure>
        <ScrollRegion label={t('trainingPlan.library.preview.tableLabel')}>
          <table aria-label={t('trainingPlan.library.preview.tableLabel')} className="w-full min-w-max border-collapse text-sm">
            <thead className="bg-surface">
              <tr className="text-left text-muted">
                {(['step', 'kind', 'duration', 'distance', 'repetitions', 'target', 'intensity', 'status'] as const).map((column) => (
                  <th key={column} scope="col" className="px-3 py-2 font-medium">
                    {t(`trainingPlan.library.preview.columns.${column}`)}
                  </th>
                ))}
              </tr>
            </thead>
            <tbody>
              {resolved.segments.flatMap((segment) =>
                segment.sport === null && segment.steps.length === 0
                  ? [
                      <tr key={segment.path} className="border-t border-border">
                        <th scope="row" className="px-3 py-1.5 text-left font-normal whitespace-nowrap">
                          {pathLabel(t, segment.path)}
                        </th>
                        <td className="px-3 py-1.5">{t('trainingPlan.library.preview.transition')}</td>
                        <td className="px-3 py-1.5">{format.duration(segment.transitionSeconds) ?? unavailable}</td>
                        <td className="px-3 py-1.5">—</td>
                        <td className="px-3 py-1.5">—</td>
                        <td className="px-3 py-1.5">—</td>
                        <td className="px-3 py-1.5">—</td>
                        <td className="px-3 py-1.5">—</td>
                      </tr>,
                    ]
                  : segment.steps.map((step) => (
                      <tr key={step.path} className="border-t border-border">
                        <th scope="row" className="px-3 py-1.5 text-left font-normal whitespace-nowrap">
                          {pathLabel(t, step.path)}
                        </th>
                        <td className="px-3 py-1.5">{t(`trainingPlan.library.kinds.${step.kind}`, { defaultValue: step.kind })}</td>
                        <td className="px-3 py-1.5">{duration(step)}</td>
                        <td className="px-3 py-1.5">{distance(step)}</td>
                        <td className="px-3 py-1.5 text-right">{number(step.repetitions, 0)}</td>
                        <td className="px-3 py-1.5 whitespace-nowrap">{target(step)}</td>
                        <td className="px-3 py-1.5 text-right">{step.load?.intensityFactor != null ? number(step.load.intensityFactor, 2) : '—'}</td>
                        <td className="px-3 py-1.5">
                          {step.status === 'resolved' ? t('trainingPlan.library.preview.resolved') : reasonText(step.unresolvedReason)}
                        </td>
                      </tr>
                    )),
              )}
            </tbody>
          </table>
        </ScrollRegion>
      </TableDisclosure>
    </section>
  );
}
