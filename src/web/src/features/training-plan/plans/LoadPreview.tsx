import { lazy, useMemo, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { ChartFigure, type LegendItem, SelectField, TableDisclosure } from '@/shared/ui';
import type { PlanDocument } from '../data/planDocument';
import { type LoadMetric, loadMetrics, loadPoints, planStart, weekDates, weekRows } from '../data/planOps';
import { ScrollRegion } from '../display/ScrollRegion';

const LoadChart = lazy(() => import('./LoadChart'));

/** Anteprima del carico obiettivo per settimana, con la tabella equivalente (DEC-022). Segue il documento in modifica. */
export function LoadPreview({ document }: { document: PlanDocument }) {
  const { t, i18n } = useTranslation();
  const [chosen, setChosen] = useState<LoadMetric>('hours');
  const metrics = useMemo(() => loadMetrics(document), [document]);
  const metric: LoadMetric = metrics[chosen] ? chosen : metrics.hours ? 'hours' : 'tss';
  const points = useMemo(() => loadPoints(document, metric), [document, metric]);
  const rows = useMemo(() => weekRows(document), [document]);
  const start = planStart(document);
  const number = useMemo(() => {
    const formatter = new Intl.NumberFormat(i18n.resolvedLanguage ?? 'it', { maximumFractionDigits: 1 });
    return (value: number) => formatter.format(value);
  }, [i18n.resolvedLanguage]);
  const any = metrics.hours || metrics.tss;
  const gaps = points.filter((point) => point.value === null).length;
  const legend: LegendItem[] = [
    { label: t('trainingPlan.plans.preview.legendLoad'), color: 'var(--chart-1)', shape: 'bar' },
    { label: t('trainingPlan.plans.preview.legendRecovery'), color: 'var(--chart-2)', shape: 'bar' },
  ];
  const columns = ['week', ...(start ? (['dates'] as const) : []), 'phase', 'recovery', 'tss', 'hours'] as const;

  return (
    <section aria-labelledby="plans-preview" className="flex min-w-0 flex-col gap-3 border-t border-border pt-6">
      <h3 id="plans-preview" className="text-lg font-semibold">
        {t('trainingPlan.plans.preview.title')}
      </h3>
      {any ? (
        <>
          <div className="sm:w-60">
            <SelectField label={t('trainingPlan.plans.preview.metric')} value={metric} onChange={(event) => setChosen(event.target.value as LoadMetric)}>
              <option value="hours" disabled={!metrics.hours}>
                {t('trainingPlan.plans.preview.hours')}
              </option>
              <option value="tss" disabled={!metrics.tss}>
                {t('trainingPlan.plans.preview.tss')}
              </option>
            </SelectField>
          </div>
          <ChartFigure
            label={t(metric === 'hours' ? 'trainingPlan.plans.preview.chartHours' : 'trainingPlan.plans.preview.chartTss')}
            description={t('common.chart.tableHint')}
            legend={legend}
          >
            <LoadChart
              points={points}
              labels={{ x: t('trainingPlan.plans.preview.axisX'), y: t(metric === 'hours' ? 'trainingPlan.plans.preview.axisHours' : 'trainingPlan.plans.preview.axisTss') }}
              tick={number}
            />
          </ChartFigure>
          {gaps > 0 ? <p className="text-sm text-muted">{t('trainingPlan.plans.preview.gaps', { count: gaps })}</p> : null}
        </>
      ) : (
        <p role="note" className="text-sm text-muted">
          {t('trainingPlan.plans.preview.none')}
        </p>
      )}
      <TableDisclosure>
        <div className="flex min-w-0 flex-col gap-2">
          {start?.source === 'goal' ? <p className="text-sm text-muted">{t('trainingPlan.plans.preview.datesDeduced')}</p> : null}
          <ScrollRegion label={t('trainingPlan.plans.preview.tableLabel')}>
            <table aria-label={t('trainingPlan.plans.preview.tableLabel')} className="w-full min-w-max border-collapse text-sm">
              <thead className="bg-surface">
                <tr className="text-left text-muted">
                  {columns.map((column) => (
                    <th key={column} scope="col" className="px-3 py-2 font-medium">
                      {t(`trainingPlan.plans.preview.columns.${column}`)}
                    </th>
                  ))}
                </tr>
              </thead>
              <tbody>
                {rows.map((row) => {
                  const dates = weekDates(document, row.index);
                  return (
                    <tr key={row.number} className="border-t border-border">
                      <th scope="row" className="px-3 py-1.5 text-left font-normal whitespace-nowrap">
                        {t('trainingPlan.plans.structure.week', { number: row.number })}
                      </th>
                      {start ? <td className="px-3 py-1.5 whitespace-nowrap">{dates ? `${dates.from} – ${dates.to}` : '—'}</td> : null}
                      <td className="px-3 py-1.5">{t(`trainingPlan.plans.phases.${row.phase}`)}</td>
                      <td className="px-3 py-1.5">{row.isRecovery ? t('trainingPlan.plans.preview.yes') : t('trainingPlan.plans.preview.no')}</td>
                      <td className="px-3 py-1.5 text-right">{row.targetTss === undefined ? '—' : number(row.targetTss)}</td>
                      <td className="px-3 py-1.5 text-right">{row.targetHours === undefined ? '—' : number(row.targetHours)}</td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </ScrollRegion>
        </div>
      </TableDisclosure>
    </section>
  );
}
