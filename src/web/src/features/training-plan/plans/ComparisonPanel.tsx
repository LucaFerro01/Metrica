import { useQuery } from '@tanstack/react-query';
import { lazy, useMemo, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { ChartFigure, type LegendItem, LoadingStatus, SelectField } from '@/shared/ui';
import { fetchPlanComparison, type PlanComparison, type PlanWeekComparison, TrainingPlanRequestError, trainingPlanKeys } from '../data/trainingPlanApi';
import { ErrorBox } from '../display/ErrorBox';
import { ScrollRegion } from '../display/ScrollRegion';

const ComparisonChart = lazy(() => import('./ComparisonChart'));

// Confronto settimanale tra carico pianificato e svolto (REQ-021, REQ-038, AC-026): le settimane future mostrano solo il pianificato, la
// corrente è parziale, un rapporto svolto/pianificato non è «aderenza» e le indisponibilità di analytics sono dette in parole.

type Metric = 'tss' | 'hours';

interface ComparisonPanelProps {
  planId: string;
  /** Il piano ha una data di inizio (è stato applicato): senza, il confronto non esiste e non si chiede. */
  applied: boolean;
}

const REASONS = ['timeout', 'unauthorized', 'server-error', 'no-token', 'bad-request', 'network', 'not-found'] as const;

export function ComparisonPanel({ planId, applied }: ComparisonPanelProps) {
  const { t } = useTranslation();
  const query = useQuery({
    queryKey: trainingPlanKeys.planComparison(planId),
    queryFn: ({ signal }) => fetchPlanComparison(planId, signal),
    enabled: applied,
    retry: false,
  });
  const notApplied =
    !applied || (query.error instanceof TrainingPlanRequestError && query.error.kind === 'bad-request' && query.error.code === 'plan-not-applied');

  return (
    <section aria-labelledby="plans-comparison" className="flex min-w-0 flex-col gap-4 border-t border-border pt-6">
      <h3 id="plans-comparison" className="text-lg font-semibold">
        {t('trainingPlan.plans.comparison.title')}
      </h3>
      {notApplied ? (
        <p className="text-muted">{t('trainingPlan.plans.comparison.notApplied')}</p>
      ) : query.data ? (
        <ComparisonView comparison={query.data} />
      ) : query.isError ? (
        <ErrorBox label={t('trainingPlan.plans.comparison.errorLabel')} actionLabel={t('trainingPlan.plans.comparison.retry')} onAction={() => void query.refetch()} actionDisabled={query.isFetching}>
          <p>{t('trainingPlan.plans.comparison.error')}</p>
        </ErrorBox>
      ) : (
        <LoadingStatus label={t('trainingPlan.plans.comparison.loading')} />
      )}
    </section>
  );
}

function ComparisonView({ comparison }: { comparison: PlanComparison }) {
  const { t, i18n } = useTranslation();
  const locale = i18n.resolvedLanguage ?? 'it';
  const number = useMemo(() => {
    const formatter = new Intl.NumberFormat(locale, { maximumFractionDigits: 1 });
    return (value: number) => formatter.format(value);
  }, [locale]);
  const { weeks } = comparison;
  const hasTss = weeks.some((week) => week.plannedTss !== null || week.performedTss !== null);
  const [chosen, setChosen] = useState<Metric | null>(null);
  const metric: Metric = chosen ?? (hasTss ? 'tss' : 'hours');

  const counts = {
    past: weeks.filter((week) => week.state === 'past').length,
    current: weeks.filter((week) => week.state === 'current').length,
    future: weeks.filter((week) => week.state === 'future').length,
  };
  const summary = t('trainingPlan.plans.comparison.summary', {
    past: t('trainingPlan.plans.comparison.summaryPast', { count: counts.past }),
    current: t('trainingPlan.plans.comparison.summaryCurrent', { count: counts.current }),
    future: t('trainingPlan.plans.comparison.summaryFuture', { count: counts.future }),
  });

  const hasPerformed = weeks.some((week) => week.state !== 'future' && (week.performedTss !== null || week.performedHours !== null));
  const reason = comparison.analytics.reason;
  const reasonText = t(`trainingPlan.plans.comparison.reasons.${REASONS.find((known) => known === reason) ?? 'other'}`);

  const points = useMemo(
    () =>
      weeks.map((week) => ({
        week: week.weekIndex + 1,
        planned: metric === 'tss' ? week.plannedTss : week.plannedHours,
        performed: week.state === 'future' ? null : metric === 'tss' ? week.performedTss : week.performedHours,
      })),
    [weeks, metric],
  );
  const legend: LegendItem[] = [
    { label: t('trainingPlan.plans.comparison.legendPlanned'), color: 'var(--chart-1)', shape: 'bar' },
    { label: t('trainingPlan.plans.comparison.legendPerformed'), color: 'var(--chart-2)', shape: 'bar' },
  ];

  const planned = (week: PlanWeekComparison, which: Metric): string => {
    const value = which === 'tss' ? week.plannedTss : week.plannedHours;
    if (value === null) return t('trainingPlan.plans.comparison.notSet');
    const source = which === 'tss' ? week.plannedTssSource : week.plannedHoursSource;
    const sourceText = t(`trainingPlan.plans.comparison.sources.${source === 'entries' ? 'entries' : 'target'}`);
    const partial = source === 'entries' && (which === 'tss' ? week.plannedEntriesTssPartial : week.plannedEntriesHoursPartial);
    return t(partial ? 'trainingPlan.plans.comparison.plannedPartial' : 'trainingPlan.plans.comparison.planned', { value: number(value), source: sourceText });
  };
  const performed = (week: PlanWeekComparison, which: Metric): string => {
    if (week.state === 'future') return '—';
    const value = which === 'tss' ? week.performedTss : week.performedHours;
    return value === null ? t('trainingPlan.plans.comparison.unavailableValue') : number(value);
  };
  const ratio = (week: PlanWeekComparison, which: Metric): string => {
    if (week.state === 'future') return '—';
    const value = which === 'tss' ? week.tssAdherence : week.hoursAdherence;
    return value === null ? '—' : t('trainingPlan.plans.comparison.ratio', { value: Math.round(value * 100) });
  };

  const columns = ['week', 'dates', 'state', 'phase', 'plannedTss', 'performedTss', 'ratioTss', 'plannedHours', 'performedHours', 'ratioHours'] as const;

  return (
    <div className="flex min-w-0 flex-col gap-4">
      <p className="text-sm">{summary}</p>
      <p className="text-sm text-muted">{t('trainingPlan.plans.comparison.scope')}</p>
      {!comparison.analytics.available ? (
        <p role="status" aria-label={t('trainingPlan.plans.comparison.statusLabel')} className="rounded-lg border border-border bg-surface p-3 text-sm">
          {t(hasPerformed ? 'trainingPlan.plans.comparison.partial' : 'trainingPlan.plans.comparison.unavailable', { reason: reasonText })}
        </p>
      ) : null}
      <p role="note" aria-label={t('trainingPlan.plans.comparison.noteLabel')} className="rounded-lg border border-border bg-surface p-3 text-sm">
        {t('trainingPlan.plans.comparison.note')}
      </p>
      <div className="sm:w-60">
        <SelectField label={t('trainingPlan.plans.comparison.metric')} value={metric} onChange={(event) => setChosen(event.target.value as Metric)}>
          <option value="tss">{t('trainingPlan.plans.comparison.metricTss')}</option>
          <option value="hours">{t('trainingPlan.plans.comparison.metricHours')}</option>
        </SelectField>
      </div>
      <ChartFigure
        label={t(metric === 'tss' ? 'trainingPlan.plans.comparison.chartTss' : 'trainingPlan.plans.comparison.chartHours')}
        description={t('trainingPlan.plans.comparison.chartDescription')}
        legend={legend}
      >
        <ComparisonChart
          points={points}
          labels={{ x: t('trainingPlan.plans.comparison.axisX'), y: t(metric === 'tss' ? 'trainingPlan.plans.comparison.metricTss' : 'trainingPlan.plans.comparison.metricHours') }}
          tick={(value) => number(value)}
        />
      </ChartFigure>
      <ScrollRegion label={t('trainingPlan.plans.comparison.tableLabel')}>
        <table aria-label={t('trainingPlan.plans.comparison.tableLabel')} className="w-full min-w-max border-collapse text-sm">
          <thead className="bg-surface">
            <tr className="text-left text-muted">
              {columns.map((column) => (
                <th key={column} scope="col" className="px-3 py-2 font-medium">
                  {t(`trainingPlan.plans.comparison.columns.${column}`)}
                </th>
              ))}
            </tr>
          </thead>
          <tbody>
            {weeks.map((week) => (
              <tr key={week.weekIndex} className="border-t border-border">
                <th scope="row" className="px-3 py-1.5 text-left font-normal whitespace-nowrap">
                  {t('trainingPlan.plans.structure.week', { number: week.weekIndex + 1 })}
                </th>
                <td className="px-3 py-1.5 whitespace-nowrap">{`${week.start} – ${week.end}`}</td>
                <td className="px-3 py-1.5">{t(`trainingPlan.plans.comparison.states.${week.state}`, { defaultValue: week.state })}</td>
                <td className="px-3 py-1.5">{t(`trainingPlan.plans.phases.${week.phase}`, { defaultValue: week.phase })}</td>
                <td className="px-3 py-1.5">{planned(week, 'tss')}</td>
                <td className="px-3 py-1.5 text-right">{performed(week, 'tss')}</td>
                <td className="px-3 py-1.5 text-right">{ratio(week, 'tss')}</td>
                <td className="px-3 py-1.5">{planned(week, 'hours')}</td>
                <td className="px-3 py-1.5 text-right">{performed(week, 'hours')}</td>
                <td className="px-3 py-1.5 text-right">{ratio(week, 'hours')}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </ScrollRegion>
    </div>
  );
}
