import { keepPreviousData, useQuery } from '@tanstack/react-query';
import { lazy, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { analyticsKeys, fetchLoad, type LoadResponse } from '../data/analyticsApi';
import { todayIso } from '../data/dates';
import { lastDays, type DateRangeValue } from '../data/ranges';
import { ChartFigure, type LegendItem } from '../display/ChartFigure';
import { Explanation } from '../display/Explanation';
import { QueryBody } from '../display/QueryBody';
import { RangePicker } from '../display/RangePicker';
import { ScrollRegion } from '../display/ScrollRegion';
import { TableDisclosure } from '../display/TableDisclosure';
import { useReadFormat } from '../display/useReadFormat';
import { AnalysisSection } from '../page/AnalysisSection';
import { useReportRecomputing } from '../page/recomputingContext';

const FitnessChart = lazy(() => import('../display/charts/FitnessChart'));

const PRESET_DAYS = [30, 90, 180] as const;
const DEFAULT_DAYS = 90;

/**
 * Sezione Curva di forma (REQ-015, REQ-027; AC-014, AC-023): CTL, ATL e TSB giorno per giorno per l'intervallo scelto (preimpostati o
 * due date UTC), con grafico, tabella equivalente, sintesi dei valori finali, costanti usate e spiegazione. Lo stato e gli errori sono
 * di questa sezione: se la curva non si carica, le altre sezioni restano.
 */
export function FitnessSection() {
  const { t } = useTranslation();
  const [range, setRange] = useState<DateRangeValue>(() => lastDays(DEFAULT_DAYS, todayIso()));
  const query = useQuery({
    queryKey: analyticsKeys.load(range),
    queryFn: ({ signal }) => fetchLoad(range, signal),
    retry: false,
    placeholderData: keepPreviousData,
  });
  useReportRecomputing('fitness', query.data?.recomputing === true);

  return (
    <AnalysisSection id="fitness" title={t('analytics.sections.fitness')} description={t('analytics.fitness.description')}>
      <div className="flex min-w-0 flex-col gap-4">
        <RangePicker value={range} presets={PRESET_DAYS} onChange={setRange} />
        <QueryBody query={query} loadingLabel={t('analytics.fitness.loading')} scope="range">
          {(data) => <FitnessResult data={data} />}
        </QueryBody>
      </div>
    </AnalysisSection>
  );
}

function FitnessResult({ data }: { data: LoadResponse }) {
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
            description={t('analytics.chart.tableHint')}
            legend={legend}
          >
            <FitnessChart
              days={data.days}
              labels={{
                ctl: t('analytics.fitness.series.ctl'),
                atl: t('analytics.fitness.series.atl'),
                tsb: t('analytics.fitness.series.tsb'),
                x: t('analytics.chart.day'),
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
