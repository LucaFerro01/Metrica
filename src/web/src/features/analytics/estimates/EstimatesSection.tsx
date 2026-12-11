import { keepPreviousData, useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { lazy, useId, useState, type ReactNode } from 'react';
import { useTranslation } from 'react-i18next';
import {
  analyticsKeys,
  fetchEstimates,
  type EstimatesResponse,
  type FtpEstimate,
  type TdeeEstimate,
  type Vo2maxEstimate,
} from '../data/analyticsApi';
import { todayIso } from '../data/dates';
import { lastDays, type DateRangeValue } from '../data/ranges';
import { ChartFigure } from '../display/ChartFigure';
import { Explanation } from '../display/Explanation';
import { QueryBody } from '../display/QueryBody';
import { RangePicker } from '../display/RangePicker';
import { ScrollRegion } from '../display/ScrollRegion';
import { TableDisclosure } from '../display/TableDisclosure';
import { useReadFormat, type ReadFormat } from '../display/useReadFormat';
import { AnalysisSection } from '../page/AnalysisSection';
import { useReportRecomputing } from '../page/recomputingContext';
import { CONFIDENCE_LEVELS, confidenceLevel, type ConfidenceLevel } from '../profile/explanation';

const TrendChart = lazy(() => import('../display/charts/TrendChart'));

const PRESET_DAYS = [30, 90, 180, 365] as const;
const DEFAULT_DAYS = 30;
const KILOJOULES_PER_KILOCALORIE = 4.184;
const REASONS = ['insufficient-data', 'missing-threshold', 'invalid-threshold', 'missing-stream'] as const;
const VO2_METHODS = ['vo2max-acsm-run-hrr', 'vo2max-acsm-cycling-5min'] as const;

/**
 * Sezione Stime fisiologiche (REQ-018, AC-017): VO2max (andamento nel tempo), FTP e TDEE giornaliero. Ogni stima ha confidenza,
 * l'avvertenza di indicatività SEMPRE visibile (testo, non un suggerimento) e la spiegazione; senza dati sufficienti è assente e dice
 * perché, da codice. Il profilo (peso, altezza, età, sesso) non compare mai: il servizio non lo restituisce e il web non lo mostra.
 */
export function EstimatesSection() {
  const { t } = useTranslation();
  const [range, setRange] = useState<DateRangeValue>(() => lastDays(DEFAULT_DAYS, todayIso()));
  const query = useQuery({
    queryKey: analyticsKeys.estimates(range),
    queryFn: ({ signal }) => fetchEstimates(range, signal),
    retry: false,
    placeholderData: keepPreviousData,
  });
  useReportRecomputing('estimates', query.data?.recomputing === true);

  return (
    <AnalysisSection id="estimates" title={t('analytics.sections.estimates')} description={t('analytics.estimates.description')}>
      <div className="flex min-w-0 flex-col gap-4">
        <RangePicker value={range} presets={PRESET_DAYS} onChange={setRange} />
        <QueryBody query={query} loadingLabel={t('analytics.estimates.loading')} scope="range">
          {(data) => <EstimatesResult data={data} />}
        </QueryBody>
      </div>
    </AnalysisSection>
  );
}

function EstimatesResult({ data }: { data: EstimatesResponse }) {
  return (
    <div className="grid min-w-0 gap-4 lg:grid-cols-2">
      <Vo2maxCard estimate={data.vo2max} from={data.from} to={data.to} />
      <FtpCard estimate={data.ftp} />
      <TdeeCard estimate={data.tdee} />
    </div>
  );
}

function Card({ title, headingId, children }: { title: string; headingId: string; children: ReactNode }) {
  return (
    <article aria-labelledby={headingId} className="flex min-w-0 flex-col gap-3 rounded-xl border border-border bg-surface p-4">
      <h3 id={headingId} className="text-base font-semibold">
        {title}
      </h3>
      {children}
    </article>
  );
}

function Disclaimer() {
  const { t } = useTranslation();
  return <p className="text-sm text-muted">{t('analytics.estimates.disclaimer')}</p>;
}

function Omitted({ reason }: { reason: string | null }) {
  const { t } = useTranslation();
  const known = REASONS.find((code) => code === reason);
  return <p className="text-muted">{t(`analytics.estimates.reasons.${known ?? 'unknown'}`)}</p>;
}

function Confidence({ level }: { level: ConfidenceLevel | undefined }) {
  const { t } = useTranslation();
  if (!level) return null;
  return <p className="text-sm">{t('analytics.estimates.confidence', { level: t(`analytics.proposals.levels.${level}`) })}</p>;
}

function Vo2maxCard({ estimate, from, to }: { estimate: Vo2maxEstimate; from: string; to: string }) {
  const { t } = useTranslation();
  const format = useReadFormat();
  const headingId = useId();
  const title = t('analytics.estimates.vo2max.title');
  const shown = estimate.omittedReason === null && typeof estimate.latest === 'number' && estimate.points.length > 0;
  const withYear = from.slice(0, 4) !== to.slice(0, 4);
  const points = estimate.points.map((point, index) => ({ index, day: point.day, value: point.value, smoothed: point.smoothed }));
  const tableLabel = t('analytics.estimates.vo2max.tableLabel');

  return (
    <Card title={title} headingId={headingId}>
      {shown ? (
        <>
          <div>
            <p className="text-2xl font-semibold">{t('analytics.estimates.vo2max.value', { value: format.number(estimate.latest as number, 1) })}</p>
            <p className="text-sm text-muted">{t('analytics.estimates.vo2max.latest')}</p>
          </div>
          <Confidence level={estimate.confidence ? confidenceLevel(estimate.confidence) : undefined} />
          <Disclaimer />
          <ChartFigure
            label={t('analytics.estimates.vo2max.chartLabel', { from: format.date(from), to: format.date(to) })}
            description={t('analytics.chart.tableHint')}
            legend={[
              { label: t('analytics.estimates.vo2max.series.sample'), color: 'var(--chart-2)', shape: 'dot' },
              { label: t('analytics.estimates.vo2max.series.smoothed'), color: 'var(--chart-1)' },
            ]}
          >
            <TrendChart
              data={points}
              labels={{
                x: t('analytics.chart.day'),
                y: t('analytics.estimates.vo2max.axisY'),
                sample: t('analytics.estimates.vo2max.series.sample'),
                smoothed: t('analytics.estimates.vo2max.series.smoothed'),
              }}
              tick={(iso) => format.tickDate(iso, withYear)}
              fullDate={format.date}
              value={(n) => format.number(n, 1)}
            />
          </ChartFigure>
          <TableDisclosure>
            <ScrollRegion label={tableLabel} tall>
              <table aria-label={tableLabel} className="w-full min-w-max border-collapse text-sm">
                <thead className="sticky top-0 bg-surface">
                  <tr className="text-left text-muted">
                    <th scope="col" className="px-3 py-2 font-medium">
                      {t('analytics.estimates.vo2max.columns.day')}
                    </th>
                    {(['sample', 'smoothed', 'window', 'method'] as const).map((column) => (
                      <th key={column} scope="col" className={column === 'method' ? 'px-3 py-2 font-medium' : 'px-3 py-2 text-right font-medium'}>
                        {t(`analytics.estimates.vo2max.columns.${column}`)}
                      </th>
                    ))}
                  </tr>
                </thead>
                <tbody>
                  {estimate.points.map((point, index) => {
                    const method = VO2_METHODS.find((known) => known === point.method);
                    return (
                      <tr key={index} className="border-t border-border">
                        <th scope="row" className="px-3 py-1.5 text-left font-normal whitespace-nowrap">
                          {format.date(point.day)}
                        </th>
                        <td className="px-3 py-1.5 text-right">{format.number(point.value, 1)}</td>
                        <td className="px-3 py-1.5 text-right">{format.number(point.smoothed, 1)}</td>
                        <td className="px-3 py-1.5 text-right">{format.number(point.windowCount, 0)}</td>
                        <td className="px-3 py-1.5 whitespace-nowrap">{t(`analytics.estimates.vo2max.methods.${method ?? 'unknown'}`)}</td>
                      </tr>
                    );
                  })}
                </tbody>
              </table>
            </ScrollRegion>
          </TableDisclosure>
        </>
      ) : (
        <Omitted reason={estimate.omittedReason ?? 'insufficient-data'} />
      )}
      <Explanation subject={title} method={estimate.method} dataUsed={estimate.dataUsed} limits={estimate.limits} algorithmVersion={estimate.algorithmVersion} />
    </Card>
  );
}

function FtpCard({ estimate }: { estimate: FtpEstimate }) {
  const { t } = useTranslation();
  const format = useReadFormat();
  const headingId = useId();
  const title = t('analytics.estimates.ftp.title');
  const shown = estimate.omittedReason === null && typeof estimate.watts === 'number';
  return (
    <Card title={title} headingId={headingId}>
      {shown ? (
        <>
          <p className="text-2xl font-semibold">{t('analytics.estimates.ftp.value', { value: format.watts(estimate.watts as number) })}</p>
          {typeof estimate.best20MinWatts === 'number' && estimate.sourceDay ? (
            <p className="text-sm">{t('analytics.estimates.ftp.best', { watts: format.watts(estimate.best20MinWatts), date: format.date(estimate.sourceDay) })}</p>
          ) : null}
          {typeof estimate.effortCount === 'number' ? (
            <p className="text-sm">
              {t('analytics.estimates.ftp.efforts', { count: estimate.effortCount, near: estimate.nearBestCount ?? 0 })}
            </p>
          ) : null}
          <Confidence level={estimate.confidence ? confidenceLevel(estimate.confidence) : undefined} />
          <Disclaimer />
          {estimate.sourceActivityId ? (
            <Link
              to="/activities/$activityId"
              params={{ activityId: estimate.sourceActivityId }}
              aria-label={t('analytics.estimates.ftp.viewLabel')}
              className="inline-flex min-h-11 items-center self-start text-sm text-accent underline underline-offset-4 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent"
            >
              {t('analytics.estimates.ftp.view')}
            </Link>
          ) : null}
        </>
      ) : (
        <Omitted reason={estimate.omittedReason ?? 'insufficient-data'} />
      )}
      <Explanation subject={title} method={estimate.method} dataUsed={estimate.dataUsed} limits={estimate.limits} algorithmVersion={estimate.algorithmVersion} />
    </Card>
  );
}

/** La confidenza più bassa tra i giorni: il valore medio del periodo non è più affidabile del suo giorno meno affidabile. */
function lowestConfidence(levels: readonly (ConfidenceLevel | undefined)[]): ConfidenceLevel | undefined {
  const known = levels.filter((level): level is ConfidenceLevel => level !== undefined);
  return CONFIDENCE_LEVELS.find((level) => known.includes(level));
}

function unique(lists: readonly (readonly string[])[]): string[] {
  return [...new Set(lists.flat())];
}

function TdeeCard({ estimate }: { estimate: TdeeEstimate }) {
  const { t } = useTranslation();
  const format = useReadFormat();
  const headingId = useId();
  const title = t('analytics.estimates.tdee.title');
  const days = estimate.days;
  const shown = estimate.omittedReason === null && days.length > 0;
  const tableLabel = t('analytics.estimates.tdee.tableLabel');
  const averageKj = days.length > 0 ? days.reduce((sum, day) => sum + day.totalKj, 0) / days.length : 0;
  return (
    <Card title={title} headingId={headingId}>
      {shown ? (
        <>
          <div>
            <p className="text-2xl font-semibold">
              {t('analytics.estimates.tdee.average', { kj: format.number(averageKj, 0), kcal: format.number(averageKj / KILOJOULES_PER_KILOCALORIE, 0) })}
            </p>
            <p className="text-sm text-muted">{t('analytics.estimates.tdee.averageNote')}</p>
          </div>
          <p className="text-sm">{t('analytics.estimates.tdee.days', { calculated: days.length, omitted: estimate.omittedDays })}</p>
          <Confidence level={lowestConfidence(days.map((day) => confidenceLevel(day.confidence)))} />
          <Disclaimer />
          <TableDisclosure>
            <ScrollRegion label={tableLabel} tall>
              <TdeeTable days={days} label={tableLabel} format={format} />
            </ScrollRegion>
          </TableDisclosure>
        </>
      ) : (
        <Omitted reason={estimate.omittedReason ?? 'insufficient-data'} />
      )}
      <Explanation
        subject={title}
        method={estimate.method}
        dataUsed={unique(days.map((day) => day.dataUsed))}
        limits={unique(days.map((day) => day.limits))}
        algorithmVersion={estimate.algorithmVersion}
      />
    </Card>
  );
}

function TdeeTable({ days, label, format }: { days: TdeeEstimate['days']; label: string; format: ReadFormat }) {
  const { t } = useTranslation();
  return (
    <table aria-label={label} className="w-full min-w-max border-collapse text-sm">
      <thead className="sticky top-0 bg-surface">
        <tr className="text-left text-muted">
          <th scope="col" className="px-3 py-2 font-medium">
            {t('analytics.estimates.tdee.columns.day')}
          </th>
          {(['total', 'basal', 'activity'] as const).map((column) => (
            <th key={column} scope="col" className="px-3 py-2 text-right font-medium">
              {t(`analytics.estimates.tdee.columns.${column}`)}
            </th>
          ))}
          <th scope="col" className="px-3 py-2 font-medium">
            {t('analytics.estimates.tdee.columns.confidence')}
          </th>
        </tr>
      </thead>
      <tbody>
        {days.map((day) => {
          const level = confidenceLevel(day.confidence);
          return (
            <tr key={day.day} className="border-t border-border">
              <th scope="row" className="px-3 py-1.5 text-left font-normal whitespace-nowrap">
                {format.date(day.day)}
              </th>
              <td className="px-3 py-1.5 text-right">{format.number(day.totalKj, 0)}</td>
              <td className="px-3 py-1.5 text-right">{format.number(day.basalKj, 0)}</td>
              <td className="px-3 py-1.5 text-right">{format.number(day.activityKj, 0)}</td>
              <td className="px-3 py-1.5">{level ? t(`analytics.proposals.levels.${level}`) : t('common.unavailable')}</td>
            </tr>
          );
        })}
      </tbody>
    </table>
  );
}
