import { keepPreviousData, useQuery } from '@tanstack/react-query';
import { lazy, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { SelectField } from '@/shared/ui';
import {
  analyticsKeys,
  fetchSummaries,
  type SportSummaryEntry,
  type SummariesResponse,
  type SummaryPeriod,
  type SummaryTotalsEntry,
} from '../data/analyticsApi';
import { todayIso } from '../data/dates';
import { lastDays, type DateRangeValue } from '../data/ranges';
import { ChartFigure } from '../display/ChartFigure';
import { Explanation } from '../display/Explanation';
import { QueryBody } from '../display/QueryBody';
import { RangePicker } from '../display/RangePicker';
import { ScrollRegion } from '../display/ScrollRegion';
import { useReadFormat, type ReadFormat } from '../display/useReadFormat';
import { AnalysisSection } from '../page/AnalysisSection';
import { useReportRecomputing } from '../page/recomputingContext';

const BarsChart = lazy(() => import('../display/charts/BarsChart'));

const PRESET_DAYS = [30, 90, 180, 365] as const;
const DEFAULT_DAYS = 90;
const SPORTS = ['run', 'ride', 'swim', 'other'] as const;
type SportFilter = 'all' | (typeof SPORTS)[number];
type ChartMetric = 'tss' | 'distance' | 'none';

const ZERO: SummaryTotalsEntry = { distanceMeters: 0, movingSeconds: 0, elevationGainMeters: 0, tss: 0, activityCount: 0 };

function totalsFor(total: SummaryTotalsEntry, bySport: readonly SportSummaryEntry[], sport: SportFilter): SummaryTotalsEntry {
  if (sport === 'all') return total;
  return bySport.find((entry) => entry.sport === sport)?.totals ?? ZERO;
}

/**
 * Sezione Riepiloghi (REQ-016, AC-015): volume, tempo in movimento, dislivello e carico per settimana (lunedì-domenica) o mese, in
 * totale e per sport, con i periodi vuoti e quelli che sporgono dall'intervallo segnati «Parziale». Grafico a barre opzionale del
 * carico o della distanza; la tabella è anche la sua alternativa testuale.
 */
export function SummariesSection() {
  const { t } = useTranslation();
  const [range, setRange] = useState<DateRangeValue>(() => lastDays(DEFAULT_DAYS, todayIso()));
  const [period, setPeriod] = useState<SummaryPeriod>('week');
  const [sport, setSport] = useState<SportFilter>('all');
  const [chart, setChart] = useState<ChartMetric>('tss');
  const query = useQuery({
    queryKey: analyticsKeys.summaries(period, range),
    queryFn: ({ signal }) => fetchSummaries(period, range, signal),
    retry: false,
    placeholderData: keepPreviousData,
  });
  useReportRecomputing('summaries', query.data?.recomputing === true);

  return (
    <AnalysisSection id="summaries" title={t('analytics.sections.summaries')} description={t('analytics.summaries.description')}>
      <div className="flex min-w-0 flex-col gap-4">
        <RangePicker value={range} presets={PRESET_DAYS} onChange={setRange} />
        <div className="grid min-w-0 gap-3 sm:grid-cols-3">
          <SelectField label={t('analytics.summaries.period')} value={period} onChange={(event) => setPeriod(event.target.value === 'month' ? 'month' : 'week')}>
            <option value="week">{t('analytics.summaries.periods.week')}</option>
            <option value="month">{t('analytics.summaries.periods.month')}</option>
          </SelectField>
          <SelectField
            label={t('analytics.summaries.sport')}
            value={sport}
            onChange={(event) => setSport(SPORTS.find((known) => known === event.target.value) ?? 'all')}
          >
            <option value="all">{t('activities.sport.all')}</option>
            {SPORTS.map((value) => (
              <option key={value} value={value}>
                {t(`activities.sport.${value}`)}
              </option>
            ))}
          </SelectField>
          <SelectField
            label={t('analytics.summaries.chart')}
            value={chart}
            onChange={(event) => setChart(event.target.value === 'distance' ? 'distance' : event.target.value === 'none' ? 'none' : 'tss')}
          >
            <option value="tss">{t('analytics.summaries.chartOptions.tss')}</option>
            <option value="distance">{t('analytics.summaries.chartOptions.distance')}</option>
            <option value="none">{t('analytics.summaries.chartOptions.none')}</option>
          </SelectField>
        </div>
        <QueryBody query={query} loadingLabel={t('analytics.summaries.loading')} scope="range">
          {(data) => <SummariesResult data={data} sport={sport} chart={chart} />}
        </QueryBody>
      </div>
    </AnalysisSection>
  );
}

const COLUMNS = ['count', 'distance', 'moving', 'elevation', 'tss'] as const;

function totalCells(totals: SummaryTotalsEntry, format: ReadFormat) {
  return [
    format.number(totals.activityCount, 0),
    format.distance(totals.distanceMeters),
    format.duration(totals.movingSeconds),
    format.elevation(totals.elevationGainMeters),
    format.load(totals.tss),
  ];
}

function SummariesResult({ data, sport, chart }: { data: SummariesResponse; sport: SportFilter; chart: ChartMetric }) {
  const { t } = useTranslation();
  const format = useReadFormat();
  const label = t(`analytics.summaries.tableLabel.${data.period}`);

  if (data.total.activityCount === 0) {
    return (
      <div className="flex min-w-0 flex-col gap-4">
        <p role="status" className="text-muted">
          {t('analytics.summaries.empty')}
        </p>
        <Explanation subject={t('analytics.summaries.explainSubject')} method={data.method} parameters={[{ code: 'period', value: data.period }]} algorithmVersion={data.algorithmVersion} />
      </div>
    );
  }

  const rows = data.periods.map((period) => ({
    period,
    partial: period.start < data.from || period.end > data.to,
    totals: totalsFor(period.total, period.bySport, sport),
  }));
  const withYear = data.from.slice(0, 4) !== data.to.slice(0, 4);
  const chartData = rows.map((row) => ({ start: row.period.start, value: chart === 'distance' ? row.totals.distanceMeters / 1000 : row.totals.tss }));
  const grandTotal = totalsFor(data.total, data.bySport, sport);
  const periodName = t(`analytics.summaries.periodNames.${data.period}`);

  return (
    <div className="flex min-w-0 flex-col gap-5">
      {chart !== 'none' ? (
        <ChartFigure
          label={t('analytics.summaries.chartLabel', {
            metric: t(`analytics.summaries.chartMetric.${chart}`),
            period: periodName,
            from: format.date(data.from),
            to: format.date(data.to),
          })}
          description={t('analytics.summaries.chartDescription')}
          legend={[{ label: t(`analytics.summaries.chartOptions.${chart}`), color: 'var(--chart-1)', shape: 'bar' }]}
        >
          <BarsChart
            data={chartData}
            labels={{ x: t('analytics.chart.day'), y: t(`analytics.summaries.axisY.${chart}`), series: t(`analytics.summaries.chartOptions.${chart}`) }}
            tick={(iso) => format.tickDate(iso, withYear)}
            title={(iso) => format.date(iso)}
            value={(n) => format.number(n, chart === 'distance' ? 1 : 0)}
          />
        </ChartFigure>
      ) : null}

      <ScrollRegion label={label} tall>
        <table aria-label={label} className="w-full min-w-max border-collapse text-sm">
          <thead className="sticky top-0 bg-surface">
            <tr className="text-left text-muted">
              <th scope="col" className="px-3 py-2 font-medium">
                {t('analytics.summaries.columns.period')}
              </th>
              {COLUMNS.map((column) => (
                <th key={column} scope="col" className="px-3 py-2 text-right font-medium">
                  {t(`analytics.summaries.columns.${column}`)}
                </th>
              ))}
            </tr>
          </thead>
          <tbody>
            {rows.map(({ period, partial, totals }) => (
              <tr key={period.start} className="border-t border-border">
                <th scope="row" className="px-3 py-1.5 text-left font-normal whitespace-nowrap">
                  {format.date(period.start)} – {format.date(period.end)}
                  {partial ? <span className="ml-2 rounded border border-border px-1.5 py-0.5 text-xs text-muted">{t('analytics.summaries.partial')}</span> : null}
                </th>
                {totalCells(totals, format).map((cell, index) => (
                  <td key={COLUMNS[index]} className="px-3 py-1.5 text-right whitespace-nowrap">
                    {cell}
                  </td>
                ))}
              </tr>
            ))}
          </tbody>
          <tfoot>
            <tr className="border-t-2 border-border font-medium">
              <th scope="row" className="px-3 py-2 text-left">
                {t('analytics.summaries.total')}
              </th>
              {totalCells(grandTotal, format).map((cell, index) => (
                <td key={COLUMNS[index]} className="px-3 py-2 text-right whitespace-nowrap">
                  {cell}
                </td>
              ))}
            </tr>
          </tfoot>
        </table>
      </ScrollRegion>
      {rows.some((row) => row.partial) ? <p className="text-sm text-muted">{t('analytics.summaries.partialNote')}</p> : null}

      {data.bySport.length > 0 ? (
        <ScrollRegion label={t('analytics.summaries.sportsTableLabel')}>
          <table aria-label={t('analytics.summaries.sportsTableLabel')} className="w-full min-w-max border-collapse text-sm">
            <thead>
              <tr className="text-left text-muted">
                <th scope="col" className="px-3 py-2 font-medium">
                  {t('analytics.summaries.columns.sport')}
                </th>
                {COLUMNS.map((column) => (
                  <th key={column} scope="col" className="px-3 py-2 text-right font-medium">
                    {t(`analytics.summaries.columns.${column}`)}
                  </th>
                ))}
              </tr>
            </thead>
            <tbody>
              {data.bySport.map((entry) => (
                <tr key={entry.sport} className="border-t border-border">
                  <th scope="row" className="px-3 py-1.5 text-left font-normal">
                    {t(`activities.sport.${entry.sport}`)}
                  </th>
                  {totalCells(entry.totals, format).map((cell, index) => (
                    <td key={COLUMNS[index]} className="px-3 py-1.5 text-right whitespace-nowrap">
                      {cell}
                    </td>
                  ))}
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      ) : null}

      <Explanation subject={t('analytics.summaries.explainSubject')} method={data.method} parameters={[{ code: 'period', value: data.period }]} algorithmVersion={data.algorithmVersion} />
    </div>
  );
}
