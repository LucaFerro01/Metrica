import { useTranslation } from 'react-i18next';
import { lazy } from 'react';
import { ChartFigure, type LegendItem, TableDisclosure } from '@/shared/ui';
import type { LoadResponse } from '../data/analyticsApi';
import { Explanation } from '../display/Explanation';
import { ScrollRegion } from '../display/ScrollRegion';
import { useReadFormat } from '../display/useReadFormat';

const FitnessChart = lazy(() => import('../display/charts/FitnessChart'));

/** Sintesi, grafico, tabella equivalente e spiegazione della curva CTL/ATL/TSB di una risposta di `/load` (comune a «Curva di forma» e alla Dashboard). */
export function FitnessResult({ data }: { data: LoadResponse }) {
  const { t } = useTranslation();
  const format = useReadFormat();
  const last = data.days.at(-1);
  const hasCurve = data.seriesStart !== null && last !== undefined;
  const withYear = data.from.slice(0, 4) !== data.to.slice(0, 4);

  const legend: LegendItem[] = [
    { label: t('analytics.fitness.series.ctl'), color: 'var(--chart-1)' },
    { label: t('analytics.fitness.series.atl'), color: 'var(--chart-2)', dash: '8 4' },
    { label: t('analytics.fitness.series.tsb'), color: 'var(--chart-3)', dash: '2 3' },
  ];

  return (
    <div className="flex min-w-0 flex-col gap-4">
      {/* Regione live sempre presente: il testo cambia quando cambia l'intervallo e viene annunciato. */}
      <div role="status" aria-live="polite" className="flex min-w-0 flex-col gap-1">
        {hasCurve ? (
          <>
            <p>
              {t('analytics.fitness.summary', {
                date: format.date(last.day),
                ctl: format.number(last.ctl, 1),
                atl: format.number(last.atl, 1),
                tsb: format.number(last.tsb, 1),
              })}
            </p>
            <p className="text-sm text-muted">
              {t('analytics.fitness.constants', { ctl: format.number(data.ctlDays, 0), atl: format.number(data.atlDays, 0) })}
            </p>
            <p className="text-sm text-muted">{t('analytics.fitness.seriesStart', { date: format.date(data.seriesStart) })}</p>
          </>
        ) : (
          <p className="text-muted">{t('analytics.fitness.empty', { date: format.date(data.to) })}</p>
        )}
      </div>

      {hasCurve ? (
        <>
          <ChartFigure
            label={t('analytics.fitness.chartLabel', { from: format.date(data.from), to: format.date(data.to) })}
            description={t('common.chart.tableHint')}
            legend={legend}
          >
            <FitnessChart
              days={data.days}
              labels={{
                ctl: t('analytics.fitness.series.ctl'),
                atl: t('analytics.fitness.series.atl'),
                tsb: t('analytics.fitness.series.tsb'),
                x: t('common.chart.day'),
                y: t('analytics.fitness.axisY'),
              }}
              tick={(iso) => format.tickDate(iso, withYear)}
              fullDate={format.date}
              value={(n) => format.number(n, 1)}
            />
          </ChartFigure>
          <TableDisclosure>
            <ScrollRegion label={t('analytics.fitness.table.label')} tall>
              <table aria-label={t('analytics.fitness.table.label')} className="w-full min-w-max border-collapse text-sm">
                <thead className="sticky top-0 bg-surface">
                  <tr className="text-left text-muted">
                    <th scope="col" className="px-3 py-2 font-medium">
                      {t('analytics.fitness.table.day')}
                    </th>
                    {(['load', 'ctl', 'atl', 'tsb'] as const).map((column) => (
                      <th key={column} scope="col" className="px-3 py-2 text-right font-medium">
                        {t(`analytics.fitness.table.${column}`)}
                      </th>
                    ))}
                  </tr>
                </thead>
                <tbody>
                  {data.days.map((day) => (
                    <tr key={day.day} className="border-t border-border">
                      <th scope="row" className="px-3 py-1.5 text-left font-normal whitespace-nowrap">
                        {format.date(day.day)}
                      </th>
                      <td className="px-3 py-1.5 text-right">{format.number(day.load, 0)}</td>
                      <td className="px-3 py-1.5 text-right">{format.number(day.ctl, 1)}</td>
                      <td className="px-3 py-1.5 text-right">{format.number(day.atl, 1)}</td>
                      <td className="px-3 py-1.5 text-right">{format.number(day.tsb, 1)}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </ScrollRegion>
          </TableDisclosure>
        </>
      ) : null}

      <Explanation
        subject={t('analytics.fitness.explainSubject')}
        method={data.method}
        parameters={[
          { code: 'ctl-days', value: data.ctlDays },
          { code: 'atl-days', value: data.atlDays },
          ...(data.seriesStart ? [{ code: 'series-start' as const, value: data.seriesStart }] : []),
        ]}
        algorithmVersion={data.algorithmVersion}
      />
    </div>
  );
}
